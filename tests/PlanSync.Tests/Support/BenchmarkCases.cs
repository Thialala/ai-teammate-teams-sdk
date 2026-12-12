using System.Text.Json;
using PlanSync.Contracts;

namespace PlanSync.Tests.Support;

/// <summary>One message of a benchmark case, as written in benchmark/cases.json.</summary>
public sealed record CaseMessage(string Id, string? Author, string Text, bool AfterProposal, bool MentionsAgent, bool IsSystemEvent);

/// <summary>One acceptance case of benchmark/cases.json. Cases without messages are scenarios described in words.</summary>
public sealed record BenchmarkCase(
    string Id,
    string Channel,
    IReadOnlyList<string> Modes,
    IReadOnlyList<CaseMessage> Messages,
    JsonElement Expected,
    JsonElement? Isolation)
{
    public bool IsOffline => Modes.Contains("offline");

    public bool IsScenario => Messages.Count == 0;
}

/// <summary>Reads benchmark/cases.json: the single, immutable source of the acceptance cases.</summary>
public static class BenchmarkCases
{
    public const string ChannelOffTopic = "channel-off-topic";

    private static readonly Lazy<IReadOnlyList<BenchmarkCase>> All = new(Load);

    public static IReadOnlyList<BenchmarkCase> OfflineCases => [.. All.Value.Where(c => c.IsOffline)];

    public static BenchmarkCase ById(string id) => All.Value.Single(c => c.Id == id);

    /// <summary>The settings of the model contract, so the number of runs is not repeated in the code.</summary>
    public static int RunsPerCase
    {
        get
        {
            using JsonDocument contract = JsonDocument.Parse(File.ReadAllText(WorkspaceRoot.Combine("benchmark", "extraction.json")));
            return contract.RootElement.GetProperty("settings").GetProperty("runsPerCase").GetInt32();
        }
    }

    public static string ChannelId(BenchmarkCase testCase)
        => testCase.Channel == "off-topic" ? ChannelOffTopic : TestData.ChannelId;

    /// <summary>The identity of a case user as the Teams adapter would report it from the authenticated Activity.</summary>
    public static (SenderKind Kind, string? ObjectId) Participant(string? author) => author switch
    {
        "u-alex" => (SenderKind.InternalMember, TestData.Alex),
        "u-sam" => (SenderKind.InternalMember, TestData.Sam),
        "u-approver" => (SenderKind.InternalMember, TestData.Approver),
        "u-other" => (SenderKind.InternalMember, TestData.Other),
        "u-guest" => (SenderKind.Guest, "oid-guest"),
        "u-bot" => (SenderKind.Bot, "oid-bot"),
        null => (SenderKind.System, null),
        _ => throw new InvalidOperationException($"Unknown case user '{author}'."),
    };

    /// <summary>Messages are spaced two minutes apart, oldest first, so their order is never ambiguous.</summary>
    public static ThreadMessage ToThreadMessage(CaseMessage message, int index, int total)
    {
        (SenderKind kind, string? objectId) = Participant(message.IsSystemEvent ? null : message.Author);
        return new ThreadMessage(
            message.Id,
            IsRoot: index == 0,
            kind,
            objectId,
            message.Text,
            TestData.Now.AddMinutes(-(total - index) * 2),
            Revision: "1");
    }

    public static IncomingMessage ToIncoming(BenchmarkCase testCase, CaseMessage message, string rootMessageId)
    {
        (SenderKind kind, string? objectId) = Participant(message.IsSystemEvent ? null : message.Author);
        return TestData.Incoming(message.Id, rootMessageId, kind, mention: message.MentionsAgent, channelId: ChannelId(testCase), senderObjectId: objectId);
    }

    private static IReadOnlyList<BenchmarkCase> Load()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(WorkspaceRoot.Combine("benchmark", "cases.json")));

        return [.. document.RootElement.GetProperty("cases").EnumerateArray().Select(c => new BenchmarkCase(
            c.GetProperty("id").GetString()!,
            c.GetProperty("channel").GetString()!,
            [.. c.GetProperty("modes").EnumerateArray().Select(m => m.GetString()!)],
            c.TryGetProperty("messages", out JsonElement messages) ? [.. messages.EnumerateArray().Select(ToCaseMessage)] : [],
            c.GetProperty("expected").Clone(),
            c.TryGetProperty("isolation", out JsonElement isolation) ? isolation.Clone() : null))];
    }

    private static CaseMessage ToCaseMessage(JsonElement message) => new(
        message.GetProperty("id").GetString()!,
        message.TryGetProperty("author", out JsonElement author) ? author.GetString() : null,
        message.GetProperty("text").GetString()!,
        message.TryGetProperty("afterProposal", out JsonElement after) && after.GetBoolean(),
        message.TryGetProperty("mentionsAgent", out JsonElement mention) && mention.GetBoolean(),
        message.TryGetProperty("type", out JsonElement type) && type.GetString() == "systemEvent");
}
