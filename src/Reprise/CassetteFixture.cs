namespace Reprise;

/// <summary>Identifies the cassette for a test case and routes HTTP replay misses to the test output.</summary>
public sealed class CassetteFixture
{
    private readonly Action<string> writeDiagnostic;

    internal CassetteFixture(string name, string? directory, string callerFilePath, Action<string> writeDiagnostic)
    {
        this.writeDiagnostic = writeDiagnostic;
        directory ??= FindDefaultDirectory(callerFilePath);
        Path = System.IO.Path.Combine(System.IO.Path.GetFullPath(directory), name);
    }

    /// <summary>Gets the absolute path for this test case's cassette.</summary>
    public string Path { get; }

    /// <summary>Creates a cassette handler and writes miss diagnostics to the current test's output.</summary>
    public RepriseHandler CreateHandler(RepriseOptions? options = null) =>
        new(Path, options, WriteMiss);

    internal void WriteMiss(CassetteMissException error) => writeDiagnostic(error.Message);

    private static string FindDefaultDirectory(string callerFilePath)
    {
        var directory = System.IO.Path.IsPathFullyQualified(callerFilePath) && File.Exists(callerFilePath)
            ? new FileInfo(callerFilePath).Directory : new DirectoryInfo(AppContext.BaseDirectory);
        for (; directory is not null; directory = directory.Parent)
        {
            if (directory.EnumerateFiles("*.csproj").Any())
            {
                return System.IO.Path.Combine(directory.FullName, "__cassettes__");
            }
        }
        return System.IO.Path.Combine(AppContext.BaseDirectory, "__cassettes__");
    }
}
