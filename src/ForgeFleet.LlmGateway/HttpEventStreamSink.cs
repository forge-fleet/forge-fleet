namespace ForgeFleet.LlmGateway;

/// <summary>
/// Writes a streamed provider answer straight to the HTTP response. Each frame is flushed, so a
/// client sees a chunk when the provider produced it rather than when the Gateway finished.
/// SPEC LLM-04.
/// </summary>
internal sealed class HttpEventStreamSink(HttpContext context) : IGatewayStreamSink
{
    public bool Started { get; private set; }

    public void SetHeader(string name, string value) => context.Response.Headers[name] = value;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        // A cached event stream is a replayed one, and a buffering proxy defeats streaming
        // entirely: either would hide a mid-stream failure behind a plausible-looking body.
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        await context.Response.StartAsync(cancellationToken).ConfigureAwait(false);
        Started = true;
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        await context.Response.Body.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Abort() => context.Abort();
}
