using System.CommandLine;
using System.Text.Json;

namespace Reprise.Cli;

internal static class CliApplication
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        var root = new RootCommand("Inspect and maintain Reprise cassettes.");

        Add("ls", "List cassette paths.", "dir", (path, _) =>
        {
            foreach (var (_, relative) in CassetteFiles.Enumerate(path))
            {
                output.WriteLine(DiagnosticText.Escape(relative));
            }
            return 0;
        });
        Add("show", "Show exchanges and assemble streamed text.", "cassette", (path, _) =>
        {
            foreach (var exchange in CassetteFiles.ReadCassette(path))
            {
                output.WriteLine($"{exchange.Request.Method} {DiagnosticText.Escape(exchange.Request.Url)}");
                output.WriteLine(FormattableString.Invariant($"HTTP {exchange.Response.StatusCode}"));
                output.WriteLine(DiagnosticText.Escape(CassetteView.Render(exchange.Response), multiline: true));
            }
            return 0;
        });
        Add("migrate", "Validate a cassette and apply any supported format upgrades.", "cassette", (path, _) =>
        {
            // Version 1 is the first supported format, so successful validation needs no rewrite.
            CassetteFiles.ReadCassette(path);
            output.WriteLine(FormattableString.Invariant($"Cassette already uses format version {CassetteStore.CurrentVersion}."));
            return 0;
        });

        var check = new Option<bool>("--check") { Required = true, Description = "Check without changing cassette files." };
        var patterns = Rules("--pattern", "Body regular expression.");
        var paths = Rules("--json-path", "Absolute body JSONPath.");
        var headers = Rules("--header", "Additional credential header.");
        var keys = Rules("--query-key", "Additional query or form credential key.");
        var redact = Add("redact", "Check for data that would be redacted.", "dir", (path, result) =>
        {
            if (!result.GetValue(check))
            {
                error.WriteLine("redact requires --check");
                return 2;
            }
            var options = new RedactionOptions
            {
                BodyRegexPatterns = result.GetValue(patterns) ?? [],
                BodyJsonPaths = result.GetValue(paths) ?? [],
                HeaderNames = result.GetValue(headers) ?? [],
                QueryKeys = result.GetValue(keys) ?? [],
            };
            return CassetteAudit.Check(path, options, error);
        });
        redact.Options.Add(check);
        redact.Options.Add(patterns);
        redact.Options.Add(paths);
        redact.Options.Add(headers);
        redact.Options.Add(keys);

        var log = new Option<string>("--unused-since") { Required = true, Description = "Path to a complete run manifest." };
        var prune = Add("prune", "Remove older cassettes absent from a completed run.", "dir", (path, result) =>
        {
            CassetteFiles.Prune(path, result.GetValue(log)!, output);
            return 0;
        });
        prune.Options.Add(log);

        var prices = new Option<string>("--prices") { Required = true, Description = "Path to the per-model price table." };
        var stats = Add("stats", "Sum recorded token counts and estimate costs.", "dir", (path, result) =>
        {
            UsageReport.Print(path, result.GetValue(prices)!, output);
            return 0;
        });
        stats.Options.Add(prices);

        var parsed = root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        if (parsed.Errors.Count != 0)
        {
            foreach (var problem in parsed.Errors)
            {
                error.WriteLine(DiagnosticText.Escape(problem.Message));
            }
            return 2;
        }
        return parsed.Invoke(new InvocationConfiguration { Output = output, Error = error, EnableDefaultExceptionHandler = false });

        Command Add(string name, string description, string argumentName, Func<string, ParseResult, int> action)
        {
            var command = new Command(name, description);
            var argument = new Argument<string>(argumentName);
            command.Arguments.Add(argument);
            root.Subcommands.Add(command);
            command.SetAction(result =>
            {
                try
                {
                    return action(result.GetValue(argument)!, result);
                }
                catch (CliInputException failure)
                {
                    error.WriteLine($"{name}: {failure.Message}");
                    return 1;
                }
                catch (OverflowException)
                {
                    error.WriteLine($"{name}: a numeric value or total is too large.");
                    return 1;
                }
                catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException
                    or JsonException or ArgumentException or NotSupportedException)
                {
                    // Parser and redaction exceptions can embed the contents of a cassette or a rule.
                    error.WriteLine($"{name}: unable to process the supplied files or options.");
                    return 1;
                }
            });
            return command;
        }
    }

    private static Option<string[]> Rules(string name, string description) =>
        new(name) { Arity = ArgumentArity.OneOrMore, Description = description + " May be repeated." };
}

// Only messages constructed from safe guidance and escaped paths can reach stderr here.
internal sealed class CliInputException(string message) : Exception(message);
