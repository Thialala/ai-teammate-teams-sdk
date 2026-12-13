using System.ClientModel;
using Azure.AI.Projects;
using Azure.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// The ONE place where the app can reach a real model. It refuses unless the live-model switch is on and the
/// existing Foundry deployment is configured, so a default run (or a test) can never spend a token.
/// The credential is supplied by the caller: no secret is read or stored here.
///   - <see cref="Create"/>: Microsoft Entra ID (for example <c>AzureCliCredential</c>) on the Foundry project endpoint;
///   - <see cref="CreateWithApiKey"/>: the resource's API key on its OpenAI-compatible endpoint (<c>/openai/v1/</c>).
/// Both give an agent with the contract's instructions and no tools.
/// </summary>
public static class FoundryAgentFactory
{
    public static AIAgent Create(PlanSyncOptions options, ExtractionContract contract, TokenCredential credential)
    {
        (Uri endpoint, string deployment) = Validate(options);
        AIProjectClient project = new(endpoint, credential);

        // Non-versioned agent on the project's Responses API: nothing is created or stored on the Foundry side.
        return project.AsAIAgent(
            model: deployment,
            instructions: contract.Instructions,
            name: MafDecisionExtractor.AgentName,
            description: "Extracts decision candidates from a Teams thread. Decides nothing and cannot act.");
    }

    /// <summary>
    /// Chat Completions on <c>https://{resource host}/openai/v1/</c>, the endpoint that accepts the resource's key.
    /// The Foundry project endpoint itself only accepts Microsoft Entra ID.
    /// </summary>
    public static AIAgent CreateWithApiKey(PlanSyncOptions options, ExtractionContract contract, string apiKey)
    {
        (Uri endpoint, string deployment) = Validate(options);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"{ModelOptions.ApiKeySetting} is not set.");
        }

        IChatClient chat = new OpenAI.Chat.ChatClient(
                deployment,
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = OpenAIEndpoint(endpoint) })
            .AsIChatClient();

        return MafDecisionExtractor.CreateAgent(chat, contract);
    }

    /// <summary>"https://res.services.ai.azure.com/api/projects/p" gives "https://res.services.ai.azure.com/openai/v1/".</summary>
    public static Uri OpenAIEndpoint(Uri projectEndpoint) => new(projectEndpoint, "/openai/v1/");

    private static (Uri Endpoint, string Deployment) Validate(PlanSyncOptions options)
    {
        if (!options.LiveModelEnabled)
        {
            throw new InvalidOperationException("Live model calls are disabled (PlanSync:LiveModelEnabled is false).");
        }

        if (!Uri.TryCreate(options.Model.ProjectEndpoint, UriKind.Absolute, out Uri? endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("PlanSync:Model:ProjectEndpoint must be an https URL.");
        }

        if (string.IsNullOrWhiteSpace(options.Model.Deployment))
        {
            throw new InvalidOperationException("PlanSync:Model:Deployment is not set.");
        }

        return (endpoint, options.Model.Deployment.Trim());
    }
}
