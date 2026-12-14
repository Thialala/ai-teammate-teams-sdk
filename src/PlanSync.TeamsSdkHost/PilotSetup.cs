using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Decisions;
using PlanSync.TeamsSdkHost.Flow;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// P6: what the pilot needs before it may listen, and how its parts are put together.
/// The pilot is the real <see cref="ThreadDecisionFlow"/>, mention-only. From P8 it posts a proposal card; Approve writes
/// only when <c>PlanSync:WritesEnabled</c> is on and the clicker is a configured approver.
/// </summary>
internal static class PilotSetup
{
    /// <summary>
    /// Every reason the pilot must NOT start, as a sentence naming the setting (never its value). Empty = ready.
    /// Pure function: the tests replay every case without a tenant.
    /// </summary>
    /// <param name="modelKeyPresent">Whether <see cref="ModelOptions.ApiKeySetting"/> has a value (the value itself never comes here).</param>
    public static IReadOnlyList<string> Problems(PlanSyncOptions options, string botTenantId, bool modelKeyPresent)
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

        // P8: writing is allowed only with named approvers, each an Entra object ID (a GUID), never a name or an email.
        IReadOnlyList<string> approvers = options.Binding.CleanApproverObjectIds();
        if (approvers.Any(id => !Guid.TryParseExact(id, "D", out _)))
        {
            problems.Add("PlanSync:Binding:ApproverObjectIds must hold Entra object IDs (GUIDs such as 00000000-0000-0000-0000-000000000000).");
        }
        else if (options.WritesEnabled && approvers.Count == 0)
        {
            problems.Add(
                "PlanSync:Binding:ApproverObjectIds must name at least one approver (Entra object ID, user-secrets) "
                + "when PlanSync:WritesEnabled is true.");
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

            if (options.Model.Authentication == ModelAuthentication.ApiKey && !modelKeyPresent)
            {
                problems.Add($"{ModelOptions.ApiKeySetting} must be set (user-secrets) when PlanSync:Model:Authentication is ApiKey.");
            }
        }

        return problems;
    }

    /// <summary>
    /// The real model when <see cref="PlanSyncOptions.LiveModelEnabled"/> is on, otherwise the offline rules.
    /// The log says loudly which one runs: a rule-based answer is never a model result.
    /// </summary>
    public static IDecisionExtractor CreateExtractor(PlanSyncOptions options, string? modelApiKey, ILogger logger)
    {
        if (options.LiveModelEnabled)
        {
            logger.LogInformation(
                "[pilot] Extractor: Foundry model, deployment {Deployment} ({Authentication}). Each analysed mention is one model call.",
                options.Model.Deployment,
                options.Model.Authentication);
            return CreateLiveExtractor(options, modelApiKey);
        }

        logger.LogWarning(
            "[pilot] Extractor: OFFLINE RULES, not a model. Proposals prove the chain (Teams, Graph, plan), not extraction quality. "
            + "Use the PlanSync-LiveModel profile for the real model.");
        return new RuleBasedExtractor();
    }

    /// <summary>
    /// The real model, the same way for the pilot and for <c>model-check</c>: Entra ID through the Azure CLI by default,
    /// or the resource's API key when <c>PlanSync:Model:Authentication</c> is <see cref="ModelAuthentication.ApiKey"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The live model is off or not configured (setting names only).</exception>
    public static IDecisionExtractor CreateLiveExtractor(PlanSyncOptions options, string? modelApiKey)
    {
        ExtractionContract contract = ExtractionContract.LoadDefault();
        AIAgent agent = options.Model.Authentication == ModelAuthentication.ApiKey
            ? FoundryAgentFactory.CreateWithApiKey(options, contract, modelApiKey ?? string.Empty)
            : FoundryAgentFactory.Create(options, contract, ModelCredential(options));
        return new MafDecisionExtractor(agent, contract);
    }

    /// <summary>
    /// The operator's Azure CLI sign-in, in the Foundry project's directory when <c>PlanSync:Model:TenantId</c> is set.
    /// No key, no secret: the CLI holds the sign-in and hands out short-lived tokens.
    /// </summary>
    public static TokenCredential ModelCredential(PlanSyncOptions options)
        => new AzureCliCredential(new AzureCliCredentialOptions { TenantId = options.Model.TenantId });

    /// <summary>
    /// Assembles the pilot from its parts. Every part is an interface or a plain object, so the tests build the same
    /// chain with a fake Graph and a recording transport.
    /// Messages and card clicks share ONE proposal store and ONE work queue: a click is applied in the thread's queue,
    /// after any analysis already running there, and sees the proposals that analysis made.
    /// </summary>
    public static PilotRunners CreateRunner(
        PlanSyncOptions options,
        PlanBinding binding,
        ThreadWorkQueue queue,
        IThreadReader threads,
        IPlanDocumentStore documents,
        IDecisionExtractor extractor,
        IThreadReplyTransport transport,
        TimeProvider time,
        Action<PilotRun> onRun,
        Action<CardRun>? onCardRun = null)
    {
        ThreadAnalysisStep analysis = new(options, threads, extractor, time);

        // In memory, like everything else in the pilot: a restart forgets pending proposals (a click on them is answered "expired").
        ProposalStore proposals = new(time, options.ProposalTimeToLive);

        ThreadDecisionFlow flow = new(options, binding, analysis, documents, proposals, transport);
        ApprovalFlow approvals = new(options, binding, analysis, documents, proposals, transport, time);
        ReviewFlow reviews = new(analysis, proposals, transport);

        return new PilotRunners(
            new ThreadDecisionRunner(binding, options, queue, flow, time, onRun),
            new CardActionRunner(binding, queue, approvals, reviews, time, onCardRun ?? (_ => { })));
    }
}

/// <summary>The pilot's two entry points: messages (mentions) and card clicks (Review changes, Approve).</summary>
internal sealed record PilotRunners(ThreadDecisionRunner Messages, CardActionRunner Cards);
