namespace PlanSync.Modules.Graph;

/// <summary>
/// Supplies an app-only Microsoft Graph access token for the app's OWN identity: the one whose ID is in the manifest's
/// <c>webApplicationInfo.id</c>, and therefore the one that received the team owner's RSC consent.
/// The host implements it with the Teams SDK's token provider (same credentials as the bot).
/// </summary>
public interface IGraphTokenSource
{
    /// <returns>The raw access token, without the "Bearer " prefix. It is never logged.</returns>
    Task<string> GetAccessTokenAsync(CancellationToken ct);
}
