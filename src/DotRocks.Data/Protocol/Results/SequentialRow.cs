using System.Runtime.CompilerServices;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data.Protocol.Results;

/// <summary>
/// Walks a wide row in column order. Only explicitly materialized fields allocate their full
/// value. Skipped fields and streamed values pass through the packet cursor in bounded chunks.
/// </summary>
internal sealed class SequentialRow(
    PacketReader.PayloadCursor payload,
    IReadOnlyList<ColumnDefinition> columns,
    bool binary
)
{
    private readonly byte[]? _nulls = binary ? new byte[(columns.Count + 9) / 8] : null;
    private object? _value;
    private int _remaining;
    public int Ordinal { get; private set; }
    public bool IsNull { get; private set; }
    public int Length { get; private set; }
    public int Position => Length - _remaining;
    public bool Materialized { get; private set; }
    public object? Value => _value;

    public async ValueTask BeginAsync(bool asynchronous, CancellationToken token)
    {
        Ordinal = -1;
        _remaining = 0;
        _value = null;
        if (_nulls is not null)
        {
            if (payload.Bytes.IsEmpty || payload.Bytes[0] != 0)
            {
                throw new MalformedPacketException("Invalid binary result row header.");
            }
            payload.Advance(1);
            await payload
                .ConsumeAsync(_nulls.Length, _nulls, asynchronous, token)
                .ConfigureAwait(false);
        }
        await MoveToAsync(0, asynchronous, token).ConfigureAwait(false);
    }

    public async ValueTask MoveToAsync(int ordinal, bool asynchronous, CancellationToken token)
    {
        if (ordinal < Ordinal)
        {
            throw new InvalidOperationException(
                "SequentialAccess requires reading columns in increasing order."
            );
        }
        while (Ordinal < ordinal)
        {
            await payload
                .ConsumeAsync(_remaining, Memory<byte>.Empty, asynchronous, token)
                .ConfigureAwait(false);
            Ordinal++;
            _remaining = Length = 0;
            _value = null;
            Materialized = false;
            int bit = Ordinal + 2;
            IsNull = _nulls is not null && (_nulls[bit / 8] & (1 << (bit % 8))) != 0;
            if (IsNull)
            {
                Materialized = true;
                continue;
            }

            // The longest fixed-width binary encoding is TIME with a length byte and 12 bytes.
            await payload.FillAsync(13, asynchronous, token).ConfigureAwait(false);
            ReadHeader(columns[Ordinal]);
        }
    }

    private void ReadHeader(ColumnDefinition column)
    {
        var reader = new ProtocolReader(payload.Bytes);
        if (
            _nulls is not null
            && BinaryResultRowDecoder.DecodeScalar(ref reader, column) is { } scalar
        )
        {
            _value = scalar;
            Materialized = true;
        }
        else
        {
            ulong length = reader.ReadLengthEncodedInteger(out bool isNull);
            if (length > (ulong)(payload.MaximumRemaining - reader.Position))
            {
                throw new MalformedPacketException(
                    "Field length exceeds the remaining row payload."
                );
            }
            ColumnTypeMapper.ValidateTextLength(column, (int)length);
            IsNull = Materialized = isNull;
            Length = _remaining = (int)length;
        }
        payload.Advance(reader.Position);
    }

    public async ValueTask MaterializeAsync(bool asynchronous, CancellationToken token)
    {
        if (Materialized)
        {
            return;
        }
        if (Position != 0)
        {
            throw new InvalidOperationException("Cannot materialize a partially streamed field.");
        }
        ColumnDefinition column = columns[Ordinal];
        if (_remaining <= payload.Bytes.Length)
        {
            _value = ColumnTypeMapper.ParseTextValue(column, payload.Bytes[.._remaining]);
            payload.Advance(_remaining);
        }
        else
        {
            byte[] buffer = new byte[_remaining];
            await payload
                .ConsumeAsync(_remaining, buffer, asynchronous, token)
                .ConfigureAwait(false);
            _value =
                ColumnTypeMapper.GetFieldType(column) == typeof(byte[])
                    ? buffer
                    : ColumnTypeMapper.ParseTextValue(column, buffer);
        }
        _remaining = 0;
        Materialized = true;
    }

    // Only satisfy a complete, contiguous request here. A skip or refill must
    // use the timed path, and the next column may already be in the same window.
    public bool TryReadBuffered(long offset, Span<byte> destination, out int count)
    {
        count = Math.Min(_remaining, destination.Length);
        if (Materialized || offset != Position || count > payload.Bytes.Length)
        {
            count = 0;
            return false;
        }

        payload.Bytes[..count].CopyTo(destination);
        payload.Advance(count);
        _remaining -= count;
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReadAsync(
        long offset,
        Memory<byte> destination,
        bool asynchronous,
        CancellationToken token
    )
    {
        if (offset < Position || Materialized)
        {
            throw new InvalidOperationException(
                "SequentialAccess requires reading a field in increasing offset order."
            );
        }
        int skip = (int)Math.Min(offset - Position, _remaining);
        await payload
            .ConsumeAsync(skip, Memory<byte>.Empty, asynchronous, token)
            .ConfigureAwait(false);
        _remaining -= skip;
        int count = Math.Min(_remaining, destination.Length);
        await payload.ConsumeAsync(count, destination, asynchronous, token).ConfigureAwait(false);
        _remaining -= count;
        return count;
    }

    public async ValueTask FinishAsync(bool asynchronous, CancellationToken token)
    {
        await MoveToAsync(columns.Count - 1, asynchronous, token).ConfigureAwait(false);
        await payload
            .ConsumeAsync(_remaining, Memory<byte>.Empty, asynchronous, token)
            .ConfigureAwait(false);
        _remaining = 0;
        _value = null;
        await payload.FillAsync(1, asynchronous, token).ConfigureAwait(false);
        if (!payload.Bytes.IsEmpty)
        {
            throw new MalformedPacketException("Row contains trailing bytes.");
        }
    }
}
