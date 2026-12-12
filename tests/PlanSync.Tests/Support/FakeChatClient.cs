using Microsoft.Extensions.AI;

namespace PlanSync.Tests.Support;

/// <summary>
/// A chat client that never leaves the process: it answers with a canned text (or fails) and records what it was sent.
/// It is what lets the Agent Framework extractor be tested without any model or network.
/// </summary>
public sealed class FakeChatClient(Func<string> answer) : IChatClient
{
    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    public List<ChatOptions?> Options { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add([.. messages]);
        Options.Add(options);

        ChatResponse response = new(new ChatMessage(ChatRole.Assistant, answer()))
        {
            Usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 30 },
        };
        return Task.FromResult(response);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The extractor does not stream.");

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
