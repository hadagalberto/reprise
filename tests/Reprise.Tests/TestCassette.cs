namespace Reprise.Tests;

internal sealed class TestCassette : IDisposable
{
    private readonly string directory = Path.Combine(AppContext.BaseDirectory, "test-cassettes", Guid.NewGuid().ToString("N"));

    public string Pathname => Path.Combine(directory, "example.json");

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
