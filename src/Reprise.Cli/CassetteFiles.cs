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
        return Directory.EnumerateFiles(root, "*.json", options)
            .Where(path => !path.Equals(excluded, StringComparison.OrdinalIgnoreCase))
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
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in used.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || !IsRelative(entry.GetString()!))
            {
                throw new InvalidDataException("Run manifest paths must be relative cassette paths.");
            }
            retained.Add(entry.GetString()!);
        }

        var candidates = Enumerate(root, log).ToArray();
        foreach (var (path, _) in candidates)
        {
            CassetteStore.Read(path, allowMissing: false);
        }
        foreach (var (path, relative) in candidates)
        {
            if (!retained.Contains(relative) && File.GetLastWriteTimeUtc(path) < timestamp.UtcDateTime)
            {
                File.Delete(path);
                output.WriteLine(relative);
            }
        }
    }

    public static JsonElement ReadJson(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return document.RootElement.Clone();
    }

    private static bool IsRelative(string path) =>
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOfAny(['\\', ':', '\0']) < 0 &&
        path.Split('/').All(segment => segment.Length != 0 && segment is not ("." or ".."));
}
