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
}
