using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using PlanSync.Contracts;
using PlanSync.Modules.Graph;
using PlanSync.Modules.PlanDocument;

namespace PlanSync.TeamsSdkHost;

/// <summary>
/// An operator command, not part of the agent (P8): proves, with the app's own identity, what ADR 0005 requires before
/// Approve may write. It prints codes and HTTP statuses only: never a plan value, an eTag, a URL or a token.
/// <code>
///   write-check                    open an upload session on the bound file with its CURRENT version, then delete it
///                                  -> proves the write grant without changing the file (and tries the version history)
///   write-check --stale            same, with an OLD version                  -> expected 412: the service checks versions
///   write-check --item &lt;id&gt;        same, on another file of the same library  -> expected 403/404: one file, not the library
///   write-check --rewrite          uploads the SAME bytes again               -> one new version, same content (proof a)
///   write-check --race &lt;seconds&gt;   opens the session, waits until a person's save changes the file's version (polled),
///                                  then uploads -> shows whether the version is checked again when the bytes arrive
///   write-check --race-self        opens session A, lets the app itself write the same bytes through session B, then
///                                  sends A -> the same question for a writer that holds no lock (P8c: Word does)
/// </code>
/// The first three never change the file. <c>--rewrite</c>, <c>--race</c> and <c>--race-self</c> create versions; run
/// them only when the write grant has been approved (P8c). <c>--race</c> discards the person's throwaway edit if the
/// window exists, and uploads nothing if no save is seen in time. <c>--race-self</c> only ever sends the current bytes.
/// </summary>
internal static partial class WriteCheckCommand
{
    public const string Name = "write-check";

    /// <summary>How often <c>--race</c> asks Graph whether the file's version changed.</summary>
    internal static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    internal const int MaxRaceSeconds = 300;

    internal enum Mode
    {
        Session,
        Stale,
        OtherItem,
        Rewrite,
        Race,
        RaceSelf,
    }

    internal sealed record Request(Mode Mode, string? OtherItem = null, int RaceSeconds = 0);

    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        if (TryParse(args) is not { } request)
        {
            Console.Error.WriteLine($"Usage: {Name} [--stale | --item <another item ID in the same drive> | --rewrite | --race <1-{MaxRaceSeconds} seconds> | --race-self]");
            return ExitCodes.InvalidConfiguration;
        }

        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        // Same Teams registration as the socket host (identity, token provider); nothing connects, the host is never started.
        SocketHost.AddSocketTeams(builder.Services);
        using IHost host = builder.Build();

        string[] missing = [.. SocketCredentialsCheck.MissingKeys(builder.Configuration)];
        if (missing.Length > 0)
        {
            Console.Error.WriteLine($"{Name}: missing settings (user-secrets): {string.Join(", ", missing)}");
            return ExitCodes.InvalidConfiguration;
        }

        string tenantId = builder.Configuration["AzureAd:TenantId"]!;
        PlanBinding? binding = options.Binding.ToPlanBinding();
        if (binding is null || !string.Equals(binding.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                $"{Name}: PlanSync:Binding:TenantId, TeamId, ChannelId, DriveId and ItemId must be set (user-secrets), "
                + "and the tenant must be the bot's tenant (AzureAd:TenantId).");
            return ExitCodes.InvalidConfiguration;
        }

        using HttpClient graphHttp = GraphThreadReader.CreateHttpClient();
        using HttpClient fileHttp = GraphFileReader.CreateHttpClient();
        using HttpClient uploadHttp = GraphFileWriter.CreateUploadHttpClient();
        BotGraphTokenSource tokens = BotGraphTokenSource.FromServices(host.Services, tenantId);
        GraphFileReader reader = new(fileHttp, tokens);
        GraphFileWriter writer = new(graphHttp, uploadHttp, tokens);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = timeout.Token;

        Console.WriteLine($"{Name}: mode={request.Mode}");

        if (request.Mode == Mode.OtherItem)
        {
            // Another item is only ever looked for in the bound drive. "*" = any version: only the grant is tested.
            SessionProbe other = await writer.ProbeSessionAsync(binding.DriveId, request.OtherItem!, "*", ct);
            return Report(other, expected: UploadOutcome.Refused, writer);
        }

        DownloadedFile current;
        try
        {
            current = await reader.ReadAsync(binding.DriveId, binding.ItemId, ct);
        }
        catch (PlanDocumentException e)
        {
            Console.WriteLine($"{Name}: outcome=not-read problem={e.Problem}");
            return ExitCodes.PlanNotRead;
        }

        switch (request.Mode)
        {
            case Mode.Session:
            {
                SessionProbe probe = await writer.ProbeSessionAsync(binding.DriveId, binding.ItemId, current.VersionId, ct);
                string? label = await reader.TryReadVersionLabelAsync(binding.DriveId, binding.ItemId, ct);
                Console.WriteLine($"{Name}: versionHistory={(label is null ? "not-readable" : "readable")}");
                return Report(probe, expected: null, writer);
            }

            case Mode.Stale:
            {
                SessionProbe probe = await writer.ProbeSessionAsync(binding.DriveId, binding.ItemId, StaleVersionOf(current.VersionId), ct);
                return Report(probe, expected: UploadOutcome.PreconditionFailed, writer);
            }

            case Mode.Rewrite:
            {
                UploadResult upload = await writer.ReplaceAsync(binding.DriveId, binding.ItemId, current.VersionId, current.Content, ct);
                return await ReportUploadAsync(upload, binding, current, reader, writer, ct);
            }

            case Mode.RaceSelf:
            {
                // Session A is open on version V. Write B (same bytes, its own session, also If-Match V) makes it V+1.
                // Then A's bytes arrive: does SharePoint check V again now, or only when A's session opened?
                UploadResult b = new(UploadOutcome.NotSent);
                UploadResult a = await writer.ReplaceAsync(
                    binding.DriveId, binding.ItemId, current.VersionId, current.Content, ct,
                    beforeUpload: async wait =>
                    {
                        b = await writer.ReplaceAsync(binding.DriveId, binding.ItemId, current.VersionId, current.Content, wait);
                        Console.WriteLine($"{Name}: write B (inside A's window) upload={b.Outcome} status={b.Status?.ToString() ?? "none"}");
                        return b.Outcome == UploadOutcome.Replaced; // otherwise nothing changed in the window: A is not sent
                    });
                Console.WriteLine((b.Outcome, a.Outcome) switch
                {
                    (UploadOutcome.Replaced, UploadOutcome.Replaced) => $"{Name}: race=window-exists (A was accepted after B changed the version)",
                    (UploadOutcome.Replaced, UploadOutcome.PreconditionFailed) => $"{Name}: race=guarded-at-upload (A was refused after B changed the version)",
                    (UploadOutcome.NotSent, _) when b.Status == 409 => $"{Name}: race=one-session-at-a-time (SharePoint refused session B while A was open)",
                    _ => $"{Name}: race=inconclusive",
                });
                return await ReportUploadAsync(a, binding, current, reader, writer, ct, raceMode: true);
            }

            default:
            {
                TimeSpan? editSeenAfter = null;
                UploadResult upload = await writer.ReplaceAsync(
                    binding.DriveId, binding.ItemId, current.VersionId, current.Content, ct,
                    beforeUpload: async wait =>
                    {
                        Console.WriteLine($"{Name}: session open. Save a throwaway edit in the plan now (waiting up to {request.RaceSeconds} s).");
                        editSeenAfter = await WaitForAnotherVersionAsync(
                            poll => reader.TryReadVersionIdAsync(binding.DriveId, binding.ItemId, poll),
                            current.VersionId,
                            TimeSpan.FromSeconds(request.RaceSeconds),
                            Task.Delay,
                            wait);
                        Console.WriteLine(editSeenAfter is { } after
                            ? $"{Name}: edit seen after about {after.TotalSeconds:0} s; uploading now."
                            : $"{Name}: no edit seen; nothing is uploaded and the session is deleted.");
                        return editSeenAfter is not null;
                    });
                if (editSeenAfter is null)
                {
                    Console.WriteLine($"{Name}: race=no-edit-seen upload={upload.Outcome} graphRequests={writer.RequestCount}");
                    return ExitCodes.WriteCheckUnexpected;
                }

                Console.WriteLine(upload.Outcome switch
                {
                    UploadOutcome.Replaced => $"{Name}: race=window-exists (the version is checked when the session opens, not when the bytes arrive)",
                    UploadOutcome.PreconditionFailed => $"{Name}: race=guarded-at-upload (the upload was refused after the edit)",
                    UploadOutcome.Locked => $"{Name}: race=locked-at-upload (the person's editing session locks the file: the upload was refused)",
                    _ => $"{Name}: race=inconclusive",
                });
                return await ReportUploadAsync(upload, binding, current, reader, writer, ct, raceMode: true);
            }
        }
    }

    /// <summary>
    /// <c>--race</c>: asks for the file's version every <see cref="PollEvery"/> until it is no longer
    /// <paramref name="version"/> (a person saved). Returns roughly how long that took, or null when no save was seen
    /// within <paramref name="limit"/>. An unanswered poll counts as "not changed yet".
    /// </summary>
    internal static async Task<TimeSpan?> WaitForAnotherVersionAsync(
        Func<CancellationToken, Task<string?>> readVersion,
        string version,
        TimeSpan limit,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken ct)
    {
        for (TimeSpan waited = TimeSpan.Zero; waited < limit;)
        {
            await delay(PollEvery, ct);
            waited += PollEvery;
            if (await readVersion(ct) is { } now && now != version)
            {
                return waited;
            }
        }

        return null;
    }

    private static int Report(SessionProbe probe, UploadOutcome? expected, GraphFileWriter writer)
    {
        string outcome = probe.Refusal is null ? "session-opened" : probe.Refusal.Value.ToString();
        bool asExpected = probe.Refusal == expected;
        Console.WriteLine(
            $"{Name}: outcome={outcome} status={probe.Status?.ToString() ?? "none"} sessionDeleted={probe.Cancelled} "
            + $"expected={(expected?.ToString() ?? "session-opened")} asExpected={asExpected} graphRequests={writer.RequestCount}");
        return asExpected ? ExitCodes.Ok : ExitCodes.WriteCheckUnexpected;
    }

    private static async Task<int> ReportUploadAsync(
        UploadResult upload,
        PlanBinding binding,
        DownloadedFile before,
        GraphFileReader reader,
        GraphFileWriter writer,
        CancellationToken ct,
        bool raceMode = false)
    {
        Console.WriteLine($"{Name}: upload={upload.Outcome} status={upload.Status?.ToString() ?? "none"} graphRequests={writer.RequestCount}");
        try
        {
            DownloadedFile after = await reader.ReadAsync(binding.DriveId, binding.ItemId, ct);
            int fieldsBefore = PlanTableReader.Read(before.Content, binding.DriveId, binding.ItemId, before.VersionId).Fields.Length;
            int fieldsAfter = PlanTableReader.Read(after.Content, binding.DriveId, binding.ItemId, after.VersionId).Fields.Length;
            string? label = await reader.TryReadVersionLabelAsync(binding.DriveId, binding.ItemId, ct);
            Console.WriteLine(
                $"{Name}: versionChanged={after.VersionId != before.VersionId} newVersionMatches={after.VersionId == upload.NewVersionId} "
                + $"fieldsBefore={fieldsBefore} fieldsAfter={fieldsAfter} versionLabel={label ?? "not-readable"}");
        }
        catch (PlanDocumentException e)
        {
            Console.WriteLine($"{Name}: reread=failed problem={e.Problem}");
        }

        return raceMode || upload.Outcome == UploadOutcome.Replaced ? ExitCodes.Ok : ExitCodes.WriteCheckUnexpected;
    }

    /// <summary>
    /// An eTag the file HAD before ("{guid},7" → "{guid},6"), or one it never had when it is at its first version.
    /// The format is SharePoint's; when it is not recognised, a well-formed eTag that matches nothing is used.
    /// </summary>
    internal static string StaleVersionOf(string etag)
    {
        Match match = SharePointETag().Match(etag);
        if (!match.Success || !int.TryParse(match.Groups["n"].Value, out int n))
        {
            return "\"{00000000-0000-0000-0000-000000000000},1\"";
        }

        int stale = n > 1 ? n - 1 : n + 1000;
        return $"\"{{{match.Groups["id"].Value}}},{stale}\"";
    }

    internal static Request? TryParse(string[] args) => args switch
    {
        [] => new Request(Mode.Session),
        ["--stale"] => new Request(Mode.Stale),
        ["--rewrite"] => new Request(Mode.Rewrite),
        ["--race-self"] => new Request(Mode.RaceSelf),
        ["--item", var item] when !string.IsNullOrWhiteSpace(item) => new Request(Mode.OtherItem, OtherItem: item.Trim()),
        ["--race", var s] when int.TryParse(s, out int seconds) && seconds is >= 1 and <= MaxRaceSeconds => new Request(Mode.Race, RaceSeconds: seconds),
        _ => null,
    };

    [GeneratedRegex("""^"\{(?<id>[0-9A-Fa-f-]{36})\},(?<n>\d{1,9})"$""")]
    private static partial Regex SharePointETag();
}
