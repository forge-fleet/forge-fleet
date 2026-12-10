using System.Buffers;
using System.Text;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Reads Pi RPC records with strict JSONL framing: a record ends only at LF, and an optional preceding CR is stripped.
/// A generic line reader is not sufficient because it may split on U+2028 and U+2029, which are valid inside a JSON
/// string, and because a record can arrive across more than one read. SPEC §16.7.
/// </summary>
public sealed class PiRpcJsonLineReader(Stream stream, int maxRecordBytes = 1024 * 1024)
{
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
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var record = new ArrayBufferWriter<byte>();
            var sawBytes = false;

            while (true)
            {
                if (_position == _length)
                {
                    _length = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                    _position = 0;

                    if (_length == 0)
                    {
                        if (!sawBytes)
                        {
                            return null;
                        }

                        break;
                    }
                }

                sawBytes = true;
                var newline = Array.IndexOf(_buffer, (byte)'\n', _position, _length - _position);
                if (newline < 0)
                {
                    Append(record, _buffer.AsSpan(_position, _length - _position));
                    _position = _length;
                    continue;
                }

                Append(record, _buffer.AsSpan(_position, newline - _position));
                _position = newline + 1;
                break;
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

    private void Append(ArrayBufferWriter<byte> record, ReadOnlySpan<byte> bytes)
    {
        // The read loop has no other ceiling: a child that never sends LF would otherwise make the adapter allocate
        // until the process dies. Refuse the record instead; the pump turns this into an ended stream. SPEC §16.7.
        if (bytes.Length > _maxRecordBytes - record.WrittenCount)
        {
            throw new InvalidDataException(
                $"A Pi RPC record exceeded the {_maxRecordBytes}-byte bound before its LF.");
        }

        record.Write(bytes);
    }
}
