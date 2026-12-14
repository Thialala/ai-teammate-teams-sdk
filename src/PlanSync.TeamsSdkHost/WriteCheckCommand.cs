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
///   write-check --race &lt;seconds&gt;   opens the session, waits while a person saves a throwaway edit, then uploads
///                                  -> shows whether the version is checked again when the bytes arrive (the window)
/// </code>
/// The first three never change the file. <c>--rewrite</c> and <c>--race</c> create a version; run them only when the
/// write grant has been approved (P8c). <c>--race</c> discards the person's throwaway edit if the window exists.
/// </summary>
internal static partial class WriteCheckCommand
{
    public const string Name = "write-check";

    internal enum Mode
    {
        Session,
        Stale,
        OtherItem,
        Rewrite,
        Race,
    }

    internal sealed record Request(Mode Mode, string? OtherItem = null, int RaceSeconds = 0);

    public static async Task<int> RunAsync(string[] args, PlanSyncOptions options)
    {
        if (TryParse(args) is not { } request)
        {
            Console.Error.WriteLine($"Usage: {Name} [--stale | --item <another item ID in the same drive> | --rewrite | --race <1-120 seconds>]");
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

            default:
            {
                UploadResult upload = await writer.ReplaceAsync(
                    binding.DriveId, binding.ItemId, current.VersionId, current.Content, ct,
                    beforeUpload: async wait =>
                    {
                        Console.WriteLine($"{Name}: session open. Make a throwaway edit in the plan and save it within {request.RaceSeconds} s.");
                        await Task.Delay(TimeSpan.FromSeconds(request.RaceSeconds), wait);
                        Console.WriteLine($"{Name}: uploading now.");
                    });
                Console.WriteLine(upload.Outcome switch
                {
                    UploadOutcome.Replaced => $"{Name}: race=window-exists (the version is checked when the session opens, not when the bytes arrive)",
                    UploadOutcome.PreconditionFailed => $"{Name}: race=guarded-at-upload (the upload was refused after the edit)",
                    _ => $"{Name}: race=inconclusive",
                });
                return await ReportUploadAsync(upload, binding, current, reader, writer, ct, raceMode: true);
            }
        }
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
        ["--item", var item] when !string.IsNullOrWhiteSpace(item) => new Request(Mode.OtherItem, OtherItem: item.Trim()),
        ["--race", var s] when int.TryParse(s, out int seconds) && seconds is >= 1 and <= 120 => new Request(Mode.Race, RaceSeconds: seconds),
        _ => null,
    };

    [GeneratedRegex("""^"\{(?<id>[0-9A-Fa-f-]{36})\},(?<n>\d{1,9})"$""")]
    private static partial Regex SharePointETag();
}
