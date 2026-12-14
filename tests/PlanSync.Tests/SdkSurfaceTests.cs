using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Core.Hosting;
using PlanSync.Contracts;
using PlanSync.Modules.Approval;
using PlanSync.Modules.Progress;
using PlanSync.Modules.Teams;
using PlanSync.TeamsSdkHost;

namespace PlanSync.Tests;

/// <summary>
/// "Contract tests" for the pinned Teams SDK (2.3.0).
/// The thread-aware replies, the plan helper and Socket Mode are preview features whose signatures may change.
/// These tests list EXACTLY what PlanSync will call, so a version bump that breaks us fails here, in one place,
/// with a clear message, rather than deep inside a later phase.
/// They use reflection on purpose: the plan and Socket Mode APIs are marked [Experimental] and we do not want
/// the test project itself to depend on them at compile time.
/// </summary>
public class SdkSurfaceTests
{
    private static readonly Assembly AppsAssembly = typeof(TeamsBotApplication).Assembly;
    private static readonly Assembly CoreAssembly = typeof(Microsoft.Teams.Core.SendActivityResponse).Assembly;

    [Fact]
    public void Sdk_is_the_pinned_2_3_0_release()
    {
        string? version = AppsAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        Assert.NotNull(version);
        Assert.StartsWith("2.3.0", version);
    }

    [Fact]
    public void Plan_lifecycle_is_available_and_still_experimental()
    {
        Type plan = FindType("Plan");

        Assert.Equal("ExperimentalTeamsPlan", ExperimentalDiagnosticId(plan));
        AssertMethod(plan, "CreateFromContext", "Context`1");
        AssertMethod(plan, "StartAsync", "IEnumerable`1", "CancellationToken");
        AssertMethod(plan, "UpdateAsync", "IEnumerable`1", "CancellationToken");
        AssertMethod(plan, "StopAsync", "CancellationToken");
        AssertMethod(plan, "ErrorAsync", "CancellationToken");

        // The final answer can be plain text or a full message (which is how a card can complete the plan).
        AssertMethod(plan, "CompleteAsync", "String", "CancellationToken");
        AssertMethod(plan, "CompleteAsync", "MessageActivityInput", "CancellationToken");
    }

    [Fact]
    public void A_plan_can_be_rebuilt_from_its_route_and_a_stop_is_a_distinct_error()
    {
        // P7 (SdkProgressPlan): the plan is rebuilt with the scoped API client, the conversation route and the prompt ID only,
        // so a channel plan carries no chat reply-chain binding. The answer's ID comes back from CompleteAsync.
        Type plan = FindType("Plan");
        Assert.Contains(plan.GetConstructors(), c => c.GetParameters().Select(p => p.ParameterType.Name).SequenceEqual(["ApiClient", "String", "String"]));
        Assert.NotNull(typeof(Context<>).GetProperty("Api"));
        Assert.Equal(typeof(Task<Microsoft.Teams.Core.SendActivityResponse>), plan.GetMethod("CompleteAsync", [typeof(string), typeof(CancellationToken)])?.ReturnType);

        // Stop pressed in Teams: the next call fails with this exception (HTTP 409 PlanConflict).
        Type conflict = CoreAssembly.GetType("Microsoft.Teams.Core.PlanConflictException", throwOnError: true)!;
        Assert.True(typeof(HttpRequestException).IsAssignableFrom(conflict));
    }

    [Fact]
    public void Plan_steps_support_the_three_states_we_use()
    {
        Type statuses = FindType("PlanStepStatuses");
        string[] names = [.. statuses.GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => f.Name),
                          .. statuses.GetProperties(BindingFlags.Public | BindingFlags.Static).Select(p => p.Name)];

        Assert.Contains("Proposed", names);
        Assert.Contains("Active", names);
        Assert.Contains("Completed", names);
    }

    [Fact]
    public void Thread_reply_mode_exists_on_the_context_reply()
    {
        Assert.Contains("Thread", Enum.GetNames(FindType("ReplyMode")));

        Type context = typeof(Context<>);
        AssertMethod(context, "ReplyAsync", "MessageActivityInput", "ReplyOptions", "CancellationToken");
        AssertMethod(context, "ReplyAsync", "String", "ReplyOptions", "CancellationToken");
        Assert.NotNull(FindType("ReplyOptions").GetProperty("Mode"));
    }

    [Fact]
    public void App_level_threaded_reply_takes_the_channel_the_root_and_the_service_url()
    {
        // Used for delayed replies: (conversationId = validated channel ID, messageId = root message ID, ..., serviceUrl).
        AssertMethod(
            typeof(TeamsBotApplication),
            "ReplyAsync",
            "String", "String", "TeamsActivityInput", "Uri", "AgenticIdentity", "CancellationToken");
    }

    [Fact]
    public void Activity_exposes_the_trusted_thread_identity()
    {
        Type channelData = FindType("TeamsChannelData");

        Assert.NotNull(channelData.GetProperty("Channel")?.PropertyType.GetProperty("Id"));
        Assert.NotNull(channelData.GetProperty("ReplyChain")?.PropertyType.GetProperty("Id"));
        Assert.NotNull(channelData.GetProperty("Tenant")?.PropertyType.GetProperty("Id"));
        Assert.NotNull(channelData.GetProperty("Team")?.PropertyType.GetProperty("AadGroupId"));
        Assert.NotNull(FindType("TeamsActivity").GetProperty("ServiceUrl"));
    }

    [Fact]
    public void Mention_filter_and_card_action_handler_exist()
    {
        Assert.NotNull(FindStaticMethod("GetMentions"));
        Assert.NotNull(FindStaticMethod("OnAdaptiveCardAction"));
        Assert.NotNull(FindStaticMethod("OnMessageReaction"));
    }

    [Fact]
    public void Targeted_reply_and_shared_card_update_exist()
    {
        // Private acknowledgment to the clicker only, and update of the shared (public) card.
        Assert.Contains(FindMethods(AppsAssembly, "WithRecipient"), m => m.GetParameters().Any(p => p.ParameterType == typeof(bool)));
        Assert.NotEmpty(FindMethods(AppsAssembly, "UpdateActivityAsync"));
    }

    [Fact]
    public void The_shared_card_is_updated_through_the_api_client_of_the_thread_region()
    {
        // SdkThreadReplyTransport.ForSdk: app.Api.ForServiceUrl(serviceUrl).Conversations.UpdateActivityAsync(channel, message, input, null, ct)
        Type api = FindType("ApiClient");
        AssertMethod(api, "ForServiceUrl", "Uri");
        Type conversations = api.GetProperty("Conversations")!.PropertyType;
        Assert.Contains(
            conversations.GetMethods().Where(m => m.Name == "UpdateActivityAsync"),
            m => m.GetParameters() is [{ ParameterType.Name: "String" }, { ParameterType.Name: "String" }, { ParameterType.Name: "TeamsActivityInput" }, _, { ParameterType.Name: "CancellationToken" }]);
    }

    [Fact]
    public void A_card_goes_to_teams_as_one_adaptive_card_attachment_holding_exactly_our_json()
    {
        ReplyPayload card = new("Launch plan updates", """{"type":"AdaptiveCard","version":"1.5","body":[{"type":"TextBlock","text":"Launch plan updates"}]}""");

        foreach (MessageActivityInput message in new[] { SdkThreadReplyTransport.ToMessage(card), SdkProgressPlan.ToMessage(card) })
        {
            using JsonDocument json = JsonDocument.Parse(message.ToJson());
            JsonElement attachment = Assert.Single(json.RootElement.GetProperty("attachments").EnumerateArray());
            Assert.Equal("application/vnd.microsoft.card.adaptive", attachment.GetProperty("contentType").GetString());
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(card.AdaptiveCardJson!), JsonNode.Parse(attachment.GetProperty("content").GetRawText())));
            Assert.False(json.RootElement.TryGetProperty("text", out _)); // the card alone
        }
    }

    [Fact]
    public void A_click_is_answered_with_a_message_for_the_clicker_only()
    {
        InvokeResponse response = AdaptiveCardResponse.CreateMessageResponse(ProposalText.OnlyApprovers, 200);

        Assert.Equal(200, response.Status);
        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(response.Body));
        Assert.Equal("application/vnd.microsoft.activity.message", body.RootElement.GetProperty("type").GetString());
        Assert.Equal(ProposalText.OnlyApprovers, body.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public void Socket_mode_is_available_and_still_experimental()
    {
        Type options = FindType("SocketModeOptions");

        Assert.Equal("ExperimentalTeamsSocketMode", ExperimentalDiagnosticId(options));
        Assert.NotNull(options.GetProperty("Geos"));
    }

    [Fact]
    public void The_host_registration_builds_like_in_development_and_resolves_the_graph_token_provider()
    {
        // Built exactly like SocketHost and graph-check: default host, Development environment, so .NET validates every
        // registration at Build(). A registration that needs an ASP.NET Core web host fails here. Building contacts nothing.
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = [],
            EnvironmentName = Environments.Development,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000001",
            ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000002",
            ["AzureAd:ClientCredentials:0:SourceType"] = "ClientSecret",
            ["AzureAd:ClientCredentials:0:ClientSecret"] = "not-a-real-secret",
        });
        SocketHost.AddSocketTeams(builder.Services);
        using IHost host = builder.Build();

        // The SDK registers its token provider as a KEYED service: resolve it the way the host and graph-check do.
        Assert.NotNull(BotGraphTokenSource.FromServices(host.Services, "00000000-0000-0000-0000-000000000001"));
        Assert.Null(host.Services.GetService<BotTokenProvider>());
        AssertMethod(typeof(BotTokenProvider), "GetAppTokenAsync", "String", "String", "CancellationToken");
    }

    private static Type FindType(string simpleName)
        => AppsAssembly.GetTypes().SingleOrDefault(t => t.Name == simpleName)
           ?? throw new Xunit.Sdk.XunitException($"Teams SDK type '{simpleName}' not found in Microsoft.Teams.Apps 2.3.0.");

    private static IEnumerable<MethodInfo> FindMethods(Assembly assembly, string name)
        => assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => m.Name == name);

    private static MethodInfo? FindStaticMethod(string name)
        => FindMethods(AppsAssembly, name).FirstOrDefault(m => m.IsStatic)
           ?? FindMethods(CoreAssembly, name).FirstOrDefault(m => m.IsStatic);

    private static string? ExperimentalDiagnosticId(Type type)
        => type.GetCustomAttributesData()
            .FirstOrDefault(a => a.AttributeType.Name == "ExperimentalAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;

    private static void AssertMethod(Type type, string name, params string[] parameterTypeNames)
    {
        bool found = type
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Any(m => m.Name == name
                      && m.GetParameters().Select(p => p.ParameterType.Name).SequenceEqual(parameterTypeNames));

        Assert.True(found, $"Missing {type.Name}.{name}({string.Join(", ", parameterTypeNames)}) in the pinned SDK.");
    }
}
