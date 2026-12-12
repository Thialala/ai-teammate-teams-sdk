using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// The single model contract (benchmark/extraction.json): instructions, output schema and settings.
/// Every extraction, offline or live, repetition after repetition, uses exactly this contract. Its
/// <see cref="Fingerprint"/> is recorded with the results, so a result can never be attributed to a contract that changed.
/// </summary>
public sealed class ExtractionContract
{
    private ExtractionContract(JsonElement root)
    {
        Version = root.GetProperty("contractVersion").GetString()!;
        Instructions = root.GetProperty("instructions").GetString()!;
        OutputSchemaJson = JsonSerializer.Serialize(root.GetProperty("outputSchema"));

        JsonElement settings = root.GetProperty("settings");
        Temperature = settings.GetProperty("temperature").GetSingle();
        TopP = settings.GetProperty("topP").GetSingle();
        MaxOutputTokens = settings.GetProperty("maxOutputTokens").GetInt32();
        MaxInputMessages = settings.GetProperty("maxInputMessages").GetInt32();
        MaxCharactersPerMessage = settings.GetProperty("maxCharactersPerMessage").GetInt32();

        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{Instructions}\n{OutputSchemaJson}\n{Temperature}|{TopP}|{MaxOutputTokens}|{MaxInputMessages}|{MaxCharactersPerMessage}")))
            .ToLowerInvariant();
    }

    public string Version { get; }

    public string Instructions { get; }

    /// <summary>The JSON Schema the model's answer must follow (compact JSON).</summary>
    public string OutputSchemaJson { get; }

    public float Temperature { get; }

    public float TopP { get; }

    public int MaxOutputTokens { get; }

    public int MaxInputMessages { get; }

    public int MaxCharactersPerMessage { get; }

    /// <summary>SHA-256 of instructions + schema + settings.</summary>
    public string Fingerprint { get; }

    public static ExtractionContract Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return new ExtractionContract(document.RootElement);
    }

    /// <summary>Reads the copy of benchmark/extraction.json that the build puts next to the application.</summary>
    public static ExtractionContract LoadDefault()
        => Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "extraction.json")));

    /// <summary>
    /// The text sent to the model after the instructions: the field LABELS and the messages. Nothing else.
    /// Overlong messages are cut, and a thread longer than the contract allows is refused (the flow abstains).
    /// </summary>
    public string BuildInput(ExtractionRequest request)
    {
        if (request.Messages.Length > MaxInputMessages)
        {
            throw new ExtractionFailedException("The thread is longer than the extraction contract allows.");
        }

        var input = new
        {
            fields = request.FieldLabels,
            messages = request.Messages.Select(m => new
            {
                id = m.Id,
                author = m.Author,
                text = m.Text.Length > MaxCharactersPerMessage ? m.Text[..MaxCharactersPerMessage] : m.Text,
            }),
        };

        return JsonSerializer.Serialize(input);
    }
}
