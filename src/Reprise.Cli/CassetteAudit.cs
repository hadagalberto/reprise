using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reprise.Cli;

internal static class CassetteAudit
{
    public static int Check(string directory, RedactionOptions options, TextWriter error)
    {
        CassetteProtection protection;
        try
        {
            protection = new CassetteProtection(options);
        }
        catch (RegexParseException)
        {
            throw new CliInputException("Invalid --pattern rule. Supply a valid .NET regular expression.");
        }
        catch (ArgumentException)
        {
            // The CLI supplies non-null strings. The other validation here is JSONPath parsing.
            throw new CliInputException("Invalid --json-path rule. Supply an absolute JSONPath starting with $.");
        }
        bool found = false;
        foreach (var (path, relative) in CassetteFiles.Enumerate(directory))
        {
            var exchanges = CassetteFiles.ReadCassette(path);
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
