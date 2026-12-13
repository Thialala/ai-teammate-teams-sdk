using PlanSync.Modules.Graph;

namespace PlanSync.Tests.Support;

/// <summary>A Graph token source that always gives the same fake token (it is never sent anywhere real).</summary>
public sealed class FixedGraphToken(string token = "token-123") : IGraphTokenSource
{
    public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult(token);
}

/// <summary>A Graph token source that cannot obtain a token, like an identity without credentials.</summary>
public sealed class NoGraphToken : IGraphTokenSource
{
    public Task<string> GetAccessTokenAsync(CancellationToken ct) => throw new InvalidOperationException("no credential");
}
