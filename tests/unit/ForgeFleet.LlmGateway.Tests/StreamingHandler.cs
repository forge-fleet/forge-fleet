using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// Answers with a live <c>text/event-stream</c> body produced on demand, so the client's own reading
/// is exercised: the split across chunks, the end marker, and the usage embedded in the last event.
/// The media type and status are settable so the "not a stream" arms are reachable too.
/// </summary>
public sealed class StreamingHandler(
    string events,
    string mediaType = "text/event-stream",
    HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);

        // Deliver the body in small pieces so the client must reassemble lines rather than read one
        // string, which is the bug a whole-body reader hides.
        var body = new ChunkedStream(Encoding.UTF8.GetBytes(events));

        var content = new StreamContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);

        await Task.CompletedTask.ConfigureAwait(false);
        return new HttpResponseMessage(status) { Content = content };
    }

    private sealed class ChunkedStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, Math.Min(count, 3));

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
