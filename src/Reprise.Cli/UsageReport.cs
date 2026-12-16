using System.Globalization;
using System.Text.Json;
using static Reprise.Cli.CassetteView;

namespace Reprise.Cli;

internal static class UsageReport
{
    public static void Print(string root, string pricesPath, TextWriter output)
    {
        var prices = CassetteFiles.ReadInput(pricesPath, "--prices table",
            "Supply a JSON object keyed by model with nonnegative inputPerMillion and outputPerMillion rates",
            () => ReadPrices(pricesPath));
        var models = new SortedDictionary<string, Counts>(StringComparer.Ordinal);
        var cassettes = new List<(string Path, Counts Counts, int WithUsage, int Exchanges)>();
        int exchanges = 0;
        int withUsage = 0;
        int unknownModel = 0;
        Counts totals = default;
        foreach (var (path, relative) in CassetteFiles.Enumerate(root, pricesPath))
        {
            var recorded = CassetteFiles.ReadCassette(path);
            int cassetteWithUsage = 0;
            Counts cassetteTotals = default;
            foreach (var exchange in recorded)
            {
                var (model, usage) = ReadUsage(exchange);
                if (usage is null)
                {
                    continue;
                }
                cassetteWithUsage++;
                cassetteTotals += usage.Value;
                if (string.IsNullOrEmpty(model))
                {
                    unknownModel++;
                }
                else
                {
                    models[model] = models.GetValueOrDefault(model) + usage.Value;
                }
            }
            cassettes.Add((relative, cassetteTotals, cassetteWithUsage, recorded.Length));
            exchanges += recorded.Length;
            withUsage += cassetteWithUsage;
            totals += cassetteTotals;
        }

        // Finish calculation before emitting a report so overflow leaves stdout empty.
        var estimates = new Dictionary<string, decimal>(StringComparer.Ordinal);
        decimal cost = 0;
        bool partial = unknownModel > 0 || exchanges != withUsage;
        foreach (var (model, counts) in models)
        {
            if (prices.TryGetValue(model, out var price))
            {
                decimal amount = counts.Input / 1_000_000m * price.Input + counts.Output / 1_000_000m * price.Output;
                estimates.Add(model, amount);
                cost += amount;
            }
            else
            {
                partial = true;
            }
        }

        output.WriteLine("Cassette\tInput\tOutput\tTotal\tExchanges reporting usage");
        foreach (var (path, counts, reporting, recorded) in cassettes)
        {
            output.WriteLine(FormattableString.Invariant($"{DiagnosticText.Escape(path)}\t{counts.Input}\t{counts.Output}\t{counts.Total}\t{reporting}/{recorded}"));
        }

        output.WriteLine("Model\tInput\tOutput\tTotal\tEstimated cost");
        foreach (var (model, counts) in models)
        {
            string estimate = estimates.TryGetValue(model, out decimal amount) ? amount.ToString(CultureInfo.InvariantCulture) : "unpriced";
            output.WriteLine(FormattableString.Invariant($"{DiagnosticText.Escape(model)}\t{counts.Input}\t{counts.Output}\t{counts.Total}\t{estimate}"));
        }
        output.WriteLine(FormattableString.Invariant($"Total\t{totals.Input}\t{totals.Output}\t{totals.Total}"));
        output.WriteLine(FormattableString.Invariant($"Usage reported by {withUsage} of {exchanges} exchanges. Usage with no model: {unknownModel}."));
        output.WriteLine(FormattableString.Invariant($"Estimated cost: {cost:G29}{(partial ? " (partial; unpriced or missing usage)" : "")}"));
    }

    private static (string? Model, Counts? Usage) ReadUsage(CassetteExchange exchange)
    {
        var request = exchange.Request.Body?.Json ?? default;
        string? model = String(Field(request, "options"), "modelId") ?? String(request, "model");
        var url = new Uri(exchange.Request.Url);
        bool typed = url.Scheme == "reprise-ai";
        TokenFields counts = default;
        foreach (var value in Values(exchange.Response.Body))
        {
            if (typed)
            {
                model = String(value, "modelId") ?? model;
                foreach (var embedding in Items(Field(value, "embeddings")))
                {
                    model = String(embedding, "modelId") ?? model;
                }
                counts += TypedCounts(Field(value, "usage"));
                // Microsoft.Extensions.AI ToChatResponse adds UsageContent details across updates.
                // https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI.Abstractions/ChatCompletion/ChatResponseExtensions.cs
                foreach (var content in Items(Field(value, "contents")))
                {
                    if (String(content, "$type") == "usage")
                    {
                        counts += TypedCounts(Field(content, "details"));
                    }
                }
            }
            else
            {
                var envelope = Field(value, "response");
                var message = Field(value, "message");
                model = String(value, "model") ?? String(value, "modelVersion") ??
                    String(envelope, "model") ?? String(message, "model") ?? model;
                counts = counts.WithLatest(HttpCounts(value, envelope, message));
            }
        }
        return (model, counts.Input.HasValue || counts.Output.HasValue || counts.Total.HasValue
            ? new Counts(counts.Input ?? 0, counts.Output ?? 0, counts.Total ?? checked((counts.Input ?? 0) + (counts.Output ?? 0)))
            : null);
    }

    private static TokenFields TypedCounts(JsonElement value)
    {
        long? input = Number(value, "inputTokenCount");
        long? output = Number(value, "outputTokenCount");
        long? total = Number(value, "totalTokenCount");
        if (total is null && (input.HasValue || output.HasValue))
        {
            total = checked((input ?? 0) + (output ?? 0));
        }
        return new TokenFields(input, output, total);
    }

    private static TokenFields HttpCounts(JsonElement value, JsonElement envelope, JsonElement message)
    {
        // OpenAI reports final usage in Chat Completions or the completed Responses API envelope.
        // https://platform.openai.com/docs/api-reference/chat/create#chat_create-stream_options
        // https://developers.openai.com/api/reference/resources/responses/streaming-events#responses-streaming-events-response-completed
        // Claude message_delta usage is cumulative and can omit counters from message_start.
        // https://platform.claude.com/docs/en/build-with-claude/streaming
        var usage = Field(value, "usage");
        if (usage.ValueKind != JsonValueKind.Object)
        {
            usage = Field(envelope, "usage");
        }
        if (usage.ValueKind != JsonValueKind.Object)
        {
            usage = Field(message, "usage");
        }

        // Gemini and Ollama report counters in their documented response fields.
        // https://ai.google.dev/api/generate-content#UsageMetadata
        // https://docs.ollama.com/api/chat
        var metadata = Field(value, "usageMetadata");
        return new TokenFields(
            Number(usage, "input_tokens") ?? Number(usage, "prompt_tokens") ??
                Number(metadata, "promptTokenCount") ?? Number(value, "prompt_eval_count"),
            Number(usage, "output_tokens") ?? Number(usage, "completion_tokens") ??
                Number(metadata, "candidatesTokenCount") ?? Number(value, "eval_count"),
            Number(usage, "total_tokens") ?? Number(metadata, "totalTokenCount"));
    }

    private static long? Number(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) && number >= 0 ? number : null;
    }

    private static Dictionary<string, Price> ReadPrices(string path)
    {
        var json = CassetteFiles.ReadJson(path);
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The price table must be an object keyed by model.");
        }
        return json.EnumerateObject().ToDictionary(model => model.Name, model =>
            new Price(ReadRate(model.Value, "inputPerMillion"), ReadRate(model.Value, "outputPerMillion")), StringComparer.Ordinal);
    }

    private static decimal ReadRate(JsonElement model, string key)
    {
        var value = Field(model, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal rate) && rate >= 0
            ? rate : throw new InvalidDataException("A price rate must be a nonnegative number.");
    }

    private readonly record struct Price(decimal Input, decimal Output);

    private readonly record struct Counts(long Input, long Output, long Total)
    {
        public static Counts operator +(Counts left, Counts right) =>
            new(checked(left.Input + right.Input), checked(left.Output + right.Output), checked(left.Total + right.Total));
    }

    private readonly record struct TokenFields(long? Input, long? Output, long? Total)
    {
        public static TokenFields operator +(TokenFields left, TokenFields right) =>
            new(Sum(left.Input, right.Input), Sum(left.Output, right.Output), Sum(left.Total, right.Total));

        public TokenFields WithLatest(TokenFields next) => new(next.Input ?? Input, next.Output ?? Output, next.Total ?? Total);

        private static long? Sum(long? left, long? right) => left is null ? right : right is null ? left : checked(left + right);
    }
}
