using System.Text.Json;

namespace Reprise.Cli;

internal static class CassetteFiles
{
    public static IEnumerable<(string Path, string Relative)> Enumerate(string root, string? except = null)
    {
        root = Path.GetFullPath(root);
        if ((File.GetAttributes(root) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new InvalidDataException("The cassette root must be a directory.");
        }
        string? excluded = except is null ? null : Path.GetFullPath(except);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        var files = Directory.EnumerateFiles(root, "*.json", options).ToArray();
        // A path written with alternate casing can still identify the caller's file on a
        // case-insensitive filesystem. Prefer the exact name when two entries can coexist.
        var comparison = excluded is not null && !files.Contains(excluded, StringComparer.Ordinal) && File.Exists(excluded)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return files.Where(path => !path.Equals(excluded, comparison))
            .Select(path => (Path: path, Relative: Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')))
            .OrderBy(entry => entry.Relative, StringComparer.Ordinal);
    }

    public static void Prune(string root, string log, TextWriter output)
    {
        var manifest = ReadJson(log);
        if (manifest.ValueKind != JsonValueKind.Object ||
            !manifest.TryGetProperty("startedAtUtc", out var start) || start.ValueKind != JsonValueKind.String ||
            !start.GetString()!.EndsWith('Z') || !start.TryGetDateTimeOffset(out var timestamp) ||
            !manifest.TryGetProperty("used", out var used) || used.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Invalid run manifest.");
        }
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in used.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || !IsRelative(entry.GetString()!))
            {
                throw new InvalidDataException("Run manifest paths must be relative cassette paths.");
            }
            retained.Add(entry.GetString()!);
        }

        var candidates = Enumerate(root, log).ToArray();
        var exactNames = candidates.Select(entry => entry.Relative).ToHashSet(StringComparer.Ordinal);
        var caseVariants = exactNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var aliases = retained.Where(relative => !exactNames.Contains(relative) && caseVariants.Contains(relative) &&
                File.Exists(Path.Combine(root, relative)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, _) in candidates)
        {
            CassetteStore.Read(path, allowMissing: false);
        }
        foreach (var (path, relative) in candidates)
        {
            if (!retained.Contains(relative) && !aliases.Contains(relative) && File.GetLastWriteTimeUtc(path) < timestamp.UtcDateTime)
            {
                File.Delete(path);
                output.WriteLine(DiagnosticText.Escape(relative));
            }
        }
    }

    public static JsonElement ReadJson(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            CassetteBody.ValidateJsonStrings(root, root.GetRawText());
            return root.Clone();
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidDataException("The JSON file contains invalid Unicode.", error);
        }
    }

    private static bool IsRelative(string path) =>
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOfAny(['\\', ':', '\0']) < 0 &&
        path.Split('/').All(segment => segment.Length != 0 && segment is not ("." or ".."));
}
