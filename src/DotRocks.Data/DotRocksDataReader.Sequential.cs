using System.Runtime.CompilerServices;
using System.Text;
using DotRocks.Data.Pooling;
using DotRocks.Data.Protocol.Results;

namespace DotRocks.Data;

public sealed partial class DotRocksDataReader
{
    private enum FieldOperation
    {
        Position,
        Materialize,
        Copy,
    }

    private SequentialRow? WideRow => _rowReader?.CurrentSequentialRow;
    private StreamReader? _characters;
    private long _characterOffset;

    // Synchronous I/O completes inline. Avoid allocating a Task for every chunk.
    private static int CompleteRead(ValueTask<int> read) =>
        read.IsCompletedSuccessfully ? read.Result : read.AsTask().GetAwaiter().GetResult();

    private SequentialRow PositionField(int ordinal)
    {
        ValidateReadableRow();
        if (WideRow!.Ordinal != ordinal)
        {
            CompleteRead(
                AccessFieldAsync(ordinal, FieldOperation.Position, false, CancellationToken.None)
            );
        }
        return WideRow!;
    }

    private async Task<T> ReadFieldAsync<T>(int ordinal, CancellationToken token)
    {
        await AccessFieldAsync(ordinal, FieldOperation.Materialize, true, token)
            .ConfigureAwait(false);
        return GetTypedFieldValue<T>(ordinal);
    }

    /// <inheritdoc />
    public override async Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (WideRow is null)
        {
            return IsDBNull(ordinal);
        }
        await AccessFieldAsync(ordinal, FieldOperation.Position, true, cancellationToken)
            .ConfigureAwait(false);
        return WideRow.IsNull;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> AccessFieldAsync(
        int ordinal,
        FieldOperation operation,
        bool asynchronous,
        CancellationToken token,
        long offset = 0,
        Memory<byte> buffer = default
    )
    {
        ValidateReadableRow();
        ValidateOrdinal(ordinal);
        SequentialRow row = WideRow!;
        // A text reader can request many small chunks from one cursor window.
        // Arm the I/O timeout only when the request may need more bytes.
        if (
            operation == FieldOperation.Copy
            && ordinal == row.Ordinal
            && !token.IsCancellationRequested
            && _operationScope?.Token.IsCancellationRequested != true
            && row.TryReadBuffered(offset, buffer.Span, out int copied)
        )
        {
            return copied;
        }
        if (ordinal > row.Ordinal)
        {
            ClearCharacterReader();
        }
        _operationScope?.ResumeTimeout();
        try
        {
            token.ThrowIfCancellationRequested();
            await row.MoveToAsync(ordinal, asynchronous, token).ConfigureAwait(false);
            if (operation == FieldOperation.Copy)
            {
                return await row.ReadAsync(offset, buffer, asynchronous, token)
                    .ConfigureAwait(false);
            }
            if (operation == FieldOperation.Materialize)
            {
                await row.MaterializeAsync(asynchronous, token).ConfigureAwait(false);
            }
            return 0;
        }
        catch (Exception ex)
            when (ex is OperationCanceledException
                || DotRocksPhysicalConnection.IsTransportFailure(ex)
            )
        {
            _currentRow = null;
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            if (_operationScope?.IsTimeout == true)
            {
                throw CreateRowTimeoutException(ex);
            }
            if (
                _operationScope?.IsCanceledByCancelMethod == true
                || _operationScope?.IsCanceledByExternalToken == true
            )
            {
                throw new OperationCanceledException(
                    "The DotRocks command was canceled.",
                    ex,
                    _operationScope.IsCanceledByExternalToken
                        ? _operationScope.ExternalToken
                        : _operationScope.OperationToken
                );
            }
            if (ex is OperationCanceledException)
            {
                throw;
            }
            throw DotRocksPhysicalConnection.TranslateTransportFailure(
                ex,
                "I/O failed while reading a StarRocks field.",
                _rowReader!.ConnectionId
            );
        }
        finally
        {
            _operationScope?.SuspendTimeout();
        }
    }

    private StreamReader OpenCharacterReader(int ordinal) =>
        new(
            new FieldStream(this, ordinal, _rowIndex),
            new UTF8Encoding(false),
            detectEncodingFromByteOrderMarks: false
        );

    private void ClearCharacterReader()
    {
        _characters?.Dispose();
        _characters = null;
        _characterOffset = 0;
    }

    private long ReadCharacters(
        int ordinal,
        long offset,
        char[] buffer,
        int bufferOffset,
        int length
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegative(bufferOffset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length);
        if (offset < _characterOffset)
        {
            throw new InvalidOperationException(
                "SequentialAccess requires increasing character offsets."
            );
        }
        _characters ??= OpenCharacterReader(ordinal);
        Span<char> discard = stackalloc char[512];
        while (_characterOffset < offset)
        {
            int read = _characters.Read(
                discard[..(int)Math.Min(discard.Length, offset - _characterOffset)]
            );
            if (read == 0)
            {
                return 0;
            }
            _characterOffset += read;
        }
        int count = _characters.ReadBlock(
            buffer,
            bufferOffset,
            Math.Min(length, buffer.Length - bufferOffset)
        );
        _characterOffset += count;
        return count;
    }

    // The reader owns the cursor. Disposing this view leaves any unread bytes for the next
    // column, row or reader close to drain. A stale stream must never consume another row.
    private sealed class FieldStream(DotRocksDataReader owner, int ordinal, int rowIndex) : Stream
    {
        private bool _disposed;
        private long _position;
        public override bool CanRead => !_disposed;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return CompleteRead(
                ReadCoreAsync(buffer.AsMemory(offset, count), false, CancellationToken.None)
            );
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        )
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => ReadCoreAsync(buffer, true, cancellationToken);

        private async ValueTask<int> ReadCoreAsync(
            Memory<byte> buffer,
            bool asynchronous,
            CancellationToken token
        )
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (owner._rowIndex != rowIndex || owner.WideRow?.Ordinal != ordinal)
            {
                throw new InvalidOperationException("The reader has moved past this field.");
            }
            int read = await owner
                .AccessFieldAsync(
                    ordinal,
                    FieldOperation.Copy,
                    asynchronous,
                    token,
                    _position,
                    buffer
                )
                .ConfigureAwait(false);
            _position += read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
