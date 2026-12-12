using Azure.AI.Projects;
using Azure.Core;
using Microsoft.Agents.AI;
using PlanSync.Contracts;

namespace PlanSync.Modules.Decisions;

/// <summary>
/// The ONE place where the app can reach a real model. It refuses unless the live-model switch is on and the
/// existing Foundry deployment is configured, so a default run (or a test) can never spend a token.
/// The credential is supplied by the caller (for example <c>AzureCliCredential</c>): no secret is read or stored here.
/// </summary>
public static class FoundryAgentFactory
{
    public static AIAgent Create(PlanSyncOptions options, ExtractionContract contract, TokenCredential credential)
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

        AIProjectClient project = new(endpoint, credential);

        // Non-versioned agent on the project's Responses API: nothing is created or stored on the Foundry side.
        return project.AsAIAgent(
            model: options.Model.Deployment,
            instructions: contract.Instructions,
            name: MafDecisionExtractor.AgentName,
            description: "Extracts decision candidates from a Teams thread. Decides nothing and cannot act.");
    }
}
