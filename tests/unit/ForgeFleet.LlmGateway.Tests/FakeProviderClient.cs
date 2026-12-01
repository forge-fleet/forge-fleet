using System.Text.Json;
using ForgeFleet.LlmGateway;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// Stands in for the upstream provider. Tests assert both the forward and the absence of a
/// forward, so this records every call and can be told to fail on purpose.
/// </summary>
public sealed class FakeProviderClient : IProviderClient
{
    private readonly Queue<Func<ProviderRequest, ProviderResponse>> _responses = new();

    private TaskCompletionSource _gate = Completed();

    public List<ProviderRequest> Calls { get; } = [];

    /// <summary>Signals when the provider has been entered, so a test can act while a call is blocked.</summary>
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    /// <summary>Holds the next provider call until <see cref="Release"/> is called, simulating a long request.</summary>
    public void BlockUntilReleased()
    {
        _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release() => _gate.TrySetResult();

    /// <summary>The JSON body the fake provider answers with when usage is reported.</summary>
    public static string SuccessBody(int promptTokens = 11, int completionTokens = 7) =>
        $$"""
        {
          "id": "chatcmpl-fake",
          "object": "chat.completion",
          "model": "deepseek-v4.1-flash:cloud",
          "choices": [{ "index": 0, "message": { "role": "assistant", "content": "hello" } }],
          "usage": { "prompt_tokens": {{promptTokens}}, "completion_tokens": {{completionTokens}}, "total_tokens": {{promptTokens + completionTokens}} }
        }
        """;

    public FakeProviderClient RespondSuccess(int promptTokens = 11, int completionTokens = 7)
    {
        _responses.Enqueue(_ => new ProviderResponse
        {
            StatusCode = 200,
            Body = SuccessBody(promptTokens, completionTokens),
            Usage = new ChatCompletionUsage
            {
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
            },
        });
        return this;
    }

    public FakeProviderClient RespondWithoutUsage()
    {
        _responses.Enqueue(_ => new ProviderResponse
        {
            StatusCode = 200,
            Body = """{ "id": "chatcmpl-fake", "choices": [] }""",
            Usage = null,
        });
        return this;
    }

    public FakeProviderClient RespondWith(ProviderResponse response)
    {
        _responses.Enqueue(_ => response);
        return this;
    }

    public FakeProviderClient Throw(Exception exception)
    {
        _responses.Enqueue(_ => throw exception);
        return this;
    }

    public async Task<ProviderResponse> CompleteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken)
    {
        Calls.Add(request);
        Entered.TrySetResult();

        await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        if (_responses.Count == 0)
        {
            throw new InvalidOperationException("The fake provider was called more often than expected.");
        }

        return _responses.Dequeue()(request);
    }

    /// <summary>Reads the model the Gateway actually sent upstream, from the forwarded body.</summary>
    public static string ModelOf(ProviderRequest request) =>
        request.Body.GetProperty("model").GetString()
        ?? throw new InvalidOperationException("The forwarded body had no model.");

    /// <summary>Reads the output cap the Gateway actually sent, which is what gets billed for.</summary>
    public static int MaxOutputTokensOf(ProviderRequest request) =>
        request.Body.GetProperty("max_completion_tokens").GetInt32();

    public static JsonElement CloneBody(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
