using System.Buffers;
using System.Runtime.CompilerServices;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data.Protocol.Framing;

/// <summary>
/// Reads logical protocol messages from a stream, transparently reassembling multi-packet
/// payloads and verifying packet sequence ids. A connection that closes mid-message or a packet
/// arriving out of order raises <see cref="MalformedPacketException"/>.
/// </summary>
internal sealed partial class PacketReader
{
    public const int MaxMetadataBlockLength = 4 * 1024 * 1024;

    public const int MaxMetadataPayloadLength = 64 * 1024;

    public const int DefaultMaxLogicalPayloadLength = 64 * 1024 * 1024;

    // A physical connection lends its window to one command at a time. Scalars can read
    // ahead from the first packet. Public readers keep metadata and sequential reads exact.
    internal Lazy<byte[]>? RowBuffer { get; init; }
    private ReadOnlyMemory<byte> _pending;
    internal bool HasBufferedBytes => !_pending.IsEmpty;

    // Avoid allocating the large row window for one row and its EOF.
    private int _packetsBeforeReadAhead = 2;

    private readonly Stream _stream;
    private readonly byte[] _headerBuffer = new byte[MySqlPacket.HeaderLength];
    private readonly int _maxPayloadPerPacket;
    private readonly int _maxLogicalPayloadLength;

    public PacketReader(
        Stream stream,
        int maxPayloadPerPacket = MySqlPacket.MaxPacketPayloadLength,
        int maxLogicalPayloadLength = DefaultMaxLogicalPayloadLength
    )
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadPerPacket, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            maxPayloadPerPacket,
            MySqlPacket.MaxPacketPayloadLength
        );
        ArgumentOutOfRangeException.ThrowIfNegative(maxLogicalPayloadLength);
        _stream = stream;
        _maxPayloadPerPacket = maxPayloadPerPacket;
        _maxLogicalPayloadLength = maxLogicalPayloadLength;
    }

    /// <summary>The sequence id expected on the next packet.</summary>
    public byte SequenceId { get; private set; }

    /// <summary>Resets the expected sequence id at the start of a new command or protocol phase.</summary>
    public void ResetSequence(byte sequenceId = 0) => SequenceId = sequenceId;

    /// <summary>
    /// Reads one logical message payload into a pooled buffer. The caller must dispose the result
    /// once it has finished decoding, and must not retain anything that references the buffer.
    /// </summary>
    /// <remarks>
    /// Used by the result-row loop, where a fresh array per row was the read path's dominant
    /// allocation. A payload spanning continuation packets falls back to an exact-size array
    /// because its total length is not known until reassembly completes; those are rare (a value
    /// larger than one 16 MB packet) and the returned payload reports itself as unpooled.
    /// </remarks>
    public ValueTask<PooledPayload> ReadPayloadPooledAsync(
        CancellationToken cancellationToken = default
    ) => ReadPooledAsync(_maxLogicalPayloadLength, readAhead: true, cancellationToken);

    // Column definitions and their terminator must stay within the metadata budget.
    // Read exactly one packet so a later sequential reader still owns all row bytes.
    internal ValueTask<PooledPayload> ReadMetadataAsync(
        int remaining,
        CancellationToken cancellationToken
    ) => ReadPooledAsync(MetadataLimit(remaining), readAhead: false, cancellationToken);

    private int MetadataLimit(int remaining) =>
        Math.Min(Math.Min(MaxMetadataPayloadLength, remaining), _maxLogicalPayloadLength);

    private async ValueTask<PooledPayload> ReadPooledAsync(
        int maximumLength,
        bool readAhead,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (readAhead && GetRowWindow() is { } window)
        {
            await ReadAheadAsync(window, cancellationToken).ConfigureAwait(false);
        }
        PacketHeader header = await ReadCheckedHeaderAsync(cancellationToken).ConfigureAwait(false);
        if (header.PayloadLength >= _maxPayloadPerPacket)
        {
            byte[] reassembled = await ContinuePayloadAsync(
                    header,
                    cancellationToken,
                    maximumLength
                )
                .ConfigureAwait(false);
            return new PooledPayload(reassembled, reassembled.Length, pooled: false);
        }

        if (header.PayloadLength > maximumLength)
        {
            throw LogicalPayloadTooLarge(maximumLength);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(header.PayloadLength);
        try
        {
            await ReadExactAsync(buffer.AsMemory(0, header.PayloadLength), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }

        return new PooledPayload(buffer, header.PayloadLength, pooled: true);
    }

    /// <summary>
    /// Synchronous counterpart to <see cref="ReadPayloadPooledAsync"/>.
    /// </summary>
    public PooledPayload ReadPayloadPooled() =>
        ReadPooled(_maxLogicalPayloadLength, readAhead: true);

    internal PooledPayload ReadMetadata(int remaining) =>
        ReadPooled(MetadataLimit(remaining), readAhead: false);

    private PooledPayload ReadPooled(int maximumLength, bool readAhead)
    {
        if (readAhead && GetRowWindow() is { } window)
        {
            ReadAhead(window);
        }
        PacketHeader header = ReadCheckedHeader();
        if (header.PayloadLength >= _maxPayloadPerPacket)
        {
            byte[] reassembled = ContinuePayload(header, maximumLength);
            return new PooledPayload(reassembled, reassembled.Length, pooled: false);
        }

        if (header.PayloadLength > maximumLength)
        {
            throw LogicalPayloadTooLarge(maximumLength);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(header.PayloadLength);
        try
        {
            ReadExact(buffer.AsSpan(0, header.PayloadLength));
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }

        return new PooledPayload(buffer, header.PayloadLength, pooled: true);
    }

    /// <summary>Reads one logical message payload, reassembling continuation packets.</summary>
    public ValueTask<byte[]> ReadPayloadAsync(CancellationToken cancellationToken = default) =>
        ReadPayloadAsync(DefaultMaxLogicalPayloadLength, cancellationToken);

    // The first response usually suspends the entire read chain. Each ValueTask is
    // awaited once, so the runtime can reuse its state machine across commands.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<byte[]> ReadPayloadAsync(
        int maximumLength,
        CancellationToken cancellationToken = default
    )
    {
        maximumLength = Math.Min(maximumLength, _maxLogicalPayloadLength);
        PacketHeader header = await ReadCheckedHeaderAsync(cancellationToken).ConfigureAwait(false);

        // Fast path: a first packet shorter than the per-packet maximum is the whole logical
        // payload, so read straight into an exact-size result buffer — no intermediate
        // ArrayBufferWriter and no trailing copy. This is the common single-packet row case.
        if (header.PayloadLength < _maxPayloadPerPacket)
        {
            if (header.PayloadLength > maximumLength)
            {
                throw LogicalPayloadTooLarge(maximumLength);
            }

            if (header.PayloadLength == 0)
            {
                return [];
            }

            byte[] payload = new byte[header.PayloadLength];
            await ReadExactAsync(payload, cancellationToken).ConfigureAwait(false);
            return payload;
        }

        return await ContinuePayloadAsync(header, cancellationToken, maximumLength)
            .ConfigureAwait(false);
    }

    // Reassembles a payload that spans continuation packets, starting from its first header.
    private async ValueTask<byte[]> ContinuePayloadAsync(
        PacketHeader header,
        CancellationToken cancellationToken,
        int maximumLength = DefaultMaxLogicalPayloadLength
    )
    {
        maximumLength = Math.Min(maximumLength, _maxLogicalPayloadLength);
        var accumulator = new ArrayBufferWriter<byte>();
        while (true)
        {
            if (header.PayloadLength > 0)
            {
                if (header.PayloadLength > maximumLength - accumulator.WrittenCount)
                {
                    throw LogicalPayloadTooLarge(maximumLength);
                }

                Memory<byte> destination = accumulator.GetMemory(header.PayloadLength)[
                    ..header.PayloadLength
                ];
                await ReadExactAsync(destination, cancellationToken).ConfigureAwait(false);
                accumulator.Advance(header.PayloadLength);
            }

            if (header.PayloadLength < _maxPayloadPerPacket)
            {
                break;
            }

            header = await ReadCheckedHeaderAsync(cancellationToken).ConfigureAwait(false);
        }

        return accumulator.WrittenSpan.ToArray();
    }

    /// <summary>Synchronously reads one logical message payload.</summary>
    public byte[] ReadPayload(int maximumLength = DefaultMaxLogicalPayloadLength)
    {
        maximumLength = Math.Min(maximumLength, _maxLogicalPayloadLength);
        PacketHeader header = ReadCheckedHeader();
        if (header.PayloadLength < _maxPayloadPerPacket)
        {
            if (header.PayloadLength > maximumLength)
            {
                throw LogicalPayloadTooLarge(maximumLength);
            }

            if (header.PayloadLength == 0)
            {
                return [];
            }

            byte[] payload = new byte[header.PayloadLength];
            ReadExact(payload);
            return payload;
        }

        return ContinuePayload(header, maximumLength);
    }

    // Synchronous counterpart to ContinuePayloadAsync.
    private byte[] ContinuePayload(
        PacketHeader header,
        int maximumLength = DefaultMaxLogicalPayloadLength
    )
    {
        maximumLength = Math.Min(maximumLength, _maxLogicalPayloadLength);
        var accumulator = new ArrayBufferWriter<byte>();
        while (true)
        {
            if (header.PayloadLength > 0)
            {
                if (header.PayloadLength > maximumLength - accumulator.WrittenCount)
                {
                    throw LogicalPayloadTooLarge(maximumLength);
                }

                Span<byte> destination = accumulator.GetSpan(header.PayloadLength)[
                    ..header.PayloadLength
                ];
                ReadExact(destination);
                accumulator.Advance(header.PayloadLength);
            }

            if (header.PayloadLength < _maxPayloadPerPacket)
            {
                break;
            }

            header = ReadCheckedHeader();
        }

        return accumulator.WrittenSpan.ToArray();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<PacketHeader> ReadCheckedHeaderAsync(
        CancellationToken cancellationToken
    )
    {
        await ReadExactAsync(_headerBuffer, cancellationToken).ConfigureAwait(false);
        return CheckSequence(PacketHeader.Parse(_headerBuffer));
    }

    private PacketHeader ReadCheckedHeader() => CheckSequence(ReadHeader());

    private PacketHeader CheckSequence(PacketHeader header)
    {
        if (header.SequenceId != SequenceId)
        {
            throw new MalformedPacketException(
                $"Out-of-order packet: expected sequence id {SequenceId} but received {header.SequenceId}."
            );
        }

        SequenceId = unchecked((byte)(SequenceId + 1));
        return header;
    }

    private MalformedPacketException LogicalPayloadTooLarge(int? maximumLength = null) =>
        new(
            $"Logical packet payload exceeded the configured maximum of {maximumLength ?? _maxLogicalPayloadLength} byte(s)."
        )
        {
            IsPayloadTooLarge = true,
        };

    private PacketHeader ReadHeader()
    {
        ReadExact(_headerBuffer);
        return PacketHeader.Parse(_headerBuffer);
    }

    // A single short read is sufficient. Framing completes split headers and bodies
    // through ReadExact without waiting for the entire window to fill.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask ReadAheadAsync(byte[] window, CancellationToken cancellationToken)
    {
        if (_pending.IsEmpty)
        {
            int read = await _stream.ReadAsync(window, cancellationToken).ConfigureAwait(false);
            _pending = window.AsMemory(0, read);
        }
    }

    internal void ReadAhead(byte[] window)
    {
        if (_pending.IsEmpty)
        {
            int read = _stream.Read(window);
            _pending = window.AsMemory(0, read);
        }
    }

    internal void EnsureNoBufferedBytes()
    {
        // Do not hide unsolicited data from the pool's socket-liveness check.
        if (HasBufferedBytes)
        {
            throw new MalformedPacketException("Unexpected bytes after the result terminator.");
        }
    }

    // Decode complete rows directly out of the window before another read can refill it.
    // Split headers, split payloads and continuation packets use the regular framing path.
    internal bool TryReadBufferedRow(out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (_pending.Length < MySqlPacket.HeaderLength)
        {
            return false;
        }
        PacketHeader header = PacketHeader.Parse(_pending.Span);
        int length = header.PayloadLength;
        if (length >= _maxPayloadPerPacket || length > _pending.Length - MySqlPacket.HeaderLength)
        {
            return false;
        }

        CheckSequence(header);
        if (length > _maxLogicalPayloadLength)
        {
            throw LogicalPayloadTooLarge();
        }
        payload = _pending.Span.Slice(MySqlPacket.HeaderLength, length);
        _pending = _pending[(MySqlPacket.HeaderLength + length)..];
        return true;
    }

    private byte[]? GetRowWindow()
    {
        if (RowBuffer is null || !_pending.IsEmpty)
        {
            return null;
        }
        if (_packetsBeforeReadAhead > 0 && !RowBuffer.IsValueCreated)
        {
            _packetsBeforeReadAhead--;
            return null;
        }
        return RowBuffer.Value;
    }

    private int CopyPending(Span<byte> destination)
    {
        int count = Math.Min(destination.Length, _pending.Length);
        _pending.Span[..count].CopyTo(destination);
        _pending = _pending[count..];
        return count;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask ReadExactAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            if (!_pending.IsEmpty)
            {
                buffer = buffer[CopyPending(buffer.Span)..];
                if (buffer.IsEmpty)
                {
                    return;
                }
            }
            await _stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new MalformedPacketException(
                "The connection closed before the expected packet bytes were received.",
                ex
            );
        }
    }

    private void ReadExact(Span<byte> buffer)
    {
        try
        {
            if (!_pending.IsEmpty)
            {
                buffer = buffer[CopyPending(buffer)..];
                if (buffer.IsEmpty)
                {
                    return;
                }
            }
            _stream.ReadExactly(buffer);
        }
        catch (EndOfStreamException ex)
        {
            throw new MalformedPacketException(
                "The connection closed before the expected packet bytes were received.",
                ex
            );
        }
    }
}
