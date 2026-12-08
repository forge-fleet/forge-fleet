using System.Net;
using System.Text;
using ForgeFleet.Contracts.Llm;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// The streaming path end to end: a real request, the real admission sequence, and the real store,
/// with only the provider transport faked. Each test names the rule it protects, because the
/// streaming case is where a reservation is most likely to be released by accident — the provider
/// was handed the request, so only an explicit charge or settle may decide its fate.
/// SPEC §15.2, LLM-02, LLM-03, LLM-04, ADR-0016.
/// </summary>
[Collection(PostgresGrantCollection.Name)]
public sealed class GatewayStreamingTests(PostgresGrantFixture fixture) : IAsyncLifetime
{
    private const string Frames =
        "data: {\"choices\":[{\"delta\":{\"content\":\"hel\"}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}\n\n"
        + "data: [DONE]\n\n";

    public async Task InitializeAsync()
    {
        await fixture.InitializeSchemaAsync();
        await fixture.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AStreamingRequest_IsAnsweredAsAnEventStreamForwardedInOrder()
    {
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-forward");
        factory.Provider.RespondWithStream(
            """{"choices":[{"delta":{"content":"hel"}}]}""",
            """{"choices":[{"delta":{"content":"lo"}}]}""",
            "[DONE]");
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Frames, body);

        var call = Assert.Single(factory.Provider.StreamCalls);
        Assert.True(call.Stream);
        // The provider must be told to stream too, or it answers with one JSON body and the
        // Gateway would try to read it as events.
        Assert.True(call.Body.GetProperty("stream").GetBoolean());
        // And it must be asked for the trailing usage event, or every stream settles as unknown at
        // the reserved output cap and the unused remainder is never returned. SPEC LLM-03.
        Assert.True(call.Body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public async Task ANonStreamingRequest_KeepsTheExactJSONBodyShape()
    {
        // The regression guard for the old path: adding streaming must not change what a caller
        // that did not ask for a stream receives.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-unchanged");
        factory.Provider.RespondSuccess(promptTokens: 3, completionTokens: 4);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.ChatRequest());
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(FakeProviderClient.SuccessBody(3, 4), body);
        Assert.Empty(factory.Provider.StreamCalls);
        // The provider is not asked to stream when the caller did not, and no streaming-only option
        // is sent, since a provider may reject it on a JSON request.
        var call = Assert.Single(factory.Provider.Calls);
        Assert.False(call.Body.GetProperty("stream").GetBoolean());
        Assert.False(call.Body.TryGetProperty("stream_options", out _));
    }

    [Fact]
    public async Task AStreamingRequestWithoutAToken_IsRefusedBeforeAnyByteIsWritten()
    {
        using var factory = new GatewayFactory(fixture);
        using var agent = factory.CreateAgentClient("not-a-real-token");

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(factory.Provider.StreamCalls);
    }

    [Fact]
    public async Task AStreamingRequestOverTheRequestCap_IsRefusedBeforeAnyByteIsWritten()
    {
        // SPEC §15.2: the cap is enforced by the same admission code as the non-streaming path, so a
        // stream can never start and then discover it was over budget.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-cap", requestLimit: 1);
        factory.Provider.RespondWithStream("[DONE]");
        using var agent = factory.CreateAgentClient(grant.Token);

        using var first = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        await first.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var second = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.NotEqual("text/event-stream", second.Content.Headers.ContentType?.MediaType);
        Assert.Single(factory.Provider.StreamCalls);
    }

    [Fact]
    public async Task UsageReportedAtTheEndOfTheStream_SettlesTheReservation()
    {
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-settles");
        factory.Provider.RespondWithStream(
            ["""{"choices":[{"delta":{"content":"hi"}}]}""", "[DONE]"],
            usage: new ChatCompletionUsage { PromptTokens = 1_234, CompletionTokens = 56 },
            completed: true);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1_234, session.Budget.ActualInputTokens);
        Assert.Equal(56, session.Budget.ActualOutputTokens);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
        Assert.False(session.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task AStreamThatBreaksMidway_ChargesTheReservationRatherThanReleasingIt()
    {
        // ADR-0016 for the stream case: the provider was handed the request and produced chunks, so
        // its reservation is the evidence of spend. The client sees a truncated stream, not a
        // fabricated end.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-breaks");
        factory.Provider.RespondWithStream(
            ["""{"choices":[{"delta":{"content":"partial"}}]}"""],
            usage: null,
            completed: false);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = GatewayFactory.StreamingChatRequest(),
        };
        using var response = await agent.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsStringAsync());

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.True(session.Budget.ActualInputTokens > 0);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
        Assert.Equal(0, session.Budget.OutstandingOutputReservations);
    }

    [Fact]
    public async Task AProviderReadFailureAfterTheStreamCommitted_ChargesAndTruncates()
    {
        // Reading the streamed body directly surfaces a reset as HttpIOException (: IOException), not
        // HttpRequestException. Before the fix it escaped the handler, so the caller saw 500 and the
        // stream was never aborted.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-read-failure");
        factory.Provider.RespondWithStream(
            ["""{"choices":[{"delta":{"content":"partial"}}]}"""],
            usage: null,
            completed: false);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = GatewayFactory.StreamingChatRequest(),
        };
        using var response = await agent.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);

        // The first frame committed the response, so the failure shows as a truncated stream...
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsStringAsync());

        // ...and the provider was billed for what it produced.
        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
    }

    [Fact]
    public async Task AProviderThatIgnoresStreamingAndAnswersJson_IsForwardedAndSettled()
    {
        // A provider may choose a single JSON body with a 200 even when asked to stream. That is a
        // successful answer, not a provider error: it is forwarded as the non-streaming path would
        // forward it, and its reported usage settles the reservation.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-json-fallback");
        factory.Provider.RespondWithJsonInsteadOfStream(
            FakeProviderClient.SuccessBody(promptTokens: 21, completionTokens: 4),
            new ChatCompletionUsage { PromptTokens = 21, CompletionTokens = 4 });
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("chatcmpl-fake", body, StringComparison.Ordinal);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(21, session.Budget.ActualInputTokens);
        Assert.Equal(4, session.Budget.ActualOutputTokens);

        var records = await factory.Services.GetRequiredService<IUsageRecorder>()
            .ReadAsync("stream-json-fallback", CancellationToken.None);
        Assert.Equal(ModelRequestStatus.Succeeded, Assert.Single(records).Status);
    }

    [Fact]
    public async Task AStreamThatFailsBeforeAnyFrame_IsAnswered502AndCharged()
    {
        // Nothing was committed yet, so the failure can still be a proper status rather than a
        // truncated body. This is the branch an unhandled 500 would escape from.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-first-frame-fails");
        factory.Provider.RespondWithStream([], usage: null, completed: false);
        var sink = new RecordingSink();
        var service = factory.Services.GetRequiredService<GatewayService>();

        var outcome = await service.HandleAsync(
            $"Bearer {grant.Token}",
            StreamingBody(),
            sink,
            CancellationToken.None);

        Assert.Equal(502, outcome.StatusCode);
        Assert.False(sink.Started);
        Assert.Equal(ModelAccessDenial.None, outcome.Denial);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
    }

    /// <summary>A sink that records what was written, so a test can assert nothing was.</summary>
    private sealed class RecordingSink : IGatewayStreamSink
    {
        public bool Started { get; private set; }

        public int WrittenFrames { get; private set; }

        public void SetHeader(string name, string value)
        {
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            WrittenFrames++;
            return Task.CompletedTask;
        }

        public void Abort()
        {
        }
    }

    [Fact]
    public async Task AStreamCallThatFailsToReachTheProvider_IsAnswered502AndCharged()
    {
        // The transport failure arrives from IProviderClient.StreamAsync itself, before any event, so
        // it is the branch that would otherwise escape the handler as a 500.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-transport-failure");
        factory.Provider.ThrowStream(new HttpRequestException("connection refused"));
        var sink = new RecordingSink();
        var service = factory.Services.GetRequiredService<GatewayService>();

        var outcome = await service.HandleAsync(
            $"Bearer {grant.Token}",
            StreamingBody(),
            sink,
            CancellationToken.None);

        Assert.Equal(502, outcome.StatusCode);
        Assert.False(sink.Started);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task ACleanStreamWithNoEvents_IsAnswered502AndCharged()
    {
        // A 200 text/event-stream body that ends immediately is not an empty success: nothing reached
        // the client and nothing was reported, so the reservation is charged.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-empty");
        factory.Provider.RespondWithStream([], usage: null, completed: true);
        var sink = new RecordingSink();
        var service = factory.Services.GetRequiredService<GatewayService>();

        var outcome = await service.HandleAsync(
            $"Bearer {grant.Token}",
            StreamingBody(),
            sink,
            CancellationToken.None);

        Assert.Equal(502, outcome.StatusCode);
        Assert.False(sink.Started);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task AStreamCallThatTimesOut_IsAProviderErrorAnsweredAs502()
    {
        // HttpClient's timeout cancels the call while the caller is still connected, so it must not
        // escape as an unhandled exception or be recorded as a client cancel.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-times-out");
        factory.Provider.ThrowStream(new TaskCanceledException("timed out", new TimeoutException()));
        var sink = new RecordingSink();
        var service = factory.Services.GetRequiredService<GatewayService>();

        var outcome = await service.HandleAsync(
            $"Bearer {grant.Token}",
            StreamingBody(),
            sink,
            CancellationToken.None);

        Assert.Equal(502, outcome.StatusCode);
        Assert.False(sink.Started);

        var records = await factory.Services.GetRequiredService<IUsageRecorder>()
            .ReadAsync("stream-times-out", CancellationToken.None);
        var record = Assert.Single(records);
        Assert.Equal(ModelRequestStatus.ProviderError, record.Status);
        Assert.True(record.UsageEstimated);
    }

    [Fact]
    public async Task AStreamThatEndsMidEvent_ChargesRatherThanSettlingAsCompleted()
    {
        // An EOF-terminated body looks exactly like a clean end to a line reader. The truncated frame
        // is what distinguishes them, so the outcome must be a charge, not a settle.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-truncated");
        factory.Provider.RespondWithTruncatedStream(
            """{"choices":[{"delta":{"content":"hi"}}]}""");
        using var agent = factory.CreateAgentClient(grant.Token);

        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = GatewayFactory.StreamingChatRequest(),
        };
        using var response = await agent.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsStringAsync());

        await factory.Provider.StreamClosed.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task AChargedStream_IsRecordedAsEstimatedUsageNotAMeasurement()
    {
        // The amount charged is the reserved bound, so the metered record must say it was estimated.
        // On the ledger it is actual (the worst case is known); the record's flag is a different
        // field, and a charge labelled exact would report a heuristic as a measurement. ADR-0016.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-charge-is-estimate");
        factory.Provider.RespondWithStream(
            ["""{"choices":[{"delta":{"content":"partial"}}]}"""],
            usage: null,
            completed: false);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = GatewayFactory.StreamingChatRequest(),
        };
        using var response = await agent.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsStringAsync());

        var records = await factory.Services.GetRequiredService<IUsageRecorder>()
            .ReadAsync("stream-charge-is-estimate", CancellationToken.None);

        var record = Assert.Single(records);
        Assert.True(record.UsageEstimated);
        Assert.Equal(ModelRequestStatus.ProviderError, record.Status);
        Assert.True(record.OutputTokens > 0);
    }

    [Fact]
    public async Task AStreamThatBreaksAfterTheDoneMarker_StillSettlesOnReportedUsage()
    {
        // The provider terminated the answer and then the connection reset. Reading past [DONE] would
        // turn a completed, fully reported answer into a charged provider error, discarding usage the
        // provider actually sent. SPEC LLM-02, LLM-03, ADR-0038.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-reset-after-done");
        factory.Provider.RespondWithStreamAfterDone(
            ["""{"choices":[{"delta":{"content":"hi"}}]}"""],
            usage: new ChatCompletionUsage { PromptTokens = 77, CompletionTokens = 9 });
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("[DONE]", body, StringComparison.Ordinal);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(77, session.Budget.ActualInputTokens);
        Assert.Equal(9, session.Budget.ActualOutputTokens);
        Assert.False(session.Budget.HasUnknownUsage);

        var records = await factory.Services.GetRequiredService<IUsageRecorder>()
            .ReadAsync("stream-reset-after-done", CancellationToken.None);
        var record = Assert.Single(records);
        Assert.Equal(ModelRequestStatus.Succeeded, record.Status);
        Assert.False(record.UsageEstimated);
    }

    [Fact]
    public async Task AStreamThatEndsCleanlyWithoutTheDoneMarker_StillSettles()
    {
        // Providers differ on the [DONE] terminator. Its absence is not a failure: charging a
        // complete answer would over-count spend the provider already reported.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-no-done");
        factory.Provider.RespondWithStream(
            ["""{"choices":[{"delta":{"content":"hi"}}]}"""],
            usage: new ChatCompletionUsage { PromptTokens = 40, CompletionTokens = 5 },
            completed: true);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(40, session.Budget.ActualInputTokens);
        Assert.Equal(5, session.Budget.ActualOutputTokens);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
        Assert.False(session.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task AStreamThatEndsWithoutUsage_HoldsTheReservationAndSurfacesItAsUnknown()
    {
        // SPEC LLM-03: a completed stream whose provider never reported usage is held at the
        // reserved amount and flagged, never treated as zero.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-no-usage");
        factory.Provider.RespondWithStream(["[DONE]"], usage: null, completed: true);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.True(session.Budget.HasUnknownUsage);
        Assert.Equal(1_024, session.Budget.UnknownOutputTokens);
        Assert.True(session.Budget.UnknownInputTokens > 0);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task AClientDisconnect_ClosesTheUpstreamStreamAndChargesTheReservation()
    {
        // SPEC LLM-04, ADR-0016: a dropped client connection must close the upstream request rather
        // than leave it generating into a buffer, and the reservation must be charged because the
        // provider may have billed for what it produced. The disconnect is driven at the sink — the
        // seam the endpoint writes through — so the assertion is about the Gateway's own reaction,
        // not about how one test server propagates an abort.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-disconnect");
        factory.Provider.RespondWithStream(
            """{"choices":[{"delta":{"content":"a"}}]}""",
            """{"choices":[{"delta":{"content":"b"}}]}""",
            "[DONE]");

        var sink = new DisconnectingSink(afterFrames: 1);
        var service = factory.Services.GetRequiredService<GatewayService>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.HandleAsync(
            $"Bearer {grant.Token}",
            StreamingBody(),
            sink,
            CancellationToken.None));

        // The upstream sequence was disposed, which is what closes the provider connection.
        await factory.Provider.StreamClosed.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal(2, sink.WrittenFrames);

        var records = await factory.Services.GetRequiredService<IUsageRecorder>()
            .ReadAsync("stream-disconnect", CancellationToken.None);
        // A disconnect is a cancel, not a provider failure: the two are different statuses on a wire
        // surface LLM-05 names, and only the caller going away explains this ending.
        Assert.Equal(ModelRequestStatus.Cancelled, Assert.Single(records).Status);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    public async Task AMalformedStreamFlag_IsRefusedRatherThanAnsweredAsJson(string rawStream)
    {
        // SPEC §16.3: an unsupported request is an explicit error, never a quiet downgrade. Reading a
        // non-boolean `stream` as false would answer a streaming client with a buffered body.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-malformed-flag");
        using var agent = factory.CreateAgentClient(grant.Token);

        var body = $$"""
            {"model":"deepseek-v4.1-flash:cloud","stream":{{rawStream}},"messages":[{"role":"user","content":"ping"}]}
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await agent.PostAsync("/v1/chat/completions", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(factory.Provider.StreamCalls);
        Assert.Empty(factory.Provider.Calls);
    }

    private static string StreamingBody() =>
        """{"model":"deepseek-v4.1-flash:cloud","stream":true,"messages":[{"role":"user","content":"ping"}]}""";

    /// <summary>
    /// A sink whose client goes away after a number of frames: the next write throws the cancellation
    /// a real disconnected response does. It counts writes so the test can prove the stream advanced.
    /// </summary>
    private sealed class DisconnectingSink(int afterFrames) : IGatewayStreamSink
    {
        public bool Started { get; private set; }

        public int WrittenFrames { get; private set; }

        public void SetHeader(string name, string value)
        {
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            if (WrittenFrames++ >= afterFrames)
            {
                throw new OperationCanceledException("the client disconnected");
            }

            return Task.CompletedTask;
        }

        public void Abort()
        {
        }
    }

    [Fact]
    public async Task AProviderThatRefusesBeforeStreaming_IsForwardedAsAnOrdinaryError()
    {
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-provider-refuses");
        factory.Provider.RefuseStream((int)HttpStatusCode.BadRequest, """{ "error": "bad model" }""");
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("bad model", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The provider answered rather than failing, so the request is settled as a provider error
        // against what it reported (nothing) — held at the reservation, not released as unused.
        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.True(session.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task AStreamingRequest_DoesNotLeakTheProviderKeyOrThePrompt()
    {
        // SPEC LLM-05 and §17 SEC-06: neither the upstream key nor the prompt body may reach a
        // response or a log. The log is a real sink, so a future LogDebug of the body fails here
        // rather than passing silently.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "stream-secrets");
        factory.Provider.RespondWithStream(
            """{"choices":[{"delta":{"content":"reply"}}]}""",
            "[DONE]");
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.StreamingChatRequest());
        var body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain(GatewayFactory.ProviderApiKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain("ping", body, StringComparison.Ordinal);

        Assert.NotEmpty(factory.Logs.Messages);
        foreach (var message in factory.Logs.Messages)
        {
            Assert.DoesNotContain(GatewayFactory.ProviderApiKey, message, StringComparison.Ordinal);
            Assert.DoesNotContain(grant.Token, message, StringComparison.Ordinal);
            // Both the prompt the caller sent and the frame the provider streamed: a LogDebug of
            // either would otherwise leave this test green.
            Assert.DoesNotContain("ping", message, StringComparison.Ordinal);
            Assert.DoesNotContain("reply", message, StringComparison.Ordinal);
        }
    }
}
