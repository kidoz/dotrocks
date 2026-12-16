using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data.Protocol.Results;

/// <summary>
/// Reads result-set rows packet by packet until the terminating EOF packet, surfacing an ERR
/// packet sent in place of a row (a server that aborts the query mid-stream — timeout, kill —
/// reports the real server error that way) as the corresponding exception. This is the single
/// home for the row-loop packet rules; create instances via <see cref="ForText"/> or
/// <see cref="ForBinary"/> to select the row encoding.
/// </summary>
internal sealed class ResultRowReader
{
    private readonly PacketReader _reader;
    private readonly uint? _connectionId;
    private readonly bool _binary;
    private bool _isConsumed;
    private bool _reuseTextRow;
    private object?[]? _textRow;
    private PacketReader.PayloadCursor? _cursor;
    private SequentialRow? _wideRow;
    public SequentialRow? CurrentSequentialRow { get; private set; }

    // Only the forward-only public reader opts in. Buffered results and direct protocol
    // consumers own each returned row independently.
    internal void EnableRowReuse() => _reuseTextRow = !_binary;

    public void EnableSequentialAccess() => _cursor = new PacketReader.PayloadCursor(_reader);

    private ResultRowReader(
        PacketReader reader,
        IReadOnlyList<ColumnDefinition> columns,
        uint? connectionId,
        bool binary
    )
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(columns);
        _reader = reader;
        Columns = columns;
        _connectionId = connectionId;
        _binary = binary;
    }

    /// <summary>Creates a reader for text-protocol rows (<c>COM_QUERY</c> responses).</summary>
    public static ResultRowReader ForText(
        PacketReader reader,
        IReadOnlyList<ColumnDefinition> columns,
        uint? connectionId
    ) => new(reader, columns, connectionId, binary: false);

    /// <summary>Creates a reader for binary-protocol rows (<c>COM_STMT_EXECUTE</c> responses).</summary>
    public static ResultRowReader ForBinary(
        PacketReader reader,
        IReadOnlyList<ColumnDefinition> columns,
        uint? connectionId
    ) => new(reader, columns, connectionId, binary: true);

    public IReadOnlyList<ColumnDefinition> Columns { get; }

    public bool IsConsumed => _isConsumed;

    public uint? ConnectionId => _connectionId;

    public async ValueTask<object?[]?> ReadRowAsync(CancellationToken cancellationToken)
    {
        if (_isConsumed)
        {
            return null;
        }

        if (_cursor is not null)
        {
            return await ReadSequentialAsync(_cursor, true, cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_reader.TryReadBufferedRow(out var buffered))
        {
            return DecodeRowPayload(buffered);
        }

        using PooledPayload rowPayload = await _reader
            .ReadPayloadPooledAsync(cancellationToken)
            .ConfigureAwait(false);
        return DecodeRowPayload(rowPayload.Span);
    }

    public object?[]? ReadRow()
    {
        if (_isConsumed)
        {
            return null;
        }

        if (_cursor is not null)
        {
            var read = ReadSequentialAsync(_cursor, false, CancellationToken.None);
            return read.IsCompletedSuccessfully
                ? read.Result
                : read.AsTask().GetAwaiter().GetResult();
        }

        if (_reader.TryReadBufferedRow(out var buffered))
        {
            return DecodeRowPayload(buffered);
        }

        using PooledPayload rowPayload = _reader.ReadPayloadPooled();
        return DecodeRowPayload(rowPayload.Span);
    }

    private async ValueTask<object?[]?> ReadSequentialAsync(
        PacketReader.PayloadCursor cursor,
        bool asynchronous,
        CancellationToken token
    )
    {
        if (CurrentSequentialRow is not null)
        {
            await CurrentSequentialRow.FinishAsync(asynchronous, token).ConfigureAwait(false);
            CurrentSequentialRow = null;
        }
        await BeginPayloadAsync(cursor, asynchronous, token).ConfigureAwait(false);
        if (_isConsumed)
        {
            return null;
        }
        if (cursor.FullyBuffered)
        {
            return DecodeValues(cursor.Bytes);
        }
        _textRow = null;
        _wideRow ??= new SequentialRow(cursor, Columns, _binary);
        await _wideRow.BeginAsync(asynchronous, token).ConfigureAwait(false);
        CurrentSequentialRow = _wideRow;
        // A non-null row denotes successful positioning. Accessors read from the cursor.
        return [];
    }

    private async ValueTask DrainSequentialAsync(
        PacketReader.PayloadCursor cursor,
        bool asynchronous,
        CancellationToken token
    )
    {
        await cursor.DrainAsync(asynchronous, token).ConfigureAwait(false);
        CurrentSequentialRow = null;
        while (!_isConsumed)
        {
            await BeginPayloadAsync(cursor, asynchronous, token).ConfigureAwait(false);
            await cursor.DrainAsync(asynchronous, token).ConfigureAwait(false);
        }
    }

    private async ValueTask BeginPayloadAsync(
        PacketReader.PayloadCursor cursor,
        bool asynchronous,
        CancellationToken token
    )
    {
        await cursor.BeginAsync(asynchronous, token).ConfigureAwait(false);
        if (!cursor.FullyBuffered && ResultPacket.IsError(cursor.Bytes))
        {
            // Cap diagnostic text at the cursor window, but consume the complete error
            // before releasing the connection.
            DotRocksException error = ResultPacket.ReadError(cursor.Bytes, _connectionId);
            await cursor.DrainAsync(asynchronous, token).ConfigureAwait(false);
            FinishRows();
            throw error;
        }
        CheckTerminator(cursor.Bytes);
    }

    // A single buffered packet often completes the result after ExecuteScalar.
    // Leave further rows, partial packets and sequential cursors to the timed drain.
    internal bool TryDrainBufferedPacket()
    {
        if (_cursor is null && !_isConsumed && _reader.TryReadBufferedRow(out var payload))
        {
            CheckTerminator(payload);
        }
        return _isConsumed;
    }

    /// <summary>
    /// Consumes the remaining row packets without decoding their values. This keeps the connection
    /// at a clean packet boundary when a caller abandons a result while avoiding allocations for
    /// values that will never be observed.
    /// </summary>
    public async ValueTask DrainAsync(CancellationToken cancellationToken)
    {
        if (_cursor is not null)
        {
            await DrainSequentialAsync(_cursor, true, cancellationToken).ConfigureAwait(false);
            return;
        }
        while (!_isConsumed)
        {
            using PooledPayload rowPayload = await _reader
                .ReadPayloadPooledAsync(cancellationToken)
                .ConfigureAwait(false);
            CheckTerminator(rowPayload.Span);
        }
    }

    public void Drain()
    {
        if (_cursor is not null)
        {
            DrainSequentialAsync(_cursor, false, CancellationToken.None)
                .AsTask()
                .GetAwaiter()
                .GetResult();
            return;
        }
        while (!_isConsumed)
        {
            using PooledPayload rowPayload = _reader.ReadPayloadPooled();
            CheckTerminator(rowPayload.Span);
        }
    }

    private object?[]? DecodeRowPayload(ReadOnlySpan<byte> rowPayload)
    {
        CheckTerminator(rowPayload);
        return _isConsumed ? null : DecodeValues(rowPayload);
    }

    private object?[] DecodeValues(ReadOnlySpan<byte> payload)
    {
        if (_binary)
        {
            return BinaryResultRowDecoder.Decode(payload, Columns);
        }
        if (_reuseTextRow)
        {
            _textRow ??= new object?[Columns.Count];
        }
        return TextResultParser.ReadTextRow(payload, Columns, _textRow);
    }

    // Only EOF terminates rows. A leading 0x00 can be an empty string or a binary row.
    private void CheckTerminator(ReadOnlySpan<byte> rowPayload)
    {
        if (ResultPacket.IsError(rowPayload))
        {
            FinishRows();
            throw ResultPacket.ReadError(rowPayload, _connectionId);
        }

        if (ResultPacket.IsEndOfResultSet(rowPayload))
        {
            ResultPacket.EnsureSingleResultTerminator(rowPayload);
            FinishRows();
        }
    }

    private void FinishRows()
    {
        _reader.EnsureNoBufferedBytes();
        _textRow = null;
        _isConsumed = true;
    }
}
