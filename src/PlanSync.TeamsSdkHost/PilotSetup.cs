using Azure.Identity;
using Microsoft.Extensions.Logging;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Decisions;
using PlanSync.TeamsSdkHost.Flow;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// P6: what the pilot needs before it may listen, and how its parts are put together.
/// The pilot is the real <see cref="ThreadDecisionFlow"/>, mention-only, proposal-only (text, no card, no write).
/// </summary>
internal static class PilotSetup
{
    /// <summary>
    /// Every reason the pilot must NOT start, as a sentence naming the setting (never its value). Empty = ready.
    /// Pure function: the tests replay every case without a tenant.
    /// </summary>
    public static IReadOnlyList<string> Problems(PlanSyncOptions options, string botTenantId)
    {
        List<string> problems = [];

        PlanBinding? binding = options.Binding.ToPlanBinding();
        if (binding is null)
        {
            problems.Add("PlanSync:Binding:TenantId, TeamId, ChannelId, DriveId and ItemId must all be set (user-secrets).");
        }
        else if (!string.Equals(binding.TenantId, botTenantId, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("PlanSync:Binding:TenantId must be the bot's tenant (AzureAd:TenantId).");
        }

        // Audience check (guide §4, check 3): plan values are shown in the thread, so everyone there must already see the plan.
        if (!options.Binding.PlanVisibleToChannelMembers)
        {
            problems.Add(
                "PlanSync:Binding:PlanVisibleToChannelMembers must be true: confirm that every member of the pilot channel "
                + "can already open the plan file (docs/adr/0010-plan-file-and-mention-pilot.md).");
        }

        if (!options.RequireMention || options.PassiveProcessingEnabled)
        {
            problems.Add("The pilot is mention-only: keep PlanSync:RequireMention=true and PlanSync:PassiveProcessingEnabled=false (passive mode is P9).");
        }

        if (options.WritesEnabled)
        {
            problems.Add("PlanSync:WritesEnabled must stay false: the pilot only proposes (writing to the plan is P8).");
        }

        if (options.UxSmokeTestEnabled)
        {
            problems.Add("PlanSync:UxSmokeTestEnabled cannot run together with the pilot.");
        }

        if (options.LiveModelEnabled)
        {
            if (!Uri.TryCreate(options.Model.ProjectEndpoint, UriKind.Absolute, out Uri? endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
            {
                problems.Add("PlanSync:Model:ProjectEndpoint must be an https URL when PlanSync:LiveModelEnabled is true.");
            }

            if (string.IsNullOrWhiteSpace(options.Model.Deployment))
            {
                problems.Add("PlanSync:Model:Deployment must be set when PlanSync:LiveModelEnabled is true.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The real model when <see cref="PlanSyncOptions.LiveModelEnabled"/> is on (signed in with your Azure CLI account,
    /// no key), otherwise the offline rules. The log says loudly which one runs: a rule-based answer is never a model result.
    /// </summary>
    public static IDecisionExtractor CreateExtractor(PlanSyncOptions options, ILogger logger)
    {
        ExtractionContract contract = ExtractionContract.LoadDefault();

        if (options.LiveModelEnabled)
        {
            logger.LogInformation(
                "[pilot] Extractor: Foundry model, deployment {Deployment} (Azure CLI sign-in). Each analysed mention is one model call.",
                options.Model.Deployment);
            return new MafDecisionExtractor(FoundryAgentFactory.Create(options, contract, new AzureCliCredential()), contract);
        }

        logger.LogWarning(
            "[pilot] Extractor: OFFLINE RULES, not a model. Proposals prove the chain (Teams, Graph, plan), not extraction quality. "
            + "Use the PlanSync-LiveModel profile for the real model.");
        return new RuleBasedExtractor();
    }

    /// <summary>
    /// Assembles the pilot from its parts. Every part is an interface or a plain object, so the tests build the same
    /// chain with a fake Graph and a recording transport.
    /// </summary>
    public static ThreadDecisionRunner CreateRunner(
        PlanSyncOptions options,
        PlanBinding binding,
        ThreadWorkQueue queue,
        IThreadReader threads,
        IPlanDocumentStore documents,
        IDecisionExtractor extractor,
        IThreadReplyTransport transport,
        TimeProvider time,
        Action<PilotRun> onRun)
    {
        ThreadAnalysisStep analysis = new(options, threads, extractor, time);

        // In memory, like everything else in the pilot: a restart forgets pending proposals (they cannot be approved before P8).
        ProposalStore proposals = new(time, options.ProposalTimeToLive);

        ThreadDecisionFlow flow = new(options, binding, analysis, documents, proposals, transport);
        return new ThreadDecisionRunner(binding, options, queue, flow, time, onRun);
    }
}
