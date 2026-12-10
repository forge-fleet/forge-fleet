using System.Buffers;
using System.Text;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Reads Pi RPC records with strict JSONL framing: a record ends only at LF, and an optional preceding CR is stripped.
/// A generic line reader is not sufficient because it may split on U+2028 and U+2029, which are valid inside a JSON
/// string, and because a record can arrive across more than one read. SPEC §16.7.
/// </summary>
public sealed class PiRpcJsonLineReader(Stream stream, int maxRecordBytes = PiRpcJsonLineReader.DefaultMaxRecordBytes)
{
    /// <summary>
    /// Pi 1.8.0 truncates ordinary tool output to 50 KB, but inline image blocks and extension payloads are not
    /// covered by that limit. The bound is a memory guard, not a protocol ceiling: an operator can raise it, and one
    /// oversized record is dropped rather than ending the session.
    /// </summary>
    public const int DefaultMaxRecordBytes = 16 * 1024 * 1024;

    private readonly int _maxRecordBytes = maxRecordBytes > 0
        ? maxRecordBytes
        : throw new ArgumentOutOfRangeException(nameof(maxRecordBytes), "A record bound must be positive.");
    private readonly byte[] _buffer = new byte[4096];
    private int _position;
    private int _length;

    /// <summary>
    /// Reads one UTF-8 record, or <see langword="null"/> at end of stream. Blank records are skipped because LF is
    /// the only framing boundary and a trailing LF is not a record.
    /// </summary>
    /// <remarks>
    /// A record over the bound is consumed through its LF before <see cref="PiRpcRecordTooLargeException"/> is
    /// thrown, so the next call resumes at a record boundary and the caller can drop one record without losing the
    /// stream. An unterminated oversize record is discarded to end of stream.
    /// </remarks>
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var (record, recordBytes, oversize) = await ReadRecordAsync(cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return null;
            }

            if (oversize)
            {
                throw new PiRpcRecordTooLargeException(recordBytes, _maxRecordBytes);
            }

            var bytes = record.WrittenSpan;
            if (!bytes.IsEmpty && bytes[^1] == (byte)'\r')
            {
                bytes = bytes[..^1];
            }

            if (!bytes.IsEmpty)
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    /// <summary>Ensures there is buffered input, reading once when the buffer is exhausted. False means end of stream.</summary>
    private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        if (_position != _length)
        {
            return true;
        }

        _length = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
        _position = 0;
        return _length > 0;
    }

    /// <summary>
    /// Appends a segment unless the record has already crossed the bound. Once it has, the bytes are still counted so the
    /// caller can report how much was discarded, but they are not retained: the bound is about memory, not about
    /// refusing the stream. The pump logs and skips this one record.
    /// </summary>
    private void Append(ArrayBufferWriter<byte> record, ReadOnlySpan<byte> segment, ref long recordBytes, ref bool oversize)
    {
        recordBytes += segment.Length;

        if (!oversize && recordBytes > _maxRecordBytes)
        {
            oversize = true;
        }

        if (!oversize)
        {
            record.Write(segment);
        }
    }

    /// <summary>
    /// Accumulates one record up to its LF, or discards it to the LF once it crosses the bound. Returns a null record at
    /// end of stream, so the caller can tell "no more" from "an empty record".
    /// </summary>
    private async ValueTask<(ArrayBufferWriter<byte>? Record, long BytesRead, bool Oversize)> ReadRecordAsync(
        CancellationToken cancellationToken)
    {
        var record = new ArrayBufferWriter<byte>();
        long recordBytes = 0;
        var oversize = false;
        var sawBytes = false;

        while (true)
        {
            if (!await FillAsync(cancellationToken).ConfigureAwait(false))
            {
                // A stream that ended before any byte is end of input; one that ended mid-record is an unterminated
                // record, which the caller still receives so it can trim and return it.
                return sawBytes ? (record, recordBytes, oversize) : (null, 0, false);
            }

            sawBytes = true;
            var newline = Array.IndexOf(_buffer, (byte)'\n', _position, _length - _position);
            var end = newline >= 0 ? newline : _length;
            Append(record, _buffer.AsSpan(_position, end - _position), ref recordBytes, ref oversize);

            if (newline >= 0)
            {
                _position = newline + 1;
                return (record, recordBytes, oversize);
            }

            _position = _length;
        }
    }
}

/// <summary>
/// One Pi RPC record exceeded <see cref="MaxRecordBytes"/>. The reader has already resynchronized past the record's
/// LF, so the pump can continue with the next record. SPEC §16.7.
/// </summary>
public sealed class PiRpcRecordTooLargeException(long recordBytes, int maxRecordBytes)
    : IOException(
        $"A Pi RPC record exceeded the {maxRecordBytes}-byte bound; {recordBytes} bytes were discarded through its LF.")
{
    /// <summary>The number of bytes read for the discarded record.</summary>
    public long RecordBytes { get; } = recordBytes;

    /// <summary>The configured bound that was exceeded.</summary>
    public int MaxRecordBytes { get; } = maxRecordBytes;
}
