using System.Runtime.CompilerServices;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data.Protocol.Framing;

internal sealed partial class PacketReader
{
    /// <summary>
    /// A bounded window on one logical payload. Any bytes prefetched for later rows stay
    /// in the packet reader. Continuations use the same sequence and size checks as whole reads.
    /// </summary>
    internal sealed class PayloadCursor(PacketReader reader)
    {
        private const int SmallWindowSize = 256;
        private const int WindowSize = 16 * 1024;
        private byte[] _buffer = [];
        private int _start;
        private int _end;
        private int _remaining;
        private int _total;
        private bool _continuation;

        public ReadOnlySpan<byte> Bytes => _buffer.AsSpan(_start, _end - _start);
        public bool FullyBuffered => _remaining == 0 && !_continuation;
        public int MaximumRemaining =>
            (_continuation ? reader._maxLogicalPayloadLength - _total : 0)
            + _remaining
            + Bytes.Length;

        public void Advance(int count)
        {
            if ((uint)count > (uint)Bytes.Length)
            {
                throw new MalformedPacketException("Row exceeds the available payload.");
            }
            _start += count;
        }

        public async ValueTask BeginAsync(bool asynchronous, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // After a small row, share the ordinary reader's read-ahead window so short
            // rows need fewer stream reads. Wide fields keep their own bounded cursor.
            if (_total is > 0 and <= SmallWindowSize && reader.GetRowWindow() is { } window)
            {
                if (asynchronous)
                {
                    await reader.ReadAheadAsync(window, token).ConfigureAwait(false);
                }
                else
                {
                    reader.ReadAhead(window);
                }
            }

            _start = _end = _remaining = _total = 0;
            _continuation = true;
            // Enough to distinguish an EOF packet from an eight-byte length prefix.
            await FillAsync(9, asynchronous, token).ConfigureAwait(false);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask FillAsync(int minimum, bool asynchronous, CancellationToken token)
        {
            if (Bytes.Length >= minimum || FullyBuffered)
            {
                return;
            }

            Bytes.CopyTo(_buffer);
            _end -= _start;
            _start = 0;
            while (_end < minimum && !FullyBuffered)
            {
                if (_remaining == 0)
                {
                    PacketHeader header = asynchronous
                        ? await reader.ReadCheckedHeaderAsync(token).ConfigureAwait(false)
                        : reader.ReadCheckedHeader();
                    if (header.PayloadLength > reader._maxLogicalPayloadLength - _total)
                    {
                        throw reader.LogicalPayloadTooLarge();
                    }
                    // Consumers such as Dapper request sequential access even for tiny rows.
                    // Grow only at a message boundary and keep the full window for later rows
                    // even when a physical packet is larger than the window.
                    if (
                        _total == 0
                        && _buffer.Length < WindowSize
                        && header.PayloadLength > _buffer.Length
                    )
                    {
                        _buffer = new byte[
                            header.PayloadLength <= SmallWindowSize ? SmallWindowSize : WindowSize
                        ];
                    }
                    _total += header.PayloadLength;
                    _remaining = header.PayloadLength;
                    _continuation = _remaining == reader._maxPayloadPerPacket;
                    if (_remaining == 0)
                    {
                        break;
                    }
                }

                int count = Math.Min(_remaining, _buffer.Length - _end);
                if (asynchronous)
                {
                    await reader
                        .ReadExactAsync(_buffer.AsMemory(_end, count), token)
                        .ConfigureAwait(false);
                }
                else
                {
                    reader.ReadExact(_buffer.AsSpan(_end, count));
                }
                _end += count;
                _remaining -= count;
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        public async ValueTask ConsumeAsync(
            int count,
            Memory<byte> destination,
            bool asynchronous,
            CancellationToken token
        )
        {
            while (count > 0)
            {
                await FillAsync(1, asynchronous, token).ConfigureAwait(false);
                int chunk = Math.Min(count, Bytes.Length);
                if (chunk == 0)
                {
                    throw new MalformedPacketException("Truncated result field.");
                }
                if (!destination.IsEmpty)
                {
                    Bytes[..chunk].CopyTo(destination.Span);
                    destination = destination[chunk..];
                }
                Advance(chunk);
                count -= chunk;
            }
        }

        public async ValueTask DrainAsync(bool asynchronous, CancellationToken token)
        {
            while (!FullyBuffered)
            {
                _start = _end;
                await FillAsync(1, asynchronous, token).ConfigureAwait(false);
            }
            _start = _end;
        }
    }
}
