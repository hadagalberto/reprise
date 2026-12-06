using System.Text.Json;

namespace Reprise.Cli;

internal static class CassetteAudit
{
    public static int Check(string directory, RedactionOptions options, TextWriter error)
    {
        var protection = new CassetteProtection(options);
        bool found = false;
        foreach (var (path, relative) in CassetteFiles.Enumerate(directory))
        {
            var exchanges = CassetteStore.Read(path, allowMissing: false);
            foreach (var exchange in exchanges)
            {
                var before = JsonSerializer.SerializeToElement(exchange, CassetteJsonContext.Default.CassetteExchange);
                var after = JsonSerializer.SerializeToElement(protection.Exchange(exchange), CassetteJsonContext.Default.CassetteExchange);
                if (!JsonElement.DeepEquals(before, after))
                {
                    error.WriteLine($"Review redaction in {DiagnosticText.Escape(relative)}");
                    found = true;
                    break;
                }
            }
        }
        return found ? 3 : 0;
    }
}
