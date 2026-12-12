using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// The extractor backed by Microsoft Agent Framework. The agent is a thin shell around a chat client:
/// it carries the contract's instructions, has NO tools, and can do nothing but answer with JSON.
/// Each call starts a fresh conversation (no session), so nothing from one thread can reach another.
/// </summary>
public sealed class MafDecisionExtractor(AIAgent agent, ExtractionContract contract) : IDecisionExtractor
{
    public const string AgentName = "PlanSyncDecisionExtractor";

    private const string AgentDescription = "Extracts decision candidates from a Teams thread. Decides nothing and cannot act.";

    /// <summary>Builds the agent from any chat client: the real Foundry one (see <see cref="FoundryAgentFactory"/>) or a fake in tests.</summary>
    public static AIAgent CreateAgent(IChatClient chatClient, ExtractionContract contract)
        => new ChatClientAgent(chatClient, contract.Instructions, AgentName, AgentDescription, tools: null);

    /// <summary>
    /// Settings are applied on EVERY call, from the contract: temperature, top-p, token limit and the JSON schema.
    /// They are not left to the defaults of a deployment, so runs stay comparable.
    /// </summary>
    private ChatClientAgentRunOptions BuildRunOptions() => new(new ChatOptions
    {
        Temperature = contract.Temperature,
        TopP = contract.TopP,
        MaxOutputTokens = contract.MaxOutputTokens,
        ResponseFormat = ChatResponseFormat.ForJsonSchema(
            System.Text.Json.JsonDocument.Parse(contract.OutputSchemaJson).RootElement,
            schemaName: "decision_candidates",
            schemaDescription: "Decision candidates found in the thread."),
    });

    public async Task<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken ct)
    {
        string input = contract.BuildInput(request);

        AgentResponse response;
        try
        {
            response = await agent.RunAsync(input, session: null, BuildRunOptions(), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The exception text is not forwarded: it can contain service details that do not belong in logs or replies.
            throw new ExtractionFailedException("The model call failed.", e);
        }

        return new ExtractionResult(
            ModelOutputParser.Parse(response.Text),
            new ModelUsage(1, response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0));
    }
}
