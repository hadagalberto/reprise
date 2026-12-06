using System.Text.Json;

namespace Reprise.Cli;

internal static class CassetteFiles
{
    public static IEnumerable<(string Path, string Relative)> Enumerate(string root, string? except = null) =>
        ReadInput(root, "cassette directory", "Supply the path to a regular directory", () =>
        {
            string fullRoot = Path.GetFullPath(root);
            if ((File.GetAttributes(fullRoot) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                throw new InvalidDataException();
            }
            string? excluded = except is null ? null : Path.GetFullPath(except);
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
                MatchCasing = MatchCasing.CaseInsensitive,
            };
            var files = Directory.EnumerateFiles(fullRoot, "*.json", options).ToArray();
            // A path written with alternate casing can still identify the caller's file on a
            // case-insensitive filesystem. Prefer the exact name when two entries can coexist.
            var comparison = excluded is not null && !files.Contains(excluded, StringComparer.Ordinal) && File.Exists(excluded)
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return files.Where(path => !path.Equals(excluded, comparison))
                .Select(path => (Path: path, Relative: Path.GetRelativePath(fullRoot, path).Replace(Path.DirectorySeparatorChar, '/')))
                .OrderBy(entry => entry.Relative, StringComparer.Ordinal);
        });

    public static CassetteExchange[] ReadCassette(string path) => ReadInput(path, "cassette",
        FormattableString.Invariant($"Supply a valid Reprise cassette in format version {CassetteStore.CurrentVersion}"),
        () => CassetteStore.Read(path, allowMissing: false));

    public static T ReadInput<T>(string path, string description, string expected, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new CliInputException($"Could not find {description} '{DiagnosticText.Escape(path)}'.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new CliInputException($"Could not read {description} '{DiagnosticText.Escape(path)}'. Check the path and permissions.");
        }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            throw new CliInputException($"Invalid {description} '{DiagnosticText.Escape(path)}'. {expected}.");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new CliInputException($"Invalid path for {description} '{DiagnosticText.Escape(path)}'.");
        }
    }

    public static void Prune(string root, string log, TextWriter output)
    {
        var (timestamp, retained) = ReadInput(log, "--unused-since run manifest",
            "Supply a UTC startedAtUtc ending in Z and a used array of relative JSON cassette paths", () => ReadManifest(log));
        var candidates = Enumerate(root, log).ToArray();
        var exactNames = candidates.Select(entry => entry.Relative).ToHashSet(StringComparer.Ordinal);
        var caseVariants = exactNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var aliases = retained.Where(relative => !exactNames.Contains(relative) && caseVariants.Contains(relative) &&
                File.Exists(Path.Combine(root, relative)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, _) in candidates)
        {
            ReadCassette(path);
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

    private static (DateTimeOffset Timestamp, HashSet<string> Retained) ReadManifest(string path)
    {
        var manifest = ReadJson(path);
        if (manifest.ValueKind != JsonValueKind.Object ||
            !manifest.TryGetProperty("startedAtUtc", out var start) || start.ValueKind != JsonValueKind.String ||
            !start.GetString()!.EndsWith('Z') || !start.TryGetDateTimeOffset(out var timestamp) ||
            !manifest.TryGetProperty("used", out var used) || used.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException();
        }
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in used.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || !IsRelative(entry.GetString()!))
            {
                throw new InvalidDataException();
            }
            retained.Add(entry.GetString()!);
        }

        return (timestamp, retained);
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
