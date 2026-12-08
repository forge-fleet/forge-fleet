using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// Answers with a JSON body whose read fails halfway, and records whether the response was disposed.
/// This is the provider that ignores `stream` and then resets mid-body: the client must surface the
/// failure rather than hang, and must release the connection. SPEC LLM-04.
/// </summary>
public sealed class FailingBodyHandler : HttpMessageHandler
{
    private readonly FailingStream _body = new();

    /// <summary>True once the response was disposed, which disposes the body stream.</summary>
    public bool Disposed => _body.Disposed;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var content = new StreamContent(_body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class FailingStream : Stream
    {
        private int _reads;

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("reset mid-body");

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_reads++ > 0)
            {
                throw new IOException("reset mid-body");
            }

            var bytes = Encoding.UTF8.GetBytes("""{ "id": """);
            bytes.CopyTo(buffer.Span);
            return ValueTask.FromResult(bytes.Length);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
            }

            base.Dispose(disposing);
        }
    }
}
