using System.Net;
using System.Text;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A JSON request body whose length is not known up front, so the host sees <c>ContentLength == null</c>
/// and reads the stream the way a chunked request arrives. It exists to prove the capability middleware
/// does not treat an unknown length as "no body". SPEC §9.1, ADR-0031.
/// </summary>
public sealed class ChunkedJsonContent(string json) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(json)).AsTask();

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
