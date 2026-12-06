using System.Diagnostics;
using System.Text;
using Xunit;

namespace Reprise.Tests;

public sealed class CrashSafetyTests
{
    [Fact]
    public void CancellationDuringTheWriteLeavesThePreviousCassetteIntact()
    {
        // Until the rename, the candidate is temporary. Cancellation after its bytes
        // are written must preserve the existing destination and clean up the candidate.
        using var cassette = new TestCassette();
        string directory = Path.GetDirectoryName(cassette.Pathname)!;
        Directory.CreateDirectory(directory);
        byte[] original = "{\"formatVersion\":1,\"exchanges\":[]}\n"u8.ToArray();
        File.WriteAllBytes(cassette.Pathname, original);
        using var cancellation = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => CassetteStore.WriteAtomically(cassette.Pathname, output =>
        {
            output.Write("{\n  \"formatVersion\": 1, \"exchanges\": []\n}\n"u8);
            cancellation.Cancel();
        }, cancellation.Token));

        Assert.Equal(original, File.ReadAllBytes(cassette.Pathname));
        Assert.Empty(Directory.GetFiles(directory, ".reprise-*.tmp"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KillingWriterMidWritePreservesDestination(bool existing)
    {
        // A writer killed while the next JSON is still incomplete must leave the old
        // contents byte-for-byte, or leave the path absent if there was no prior file.
        // Keeping the incomplete bytes beside the destination lets rename publish it in one step.
        using var cassette = new TestCassette();
        string directory = Path.GetDirectoryName(cassette.Pathname)!;
        Directory.CreateDirectory(directory);
        byte[] original = Encoding.UTF8.GetBytes("{\n  \"formatVersion\": 1,\n  \"exchanges\": []\n}\n");
        if (existing)
        {
            File.WriteAllBytes(cassette.Pathname, original);
        }
        string signal = Path.Combine(directory, "writer-ready");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Reprise.AtomicWriteProbe.dll"));
        start.ArgumentList.Add(cassette.Pathname);
        start.ArgumentList.Add(signal);
        using var process = Process.Start(start)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (!File.Exists(signal) && !process.HasExited)
            {
                await Task.Delay(20, deadline.Token);
            }
            if (process.HasExited)
            {
                char[] error = new char[1024];
                int read = await process.StandardError.ReadBlockAsync(error, deadline.Token);
                Assert.Fail($"The writer exited with code {process.ExitCode} before it could be terminated. {new string(error, 0, read)}");
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The child can exit between the status check and termination.
                }
            }
            Assert.True(process.WaitForExit(10_000), "The terminated writer did not exit.");
        }
        Assert.NotEqual(0, process.ExitCode);
        Assert.Equal(existing, File.Exists(cassette.Pathname));
        string partial = Assert.Single(Directory.GetFiles(directory, ".reprise-*.tmp"));
        Assert.Equal("{\"formatVersion\":1,\"exchanges\":[", File.ReadAllText(partial));
        if (existing)
        {
            Assert.Equal(original, File.ReadAllBytes(cassette.Pathname));
            Assert.Empty(CassetteStore.Read(cassette.Pathname, allowMissing: false));
        }

        // An orphaned temporary file cannot block the next complete write.
        CassetteStore.Write(cassette.Pathname, [], TestContext.Current.CancellationToken);
        Assert.Empty(CassetteStore.Read(cassette.Pathname, allowMissing: false));
    }
}
