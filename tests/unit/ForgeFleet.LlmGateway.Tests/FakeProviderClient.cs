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
    private readonly Queue<Func<ProviderRequest, ProviderStreamResponse>> _streams = new();

    private TaskCompletionSource _gate = Completed();

    public List<ProviderRequest> Calls { get; } = [];

    /// <summary>Signals when the provider has been entered, so a test can act while a call is blocked.</summary>
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set when the upstream stream was disposed or completed — the evidence a disconnect closed it.</summary>
    public TaskCompletionSource StreamClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Calls that asked for a streamed answer, so a test can assert the path taken.</summary>
    public List<ProviderRequest> StreamCalls { get; } = [];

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

    /// <summary>
    /// Streams the payloads, the usage, and <c>[DONE]</c>, then throws — a connection that reset after
    /// the provider finished its answer. The client must have stopped at the terminator.
    /// </summary>
    public FakeProviderClient RespondWithStreamAfterDone(
        string[] frames,
        ChatCompletionUsage usage)
    {
        _streams.Enqueue(_ => ProviderStreamResponse.Streamed(
            200,
            DoneThenThrowAsync(frames, usage)));
        return this;
    }

    private async IAsyncEnumerable<ProviderStreamEvent> DoneThenThrowAsync(
        string[] frames,
        ChatCompletionUsage usage)
    {
        using var closed = new StreamCloser(StreamClosed);
        try
        {
            await Task.CompletedTask.ConfigureAwait(false);

            for (var index = 0; index < frames.Length; index++)
            {
                yield return new ProviderStreamEvent
                {
                    Data = System.Text.Encoding.UTF8.GetBytes($"data: {frames[index]}\n\n"),
                    Usage = index == frames.Length - 1 ? usage : null,
                };
            }

            yield return new ProviderStreamEvent
            {
                Data = System.Text.Encoding.UTF8.GetBytes("data: [DONE]\n\n"),
                IsCompletion = true,
            };

            throw new HttpIOException(HttpRequestError.ResponseEnded, "the connection reset after [DONE]");
        }
        finally
        {
            closed.Signal();
        }
    }

    /// <summary>
    /// Answers the next streaming call with the given payloads, then yields a partial frame without
    /// its terminating blank line and stops — the EOF-terminated body a dropped connection produces.
    /// </summary>
    public FakeProviderClient RespondWithTruncatedStream(params string[] frames)
    {
        _streams.Enqueue(_ => ProviderStreamResponse.Streamed(
            200,
            TruncatedAsync(frames)));
        return this;
    }

    private async IAsyncEnumerable<ProviderStreamEvent> TruncatedAsync(
        string[] frames,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var closed = new StreamCloser(StreamClosed);
        try
        {
            foreach (var frame in frames)
            {
                yield return new ProviderStreamEvent
                {
                    Data = System.Text.Encoding.UTF8.GetBytes($"data: {frame}\n\n"),
                };
            }

            yield return new ProviderStreamEvent
            {
                Data = System.Text.Encoding.UTF8.GetBytes("data: {\"choi"),
                IsTruncated = true,
            };

            // Never reached: the caller must stop at the truncated frame, and the test asserts the
            // stream is closed rather than that a later frame arrived.
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            closed.Signal();
        }
    }

    /// <summary>
    /// Answers the next streaming call with the given payloads, then completes. Each is wrapped as
    /// one <c>data:</c> frame, which is the shape <see cref="HttpProviderClient"/> yields after
    /// reading the provider's own wire text. <c>[DONE]</c> is the provider's end marker.
    /// </summary>
    public FakeProviderClient RespondWithStream(params string[] frames) =>
        RespondWithStream(frames, usage: null, completed: true);

    public FakeProviderClient RespondWithStream(
        string[] frames,
        ChatCompletionUsage? usage,
        bool completed)
    {
        _streams.Enqueue(_ => ProviderStreamResponse.Streamed(
            200,
            ScriptAsync(frames, usage, completed)));
        return this;
    }

    /// <summary>
    /// Streams the given frames, then records usage — or, when <paramref name="completed"/> is false,
    /// breaks the stream as a mid-read provider failure does. The break surfaces as an exception from
    /// the enumerator, exactly as the real client's read does.
    /// </summary>
    private async IAsyncEnumerable<ProviderStreamEvent> ScriptAsync(
        string[] frames,
        ChatCompletionUsage? usage,
        bool completed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var closed = new StreamCloser(StreamClosed);
        try
        {
            for (var index = 0; index < frames.Length; index++)
            {
                await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                // The provider's trailing usage arrives in the event before its terminator, which is
                // also where the real client stops reading.
                var isLastPayload = index == frames.Length - 1
                    || string.Equals(frames[index + 1], "[DONE]", StringComparison.Ordinal);
                yield return new ProviderStreamEvent
                {
                    Data = System.Text.Encoding.UTF8.GetBytes($"data: {frames[index]}\n\n"),
                    Usage = isLastPayload && completed ? usage : null,
                };
            }

            if (!completed)
            {
                // A truncated or reset response body surfaces from HttpClient as HttpIOException,
                // which derives from IOException, not HttpRequestException. Raise the type the real
                // client raises so the test pins the branch that actually runs.
                throw new HttpIOException(HttpRequestError.ResponseEnded, "the provider stream broke");
            }

            if (usage is not null && frames.Length == 0)
            {
                yield return new ProviderStreamEvent
                {
                    Data = System.Text.Encoding.UTF8.GetBytes("data: [DONE]\n\n"),
                    Usage = usage,
                };
            }
        }
        finally
        {
            closed.Signal();
        }
    }

    /// <summary>Makes the next streaming call throw, as a connection that never opened does.</summary>
    public FakeProviderClient ThrowStream(Exception exception)
    {
        _streams.Enqueue(_ => throw exception);
        return this;
    }

    /// <summary>
    /// Answers the next streaming call with a 200 and one JSON body, as a provider that ignored the
    /// request to stream does. It is a success, not a refusal.
    /// </summary>
    public FakeProviderClient RespondWithJsonInsteadOfStream(string body, ChatCompletionUsage? usage)
    {
        _streams.Enqueue(_ => ProviderStreamResponse.NotStreamed(new ProviderResponse
        {
            StatusCode = 200,
            Body = body,
            Usage = usage,
        }));
        return this;
    }

    public FakeProviderClient RefuseStream(int statusCode, string body)
    {
        _streams.Enqueue(_ => ProviderStreamResponse.NotStreamed(new ProviderResponse
        {
            StatusCode = statusCode,
            Body = body,
            Usage = null,
        }));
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

    public async Task<ProviderStreamResponse> StreamAsync(
        ProviderRequest request,
        CancellationToken cancellationToken)
    {
        StreamCalls.Add(request);
        Entered.TrySetResult();

        await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        if (_streams.Count == 0)
        {
            throw new InvalidOperationException("The fake provider was asked to stream more often than expected.");
        }

        return _streams.Dequeue()(request);
    }

    /// <summary>Signals a stream's disposal once, whether it ended normally or was abandoned.</summary>
    private sealed class StreamCloser(TaskCompletionSource closed) : IDisposable
    {
        private bool _signalled;

        public void Signal()
        {
            if (_signalled)
            {
                return;
            }

            _signalled = true;
            closed.TrySetResult();
        }

        public void Dispose() => Signal();
    }

    /// <summary>Reads the model the Gateway actually sent upstream, from the forwarded body.</summary>
    public static string ModelOf(ProviderRequest request) =>
        request.Body.GetProperty("model").GetString()
        ?? throw new InvalidOperationException("The forwarded body had no model.");

    /// <summary>Reads the output cap the Gateway actually sent, which is what gets billed for.</summary>
    public static int MaxOutputTokensOf(ProviderRequest request) =>
        request.Body.GetProperty("max_completion_tokens").GetInt32();

    public static JsonElement CloneBody(string json) => JsonElement.Parse(json);
}
