namespace PlanSync.Contracts;

/// <summary>How the Teams service delivers Activities to this process.</summary>
public enum TransportMode
{
    /// <summary>No network at all. The process starts, says so, and exits. This is the default.</summary>
    Disabled,

    /// <summary>Local development: the process opens outbound WebSockets to Teams (no public endpoint, no tunnel).</summary>
    Socket,

    /// <summary>Possible production profile: an HTTPS endpoint receives the Activities. Prepared, never exposed by default.</summary>
    Https,
}

/// <summary>
/// Runtime switches, bound from the "PlanSync" configuration section.
/// Every default is the SAFE one: nothing connects, nothing is processed passively, nothing is written.
/// The boolean switches double as the kill switches required for operations (see docs/adr/0005 for the write switch).
/// </summary>
public sealed class PlanSyncOptions
{
    public const string SectionName = "PlanSync";

    public TransportMode Transport { get; set; } = TransportMode.Disabled;

    /// <summary>
    /// When true, only messages that genuinely mention this agent are processed.
    /// It controls PROCESSING only: it does not reduce what the RSC grant lets Teams deliver.
    /// </summary>
    public bool RequireMention { get; set; } = true;

    /// <summary>Kill switch: analysis of messages that do not mention the agent.</summary>
    public bool PassiveProcessingEnabled { get; set; }

    /// <summary>Kill switch: any write to the Word document. When false, approvals are disabled (proposal-only).</summary>
    public bool WritesEnabled { get; set; }

    /// <summary>Allows real calls to the Foundry model. Offline tests never need it.</summary>
    public bool LiveModelEnabled { get; set; }

    /// <summary>Enables the isolated BRK209 UX smoke test (summary + collaborative action-item card).</summary>
    public bool UxSmokeTestEnabled { get; set; }

    /// <summary>
    /// P3 only: answer a real @mention with a fixed "PlanSync is connected" text, to prove the Teams path end to end.
    /// It reads and analyses nothing. Off by default; the launch profile PlanSync-Probe turns it on explicitly.
    /// </summary>
    public bool ConnectivityProbeEnabled { get; set; }

    /// <summary>
    /// P4 only: on a real @mention in the bound channel, read that ONE thread through Graph and answer with counts only.
    /// A message without a mention is only counted (passive delivery), never read. Off by default; the launch profile
    /// PlanSync-RscCheck turns it on explicitly. It cannot run together with the connectivity probe.
    /// </summary>
    public bool ThreadReadCheckEnabled { get; set; }

    /// <summary>
    /// P5 only: on a real @mention in the bound channel, reply LATER, from background work, through the delayed transport,
    /// then check through Graph that the reply is one of the root's replies. It reads no content and analyses nothing.
    /// Off by default; the launch profile PlanSync-ThreadCheck turns it on. It cannot run together with another check.
    /// </summary>
    public bool ThreadReplyCheckEnabled { get; set; }

    /// <summary>P5 check: how long the background run waits before replying (proves the reply is sent outside the turn).</summary>
    public TimeSpan ThreadReplyCheckDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Work waiting for a busy thread beyond this number is dropped (counted). Threads never wait for each other.</summary>
    public int MaxQueuedRunsPerThread { get; set; } = 8;

    /// <summary>
    /// P7: show the Teams progress indicator (plans and steps, public preview) under a mention. When false, or when Teams
    /// refuses the indicator, the answer lists the same three steps in its text instead (the single fallback of guide §6).
    /// The launch profile PlanSync-ProgressFallback turns it off to demonstrate that fallback.
    /// </summary>
    public bool NativeProgressEnabled { get; set; } = true;

    /// <summary>The pilot binding: which tenant, team and channel the agent may look at (and, from P6, which plan).</summary>
    public PlanBindingOptions Binding { get; set; } = new();

    /// <summary>How much of a thread may be read and analysed. Beyond these budgets the agent abstains.</summary>
    public ThreadWindowOptions Window { get; set; } = new();

    /// <summary>How long a proposal can be approved. After that the card is inert ("Proposal expired").</summary>
    public TimeSpan ProposalTimeToLive { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Where the extraction model lives. Only used when <see cref="LiveModelEnabled"/> is true.</summary>
    public ModelOptions Model { get; set; } = new();
}

/// <summary>Bounded thread window (prompt P6: initially seven days, 40 messages and three pages).</summary>
public sealed class ThreadWindowOptions
{
    /// <summary>Older messages are ignored: an old decision resurfacing is not a new decision.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(7);

    /// <summary>A thread longer than this is "incomplete": the agent abstains rather than guess from a part of it.</summary>
    public int MaxMessages { get; set; } = 40;

    /// <summary>Page budget for the Graph reader (replies are paged). Used by the Graph implementation, not by the offline flow.</summary>
    public int MaxPages { get; set; } = 3;
}

/// <summary>How the app proves who it is to the Foundry resource.</summary>
public enum ModelAuthentication
{
    /// <summary>Microsoft Entra ID through the operator's Azure CLI sign-in, on the Foundry project endpoint. No key.</summary>
    AzureCli,

    /// <summary>
    /// The resource's API key, on its OpenAI-compatible endpoint (<c>/openai/v1/</c>). The key is read from user-secrets
    /// (<see cref="ModelOptions.ApiKeySetting"/>), never from these options, and never logged.
    /// </summary>
    ApiKey,
}

/// <summary>Identifiers of the existing Foundry model deployment. These are not secrets; credentials never live here.</summary>
public sealed class ModelOptions
{
    /// <summary>Where the API key lives (user-secrets) when <see cref="Authentication"/> is <see cref="ModelAuthentication.ApiKey"/>.</summary>
    public const string ApiKeySetting = "Foundry:ApiKey";

    /// <summary>Foundry project endpoint (https://...). With an API key, only its host is used.</summary>
    public string? ProjectEndpoint { get; set; }

    /// <summary>Name of the existing model deployment.</summary>
    public string? Deployment { get; set; }

    public ModelAuthentication Authentication { get; set; } = ModelAuthentication.AzureCli;

    /// <summary>
    /// The Azure directory (tenant) that holds the Foundry project, when it is not the Azure CLI's default one.
    /// It can differ from the Teams tenant: the model is reached with the operator's Azure CLI sign-in, not the bot's identity.
    /// </summary>
    public string? TenantId { get; set; }
}

/// <summary>
/// The pilot binding as configured (<c>PlanSync:Binding:*</c>). Verified IDs only, never display names or links.
/// They are not secrets, but they identify a real tenant, so they are kept in user-secrets rather than in this repository.
/// </summary>
public sealed class PlanBindingOptions
{
    public string? TenantId { get; set; }

    /// <summary>Graph team ID: the Microsoft 365 group GUID (<c>channelData.team.aadGroupId</c>).</summary>
    public string? TeamId { get; set; }

    /// <summary>Teams channel ID ("19:...@thread.tacv2").</summary>
    public string? ChannelId { get; set; }

    /// <summary>Graph drive ID of the library that holds the plan ("b!...").</summary>
    public string? DriveId { get; set; }

    /// <summary>Graph item ID of the ONE plan file in that drive. The app only ever reads this item.</summary>
    public string? ItemId { get; set; }

    /// <summary>
    /// The operator's confirmation that every member of the pilot channel can already open the plan file (it lives in the
    /// channel's own Files folder, with the team's permissions). PlanSync shows current plan values in the thread; without
    /// this confirmation it refuses to start (guide §4, check 3). The app cannot verify it alone: see docs/adr/0010.
    /// </summary>
    public bool PlanVisibleToChannelMembers { get; set; }

    /// <summary>
    /// P8: the Entra object IDs (GUIDs) of the people allowed to approve a write, in user-secrets. Only they can make
    /// Approve change the plan; anyone in the thread can still read the proposal and its review.
    /// Display names and emails are never used: they can change or be shared, an object ID cannot.
    /// </summary>
    public string[] ApproverObjectIds { get; set; } = [];

    /// <summary>The approver IDs as configured, trimmed, without blanks or duplicates.</summary>
    public IReadOnlyList<string> CleanApproverObjectIds()
        => [.. ApproverObjectIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The allow-list, or null when any of its three IDs is missing: then nothing at all is processed.</summary>
    public ChannelScope? ToChannelScope()
        => string.IsNullOrWhiteSpace(TenantId) || string.IsNullOrWhiteSpace(TeamId) || string.IsNullOrWhiteSpace(ChannelId)
            ? null
            : new ChannelScope(TenantId.Trim(), TeamId.Trim(), ChannelId.Trim());

    /// <summary>The full binding (channel, plan file and approvers), or null when any ID of the channel or file is missing.</summary>
    public PlanBinding? ToPlanBinding()
        => ToChannelScope() is not { } scope || string.IsNullOrWhiteSpace(DriveId) || string.IsNullOrWhiteSpace(ItemId)
            ? null
            : new PlanBinding(scope.TenantId, scope.TeamId, scope.ChannelId, DriveId.Trim(), ItemId.Trim(), [.. CleanApproverObjectIds()]);
}
