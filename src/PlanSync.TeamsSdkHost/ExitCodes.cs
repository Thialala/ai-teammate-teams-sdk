namespace PlanSync.TeamsSdkHost;

/// <summary>Distinct exit codes, so a script (or you) can tell why the process stopped.</summary>
internal static class ExitCodes
{
    public const int Ok = 0;

    /// <summary>The host could not start (for example Teams or Entra refused the credentials).</summary>
    public const int StartupFailed = 2;

    /// <summary>A required setting is missing or two settings contradict each other. Nothing was contacted.</summary>
    public const int InvalidConfiguration = 3;

    /// <summary>graph-check: the thread could not be read completely (denied, not found, throttled...).</summary>
    public const int ThreadNotRead = 4;

    /// <summary>plan-check: the file was not read as a plan (refused, missing, not a Word plan table...).</summary>
    public const int PlanNotRead = 5;

    /// <summary>model-check: the model call failed, or its verified answer differs from what the synthetic thread expects.</summary>
    public const int ModelCheckFailed = 6;

    /// <summary>write-check: Graph answered something else than the check expects (for example a session on another file).</summary>
    public const int WriteCheckUnexpected = 7;
}
