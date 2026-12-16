using System.Collections;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using DotRocks.Data.Pooling;
using DotRocks.Data.Protocol;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data;

/// <summary>
/// Reads rows returned by a DotRocks command.
/// </summary>
/// <remarks>
/// <para>
/// Rows stream one at a time: memory use is bounded by the widest single row, not by the size
/// of the result set, so a large scan does not have to fit in memory. Row iteration is bounded
/// by the command's <c>CommandTimeout</c>, which is re-armed for each row fetch, and by
/// <c>DbCommand.Cancel()</c>.
/// </para>
/// <para>
/// With <c>CommandBehavior.SequentialAccess</c>, read columns and offsets in increasing order.
/// On wide rows, <see cref="GetStream"/>, <see cref="GetTextReader"/>, <see cref="GetBytes"/>
/// and <see cref="GetChars"/> with a destination buffer read incrementally. Finish using the
/// stream before advancing to another column or row. Whole-value accessors still materialize
/// the requested field. The logical packet size limit applies in both modes.
/// </para>
/// </remarks>
public sealed partial class DotRocksDataReader
    : DbDataReader,
        IEnumerable<IDataRecord>,
        IDbColumnSchemaGenerator
{
    private const ushort NotNullColumnFlag = 0x0001;
    private readonly IReadOnlyList<QueryResult>? _bufferedResults;
    private readonly long _streamingRecordsAffected;
    private readonly ResultRowReader? _rowReader;
    private IReadOnlyList<ColumnDefinition> _columns;
    private readonly DotRocksConnection? _connection;
    private readonly CommandBehavior _behavior;
    private ReadOnlyCollection<DbColumn>? _columnSchema;
    private object?[]? _currentRow;
    private object?[]? _prefetchedRow;
    private int _rowIndex = -1;
    private int _bufferedIndex;
    private bool _isClosed;
    private bool _isConsumed;
    private bool _connectionCompletionReported;
    private bool _hasPrefetchedRow;
    private Dictionary<string, int>? _ordinalsByName;
    private ActiveOperationScope? _operationScope;
    private CancellationTokenRegistration _operationAbortRegistration;

    internal DotRocksDataReader(
        QueryResult result,
        DotRocksConnection? connection = null,
        CommandBehavior behavior = CommandBehavior.Default
    )
    {
        _bufferedResults = [result];
        _columns = result.Columns;
        _connection = connection;
        _behavior = behavior;
    }

    internal DotRocksDataReader(
        IReadOnlyList<QueryResult> results,
        DotRocksConnection? connection,
        CommandBehavior behavior
    )
    {
        ArgumentNullException.ThrowIfNull(results);
        _bufferedResults = results;
        _columns = results.Count > 0 ? results[0].Columns : [];
        _connection = connection;
        _behavior = behavior;
    }

    internal DotRocksDataReader(
        StreamingQueryResult result,
        DotRocksConnection? connection = null,
        CommandBehavior behavior = CommandBehavior.Default
    )
    {
        _streamingRecordsAffected = result.RecordsAffected;
        _rowReader = result.RowReader;
        _rowReader?.EnableRowReuse();
        if ((behavior & CommandBehavior.SequentialAccess) != 0)
        {
            _rowReader?.EnableSequentialAccess();
        }
        _columns = result.Columns;
        _connection = connection;
        _behavior = behavior;
        _isConsumed = !result.HasResultSet;
    }

    private QueryResult? CurrentBufferedResult =>
        _bufferedResults is not null && _bufferedIndex < _bufferedResults.Count
            ? _bufferedResults[_bufferedIndex]
            : null;

    // SchemaOnly surfaces column metadata but no rows; SingleRow surfaces at most one row from
    // the first result set. Rows the server sends beyond these limits are drained when the reader closes so
    // the connection is left at a clean packet boundary.
    private bool SuppressesRows => (_behavior & CommandBehavior.SchemaOnly) != 0;

    private bool IsRowLimitReached =>
        (_behavior & CommandBehavior.SingleRow) != 0 && _rowIndex >= 0;

    /// <inheritdoc />
    public override object this[int ordinal] => GetValue(ordinal);

    /// <inheritdoc />
    public override object this[string name] => GetValue(GetOrdinal(name));

    /// <inheritdoc />
    public override int Depth => 0;

    /// <inheritdoc />
    public override int FieldCount => _columns.Count;

    /// <inheritdoc />
    public override bool HasRows =>
        !SuppressesRows
        && (
            _bufferedResults is not null
                ? CurrentBufferedResult?.Rows.Count > 0
                : HasStreamingRows()
        );

    /// <inheritdoc />
    public override bool IsClosed => _isClosed;

    /// <summary>
    /// True while rows of the result may still be unread on the wire, which is until the reader
    /// closes. No other command can be sent on the connection in the meantime.
    /// </summary>
    internal bool HasPendingResult =>
        !_isConsumed && !_connectionCompletionReported && _rowReader is not null;

    /// <inheritdoc />
    public override int RecordsAffected =>
        RecordsAffectedCore > int.MaxValue ? int.MaxValue : (int)RecordsAffectedCore;

    /// <inheritdoc />
    public override bool GetBoolean(int ordinal)
    {
        object value = GetNonNullValue(ordinal);
        return value is bool typed ? typed : Convert.ToBoolean(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override byte GetByte(int ordinal)
    {
        object value = GetNonNullValue(ordinal);
        return value is byte typed ? typed : Convert.ToByte(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override long GetBytes(
        int ordinal,
        long dataOffset,
        byte[]? buffer,
        int bufferOffset,
        int length
    )
    {
        if (
            WideRow is not null
            && GetFieldType(ordinal) == typeof(byte[])
            && PositionField(ordinal) is { Materialized: false } field
        )
        {
            if (buffer is null)
            {
                return field.Length;
            }
            ArgumentOutOfRangeException.ThrowIfNegative(dataOffset);
            ArgumentOutOfRangeException.ThrowIfNegative(bufferOffset);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length);
            return CompleteRead(
                AccessFieldAsync(
                    ordinal,
                    FieldOperation.Copy,
                    false,
                    CancellationToken.None,
                    dataOffset,
                    buffer.AsMemory(bufferOffset, Math.Min(length, buffer.Length - bufferOffset))
                )
            );
        }
        byte[] bytes = GetFieldValue<byte[]>(ordinal);
        if (buffer is null)
        {
            return bytes.Length;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(dataOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(bufferOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length);

        if (dataOffset >= bytes.Length || length == 0 || bufferOffset == buffer.Length)
        {
            return 0;
        }

        int sourceOffset =
            dataOffset > int.MaxValue
                ? throw new ArgumentOutOfRangeException(nameof(dataOffset))
                : (int)dataOffset;
        int count = Math.Min(length, bytes.Length - sourceOffset);
        count = Math.Min(count, buffer.Length - bufferOffset);
        Array.Copy(bytes, sourceOffset, buffer, bufferOffset, count);
        return count;
    }

    /// <summary>
    /// Returns the column's bytes as a stream.
    /// </summary>
    /// <remarks>
    /// With sequential access, a wide row can return a forward-only stream tied to the current
    /// field. Otherwise the stream reads the materialized bytes. A NULL yields an empty stream.
    /// </remarks>
    /// <param name="ordinal">The zero-based column ordinal.</param>
    /// <returns>A read-only stream over the column's bytes.</returns>
    public override Stream GetStream(int ordinal)
    {
        if (
            WideRow is not null
            && GetFieldType(ordinal) == typeof(byte[])
            && PositionField(ordinal) is { Materialized: false }
        )
        {
            return new FieldStream(this, ordinal, _rowIndex);
        }
        object value = GetValue(ordinal);
        if (value is DBNull)
        {
            return new MemoryStream([], writable: false);
        }

        byte[] bytes = value as byte[] ?? GetFieldValue<byte[]>(ordinal);
        return new MemoryStream(bytes, writable: false);
    }

    /// <summary>
    /// Returns the column's text as a reader.
    /// </summary>
    /// <remarks>
    /// With sequential access, wide text fields are decoded incrementally from UTF-8. Dispose
    /// the text reader before advancing to another column or row. A NULL yields an empty reader.
    /// </remarks>
    /// <param name="ordinal">The zero-based column ordinal.</param>
    /// <returns>A reader over the column's text.</returns>
    public override TextReader GetTextReader(int ordinal)
    {
        if (
            WideRow is not null
            && GetFieldType(ordinal) == typeof(string)
            && PositionField(ordinal) is { Materialized: false }
        )
        {
            return OpenCharacterReader(ordinal);
        }
        return GetValue(ordinal) is DBNull
            ? new StringReader(string.Empty)
            : new StringReader(GetString(ordinal));
    }

    /// <inheritdoc />
    public override char GetChar(int ordinal) =>
        Convert.ToChar(GetNonNullValue(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public override long GetChars(
        int ordinal,
        long dataOffset,
        char[]? buffer,
        int bufferOffset,
        int length
    )
    {
        if (
            WideRow is not null
            && buffer is not null
            && GetFieldType(ordinal) == typeof(string)
            && PositionField(ordinal) is { Materialized: false }
        )
        {
            return ReadCharacters(ordinal, dataOffset, buffer, bufferOffset, length);
        }
        string text = GetString(ordinal);
        if (buffer is null)
        {
            return text.Length;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(dataOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(bufferOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bufferOffset, buffer.Length);

        if (dataOffset >= text.Length || length == 0 || bufferOffset == buffer.Length)
        {
            return 0;
        }

        int sourceOffset =
            dataOffset > int.MaxValue
                ? throw new ArgumentOutOfRangeException(nameof(dataOffset))
                : (int)dataOffset;
        int count = Math.Min(length, text.Length - sourceOffset);
        count = Math.Min(count, buffer.Length - bufferOffset);
        text.CopyTo(sourceOffset, buffer, bufferOffset, count);
        return count;
    }

    /// <inheritdoc />
    public override string GetDataTypeName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return ColumnTypeMapper.GetDataTypeName(_columns[ordinal].ColumnType);
    }

    /// <inheritdoc />
    public override DateTime GetDateTime(int ordinal) =>
        Convert.ToDateTime(GetNonNullValue(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public override decimal GetDecimal(int ordinal)
    {
        object cell = GetCell(ordinal);
        if (cell is StrongBox<decimal> number)
        {
            return number.Value;
        }
        object value = RequireNonNull(Snapshot(cell));
        return value is DotRocksDecimal dotRocksDecimal
            ? dotRocksDecimal.ToDecimal()
            : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override double GetDouble(int ordinal)
    {
        object value = GetNonNullValue(ordinal);
        return value is double typed
            ? typed
            : Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override Type GetFieldType(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return ColumnTypeMapper.GetFieldType(_columns[ordinal]);
    }

    /// <inheritdoc />
    public override T GetFieldValue<T>(int ordinal) => GetTypedFieldValue<T>(ordinal);

    private T GetTypedFieldValue<T>(int ordinal)
    {
        object cell = GetCell(ordinal);
        return cell is StrongBox<T> number
            ? number.Value!
            : (T)GetTypedFieldValue(ordinal, typeof(T), Snapshot(cell))!;
    }

    /// <inheritdoc />
    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return WideRow is null
            ? Task.FromResult(GetFieldValue<T>(ordinal))
            : ReadFieldAsync<T>(ordinal, cancellationToken);
    }

    /// <inheritdoc />
    public override float GetFloat(int ordinal)
    {
        object value = GetNonNullValue(ordinal);
        return value is float typed ? typed : Convert.ToSingle(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override Guid GetGuid(int ordinal)
    {
        object value = GetNonNullValue(ordinal);
        return value switch
        {
            Guid guid => guid,
            byte[] { Length: 16 } bytes => new Guid(bytes),
            string text => Guid.Parse(text),
            _ => Guid.Parse(
                Convert.ToString(value, CultureInfo.InvariantCulture)
                    ?? throw new InvalidCastException("Column value cannot be converted to Guid.")
            ),
        };
    }

    /// <inheritdoc />
    public override short GetInt16(int ordinal)
    {
        object value = GetNonNullValue(ordinal);
        return value is short typed ? typed : Convert.ToInt16(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override int GetInt32(int ordinal)
    {
        object cell = GetCell(ordinal);
        if (cell is StrongBox<int> number)
        {
            return number.Value;
        }
        object value = RequireNonNull(Snapshot(cell));
        return value is int typed ? typed : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override long GetInt64(int ordinal)
    {
        object cell = GetCell(ordinal);
        if (cell is StrongBox<long> number)
        {
            return number.Value;
        }
        object value = RequireNonNull(Snapshot(cell));
        return value is long typed ? typed : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public override string GetName(int ordinal)
    {
        ValidateOrdinal(ordinal);
        return _columns[ordinal].Name;
    }

    /// <inheritdoc />
    [SuppressMessage(
        "Usage",
        "CA2201:Do not raise reserved exception types",
        Justification = "DbDataReader.GetOrdinal conventionally reports a missing column with IndexOutOfRangeException."
    )]
    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        // Reading by name inside a row loop is common, and a linear scan makes it cost O(columns)
        // per access. Build the lookup once per result set instead; the first duplicate name wins,
        // matching the scan order this replaces.
        if (_ordinalsByName is null)
        {
            var ordinals = new Dictionary<string, int>(
                _columns.Count,
                StringComparer.OrdinalIgnoreCase
            );
            for (int i = 0; i < _columns.Count; i++)
            {
                ordinals.TryAdd(_columns[i].Name, i);
            }

            _ordinalsByName = ordinals;
        }

        return _ordinalsByName.TryGetValue(name, out int ordinal)
            ? ordinal
            : throw new IndexOutOfRangeException($"Column '{name}' was not found.");
    }

    /// <inheritdoc />
    public override string GetString(int ordinal)
    {
        object value = GetNonNullValue(ordinal);
        if (value is string text)
        {
            return text;
        }

        // Convert.ToString(byte[]) would silently return the type name "System.Byte[]"; binary
        // values must fail explicitly and be read with GetBytes or GetFieldValue<byte[]>.
        if (value is byte[])
        {
            throw new InvalidCastException(
                "Binary column values cannot be read with GetString; use GetBytes or GetFieldValue<byte[]>."
            );
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture)
            ?? throw new InvalidCastException("Column value cannot be converted to string.");
    }

    /// <inheritdoc />
    public override object GetValue(int ordinal) => Snapshot(GetCell(ordinal));

    // Mutable cells belong to the reader. Public object access must always return
    // a snapshot that remains valid after Read advances to the next row.
    private static object Snapshot(object cell) => cell is IStrongBox number ? number.Value! : cell;

    private object GetCell(int ordinal)
    {
        ValidateReadableRow();
        ValidateOrdinal(ordinal);
        if (WideRow is { } field)
        {
            if (field.Ordinal != ordinal || !field.Materialized)
            {
                CompleteRead(
                    AccessFieldAsync(
                        ordinal,
                        FieldOperation.Materialize,
                        false,
                        CancellationToken.None
                    )
                );
            }
            return UnsupportedDateValue.GetValue(field.Value);
        }
        object?[] row = _currentRow!;
        return UnsupportedDateValue.GetValue(row[ordinal]);
    }

    /// <inheritdoc />
    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    /// <inheritdoc />
    public override bool IsDBNull(int ordinal)
    {
        ValidateReadableRow();
        ValidateOrdinal(ordinal);
        return WideRow is null
            ? _currentRow![ordinal] is null or DBNull
            : PositionField(ordinal).IsNull;
    }

    /// <inheritdoc />
    public ReadOnlyCollection<DbColumn> GetColumnSchema()
    {
        if (_isClosed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        return _columnSchema ??= BuildColumnSchema();
    }

    /// <inheritdoc />
    public override Task<ReadOnlyCollection<DbColumn>> GetColumnSchemaAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GetColumnSchema());
    }

    /// <inheritdoc />
    public override bool NextResult()
    {
        if (_isClosed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        // Only buffered batches expose multiple result sets; the streaming single-command path
        // has exactly one. Advancing resets row positioning and re-points the column metadata.
        if (
            (_behavior & (CommandBehavior.SingleResult | CommandBehavior.SingleRow)) != 0
            || _bufferedResults is null
            || _bufferedIndex + 1 >= _bufferedResults.Count
        )
        {
            return false;
        }

        _bufferedIndex++;
        _columns = _bufferedResults[_bufferedIndex].Columns;
        _columnSchema = null;
        // The name lookup is built lazily per result set; keeping the previous one would silently
        // serve the old column positions against the new columns.
        _ordinalsByName = null;
        _currentRow = null;
        _rowIndex = -1;
        _isConsumed = false;
        return true;
    }

    /// <inheritdoc />
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NextResult());
    }

    /// <inheritdoc />
    public override DataTable GetSchemaTable()
    {
        if (_isClosed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        var schemaTable = new DataTable("SchemaTable") { Locale = CultureInfo.InvariantCulture };
        schemaTable.Columns.Add(SchemaTableColumn.ColumnName, typeof(string));
        schemaTable.Columns.Add(SchemaTableColumn.ColumnOrdinal, typeof(int));
        schemaTable.Columns.Add(SchemaTableColumn.ColumnSize, typeof(int));
        schemaTable.Columns.Add(SchemaTableColumn.DataType, typeof(Type));
        schemaTable.Columns.Add("DataTypeName", typeof(string));
        schemaTable.Columns.Add(SchemaTableColumn.AllowDBNull, typeof(bool));
        schemaTable.Columns.Add(SchemaTableColumn.BaseColumnName, typeof(string));
        schemaTable.Columns.Add(SchemaTableColumn.BaseTableName, typeof(string));
        schemaTable.Columns.Add(SchemaTableColumn.BaseSchemaName, typeof(string));
        schemaTable.Columns.Add(SchemaTableColumn.IsAliased, typeof(bool));
        schemaTable.Columns.Add(SchemaTableColumn.IsExpression, typeof(bool));
        schemaTable.Columns.Add(SchemaTableColumn.IsKey, typeof(bool));
        schemaTable.Columns.Add(SchemaTableColumn.IsLong, typeof(bool));
        schemaTable.Columns.Add(SchemaTableColumn.IsUnique, typeof(bool));

        foreach (DbColumn column in GetColumnSchema())
        {
            DataRow row = schemaTable.NewRow();
            row[SchemaTableColumn.ColumnName] = column.ColumnName;
            row[SchemaTableColumn.ColumnOrdinal] = column.ColumnOrdinal ?? 0;
            row[SchemaTableColumn.ColumnSize] = column.ColumnSize ?? -1;
            row[SchemaTableColumn.DataType] = column.DataType ?? typeof(object);
            row["DataTypeName"] = column.DataTypeName ?? string.Empty;
            row[SchemaTableColumn.AllowDBNull] = column.AllowDBNull ?? true;
            row[SchemaTableColumn.BaseColumnName] = (object?)column.BaseColumnName ?? DBNull.Value;
            row[SchemaTableColumn.BaseTableName] = (object?)column.BaseTableName ?? DBNull.Value;
            row[SchemaTableColumn.BaseSchemaName] = (object?)column.BaseSchemaName ?? DBNull.Value;
            row[SchemaTableColumn.IsAliased] = column.IsAliased ?? false;
            row[SchemaTableColumn.IsExpression] = column.IsExpression ?? false;
            row[SchemaTableColumn.IsKey] = column.IsKey ?? false;
            row[SchemaTableColumn.IsLong] = column.IsLong ?? false;
            row[SchemaTableColumn.IsUnique] = column.IsUnique ?? false;
            schemaTable.Rows.Add(row);
        }

        return schemaTable;
    }

    /// <inheritdoc />
    public override bool Read()
    {
        if (_isClosed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        if (_bufferedResults is not null)
        {
            if (SuppressesRows || IsRowLimitReached)
            {
                _currentRow = null;
                _isConsumed = true;
                ReportConnectionCompletion(reusable: true);
                return false;
            }

            QueryResult? current = CurrentBufferedResult;
            if (current is null || _rowIndex + 1 >= current.Rows.Count)
            {
                _isConsumed = true;
                ReportConnectionCompletion(reusable: true);
                return false;
            }

            _rowIndex++;
            _currentRow = current.Rows[_rowIndex];
            return true;
        }

        return ReadStreamingRow();
    }

    private bool ReadStreamingRow()
    {
        ClearCharacterReader();
        _currentRow = null;
        if (SuppressesRows || IsRowLimitReached)
        {
            return false;
        }

        if (_hasPrefetchedRow)
        {
            _currentRow = _prefetchedRow;
            _prefetchedRow = null;
            _hasPrefetchedRow = false;
            _rowIndex++;
            return true;
        }

        object?[]? row = FetchStreamingRow();
        if (row is null)
        {
            return false;
        }

        _rowIndex++;
        _currentRow = row;
        return true;
    }

    /// <inheritdoc />
    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        if (_isClosed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        if (_bufferedResults is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Read();
        }

        ClearCharacterReader();
        _currentRow = null;
        // Honor cancellation at entry like the buffered path. A cancelled streaming read leaves
        // the result set partially consumed, so the physical connection is mid-stream and must be
        // discarded rather than returned to the pool. (Mid-flight cancellation during a network
        // read is handled by the catch below.)
        if (cancellationToken.IsCancellationRequested)
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Rows past the behavior's limit are not fetched here; they stay on the wire and are
        // drained when the reader closes, keeping the connection at a clean packet boundary.
        if (SuppressesRows || IsRowLimitReached)
        {
            return false;
        }

        if (_hasPrefetchedRow)
        {
            _currentRow = _prefetchedRow;
            _prefetchedRow = null;
            _hasPrefetchedRow = false;
            _rowIndex++;
            return true;
        }

        if (_isConsumed || _rowReader is null)
        {
            return false;
        }

        _operationScope?.ResumeTimeout();
        try
        {
            object?[]? row = await _rowReader.ReadRowAsync(cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                _isConsumed = true;
                _currentRow = null;
                ReportConnectionCompletion(reusable: true);
                return false;
            }

            _rowIndex++;
            _currentRow = row;
            return true;
        }
        catch (Exception ex) when (_operationScope?.IsTimeout == true)
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw CreateRowTimeoutException(ex);
        }
        catch (Exception ex) when (_operationScope?.IsCanceledByCancelMethod == true)
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw new OperationCanceledException(
                "The DotRocks command was canceled.",
                ex,
                _operationScope.OperationToken
            );
        }
        catch (Exception ex) when (_operationScope?.IsCanceledByExternalToken == true)
        {
            // The ExecuteReaderAsync token remains active for the reader's lifetime. Its abort
            // closes the socket, so classify the resulting EOF/I/O failure as caller cancellation
            // even when this particular ReadAsync call was given a different token.
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw new OperationCanceledException(
                "The DotRocks command was canceled by the caller.",
                ex,
                _operationScope.ExternalToken
            );
        }
        catch (Exception ex) when (DotRocksPhysicalConnection.IsTransportFailure(ex))
        {
            // A socket that dies or a packet that is cut short mid-result must surface through
            // the public exception model, exactly as it does during command submission.
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw DotRocksPhysicalConnection.TranslateTransportFailure(
                ex,
                "I/O failed while reading the StarRocks result set.",
                _rowReader.ConnectionId
            );
        }
        catch (DotRocksException) when (_rowReader.IsConsumed)
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: true);
            throw;
        }
        catch
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw;
        }
        finally
        {
            _operationScope?.SuspendTimeout();
        }
    }

    private object?[]? FetchStreamingRow()
    {
        if (_isConsumed)
        {
            return null;
        }

        if (_rowReader is null)
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: true);
            return null;
        }

        _operationScope?.ResumeTimeout();
        try
        {
            object?[]? row = _rowReader.ReadRow();
            if (row is null)
            {
                _isConsumed = true;
                _currentRow = null;
                ReportConnectionCompletion(reusable: true);
                return null;
            }

            return row;
        }
        catch (Exception ex) when (_operationScope?.IsTimeout == true)
        {
            // The synchronous row read has no cancellation token; the timeout reaches it by
            // aborting the connection, which fails the in-flight socket read.
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw CreateRowTimeoutException(ex);
        }
        catch (Exception ex) when (_operationScope?.IsCanceledByCancelMethod == true)
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw new OperationCanceledException(
                "The DotRocks command was canceled.",
                ex,
                _operationScope.OperationToken
            );
        }
        catch (Exception ex) when (DotRocksPhysicalConnection.IsTransportFailure(ex))
        {
            // A socket that dies or a packet that is cut short mid-result must surface through
            // the public exception model, exactly as it does during command submission.
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw DotRocksPhysicalConnection.TranslateTransportFailure(
                ex,
                "I/O failed while reading the StarRocks result set.",
                _rowReader.ConnectionId
            );
        }
        catch (DotRocksException) when (_rowReader.IsConsumed)
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: true);
            throw;
        }
        catch
        {
            _isConsumed = true;
            ReportConnectionCompletion(reusable: false);
            throw;
        }
        finally
        {
            _operationScope?.SuspendTimeout();
        }
    }

    private static DotRocksException CreateRowTimeoutException(Exception innerException) =>
        new(
            "The DotRocks command timed out while reading the result set.",
            serverErrorCode: null,
            sqlState: null,
            isTransient: true,
            connectionId: null,
            innerException
        );

    /// <summary>
    /// Takes ownership of the executing command's cancellation scope so <c>CommandTimeout</c> and
    /// <c>Cancel()</c> keep applying while rows are read. Without this the scope would end when
    /// the reader is handed back, leaving row iteration unbounded: a server that stops sending
    /// mid-result would hang the reader forever.
    /// </summary>
    internal void AttachOperationScope(ActiveOperationScope scope)
    {
        _operationScope = scope;

        // The command's timeout bounded query submission. From here it bounds each row fetch
        // individually, so a legitimately long scan is not killed by one total budget while a
        // stalled fetch still fails.
        scope.SuspendTimeout();
        if (_connection is not null)
        {
            _operationAbortRegistration = scope.Token.Register(
                static state => ((DotRocksDataReader)state!).AbortRead(),
                this
            );
        }
    }

    private void AbortRead() => _connection?.CompleteActiveReader(this, reusable: false);

    private void ReleaseOperationScope()
    {
        // Unregister rather than Dispose: this can run inside the registration's own callback
        // (a timeout aborts the connection, which completes the reader), and Dispose would wait
        // for that callback to finish.
        _operationAbortRegistration.Unregister();
        _operationAbortRegistration = default;

        // The scope is disposed but deliberately not cleared: a timeout aborts the connection,
        // which completes the reader through this method *before* the interrupted fetch's catch
        // filters run. Those filters ask the scope whether the failure was a timeout or Cancel(),
        // so the reference must survive; a disposed scope still answers, and its arm/disarm calls
        // become no-ops.
        _operationScope?.Dispose();
    }

    private bool HasStreamingRows()
    {
        if (_rowReader is null || _isConsumed || SuppressesRows)
        {
            return false;
        }

        if (_currentRow is not null || _hasPrefetchedRow)
        {
            return true;
        }

        _prefetchedRow = FetchStreamingRow();
        _hasPrefetchedRow = _prefetchedRow is not null;
        return _hasPrefetchedRow;
    }

    /// <inheritdoc />
    public override IEnumerator GetEnumerator()
    {
        while (Read())
        {
            yield return this;
        }
    }

    IEnumerator<IDataRecord> IEnumerable<IDataRecord>.GetEnumerator()
    {
        while (Read())
        {
            yield return this;
        }
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (_isClosed)
        {
            return;
        }

        // Standard ADO.NET behavior: closing a reader whose streaming result set is not fully
        // consumed drains the remaining rows so the connection stays at a clean packet boundary
        // and remains open and usable. Only a drain failure (I/O or protocol fault) retires the
        // connection.
        bool reusable = true;
        if (HasPendingResult)
        {
            reusable = TryDrainStreamingRows();
        }

        CompleteClose(reusable)?.Close();
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (!_isClosed)
        {
            bool reusable = true;
            if (HasPendingResult)
            {
                reusable = await TryDrainStreamingRowsAsync().ConfigureAwait(false);
            }

            DotRocksConnection? connectionToClose = CompleteClose(reusable);
            if (connectionToClose is not null)
            {
                await connectionToClose.CloseAsync().ConfigureAwait(false);
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private bool TryDrainStreamingRows()
    {
        if (_rowReader is null || _rowReader.IsConsumed)
        {
            return true;
        }

        _operationScope?.ResumeTimeout();
        try
        {
            if (_rowReader.TryDrainBufferedPacket())
            {
                return true;
            }

            // Draining is a courtesy. Bound the entire drain to one second even when the command
            // has no timeout; the existing command budget may expire sooner.
            using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using CancellationTokenRegistration abort = drainTimeout.Token.UnsafeRegister(
                static state => ((DotRocksDataReader)state!).AbortRead(),
                this
            );
            _rowReader.Drain();
            return true;
        }
        catch (UnsupportedProtocolException)
        {
            // A further result remains on the wire, so this is not a clean packet boundary.
            return false;
        }
        catch (DotRocksException)
        {
            // An ERR packet terminates the result set at a clean packet boundary; the caller
            // abandoned the remaining rows, so the deferred server error is dropped and the
            // connection stays usable.
            return true;
        }
        catch (Exception ex)
            when (ex
                    is MalformedPacketException
                        or IOException
                        or ObjectDisposedException
                        or OperationCanceledException
            )
        {
            // The wire state is undefined; the connection must be retired, not reused.
            return false;
        }
        finally
        {
            _operationScope?.SuspendTimeout();
        }
    }

    private async ValueTask<bool> TryDrainStreamingRowsAsync()
    {
        if (_rowReader is null || _rowReader.IsConsumed)
        {
            return true;
        }

        _operationScope?.ResumeTimeout();
        try
        {
            _operationScope?.Token.ThrowIfCancellationRequested();
            if (_rowReader.TryDrainBufferedPacket())
            {
                return true;
            }

            // See TryDrainStreamingRows: one second bounds disposal even with an infinite command
            // timeout. An earlier command deadline or cancellation still interrupts the drain.
            using var drain = _operationScope is { } scope
                ? CancellationTokenSource.CreateLinkedTokenSource(scope.Token)
                : new CancellationTokenSource();
            drain.CancelAfter(TimeSpan.FromSeconds(1));
            await _rowReader.DrainAsync(drain.Token).ConfigureAwait(false);
            return true;
        }
        catch (UnsupportedProtocolException)
        {
            return false;
        }
        catch (DotRocksException)
        {
            return true;
        }
        catch (Exception ex)
            when (ex
                    is MalformedPacketException
                        or IOException
                        or ObjectDisposedException
                        or OperationCanceledException
            )
        {
            return false;
        }
        finally
        {
            _operationScope?.SuspendTimeout();
        }
    }

    private DotRocksConnection? CompleteClose(bool reusable)
    {
        ClearCharacterReader();
        _isClosed = true;
        _isConsumed = true;
        _currentRow = null;
        ReportConnectionCompletion(reusable);
        ReleaseOperationScope();
        return (_behavior & CommandBehavior.CloseConnection) != 0 ? _connection : null;
    }

    internal void MarkCompletedBecauseConnectionClosed()
    {
        _connectionCompletionReported = true;
        _isClosed = true;
        _isConsumed = true;

        // The connection went away underneath the reader (an abort, or the caller closing it).
        // Release the scope here too: Close/DisposeAsync short-circuit once _isClosed is set, so
        // otherwise the command's single-active-operation gate would stay held forever.
        ReleaseOperationScope();
    }

    private ReadOnlyCollection<DbColumn> BuildColumnSchema()
    {
        var columns = new DbColumn[_columns.Count];
        for (int i = 0; i < _columns.Count; i++)
        {
            ColumnDefinition definition = _columns[i];
            columns[i] = new DotRocksDbColumn(
                definition.Name,
                i,
                ColumnTypeMapper.GetFieldType(definition),
                ColumnTypeMapper.GetDataTypeName(definition.ColumnType),
                (definition.Flags & NotNullColumnFlag) == 0,
                definition.Catalog.Length == 0 ? null : definition.Catalog,
                definition.Schema.Length == 0 ? null : definition.Schema,
                definition.Table.Length == 0 ? null : definition.Table,
                definition.OriginalName.Length == 0 ? null : definition.OriginalName,
                definition.ColumnLength > int.MaxValue ? int.MaxValue : (int)definition.ColumnLength
            );
        }

        return Array.AsReadOnly(columns);
    }

    private object? GetTypedFieldValue(int ordinal, Type requestedType, object value)
    {
        ArgumentNullException.ThrowIfNull(requestedType);
        if (value == DBNull.Value)
        {
            return GetDbNullFieldValue(requestedType);
        }

        Type targetType = Nullable.GetUnderlyingType(requestedType) ?? requestedType;
        try
        {
            object converted = GetNonNullTypedFieldValue(ordinal, targetType, value);
            return converted;
        }
        catch (Exception ex)
            when (ex is FormatException or InvalidCastException or OverflowException)
        {
            throw new InvalidCastException(
                $"Column value cannot be converted to {requestedType.Name}.",
                ex
            );
        }
    }

    private static DBNull? GetDbNullFieldValue(Type requestedType)
    {
        if (requestedType == typeof(DBNull) || requestedType == typeof(object))
        {
            return DBNull.Value;
        }

        if (Nullable.GetUnderlyingType(requestedType) is not null)
        {
            return null;
        }

        throw new InvalidCastException("Column value is NULL.");
    }

    private object GetNonNullTypedFieldValue(int ordinal, Type targetType, object value)
    {
        if (targetType == typeof(object))
        {
            return value;
        }

        if (targetType.IsInstanceOfType(value))
        {
            return value;
        }

        if (targetType == typeof(sbyte))
        {
            return Convert.ToSByte(value, CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(short))
        {
            return GetInt16(ordinal);
        }

        if (targetType == typeof(int))
        {
            return GetInt32(ordinal);
        }

        if (targetType == typeof(long))
        {
            return GetInt64(ordinal);
        }

        if (targetType == typeof(Int128))
        {
            return value switch
            {
                Int128 int128 => int128,
                string text => Int128.Parse(
                    text,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture
                ),
                _ => (Int128)Convert.ToInt64(value, CultureInfo.InvariantCulture),
            };
        }

        if (targetType == typeof(decimal))
        {
            return GetDecimal(ordinal);
        }

        if (targetType == typeof(DotRocksDecimal) && value is decimal decimalValue)
        {
            return DotRocksDecimal.FromDecimal(decimalValue);
        }

        if (targetType == typeof(double))
        {
            return GetDouble(ordinal);
        }

        if (targetType == typeof(float))
        {
            return GetFloat(ordinal);
        }

        if (targetType == typeof(string))
        {
            return GetString(ordinal);
        }

        if (targetType == typeof(DotRocksJson))
        {
            // JSON arrives over the text protocol as a string; preserve the exact bytes losslessly.
            return value as DotRocksJson ?? new DotRocksJson(GetString(ordinal));
        }

        if (targetType == typeof(DateOnly))
        {
            return value switch
            {
                DateTime dateTime => DateOnly.FromDateTime(dateTime),
                string text => DateOnly.Parse(text, CultureInfo.InvariantCulture),
                _ => throw new InvalidCastException(
                    "Column value cannot be converted to DateOnly."
                ),
            };
        }

        if (targetType == typeof(TimeOnly))
        {
            return value switch
            {
                TimeSpan timeSpan => TimeOnly.FromTimeSpan(timeSpan),
                string text => TimeOnly.Parse(text, CultureInfo.InvariantCulture),
                _ => throw new InvalidCastException(
                    "Column value cannot be converted to TimeOnly."
                ),
            };
        }

        if (targetType == typeof(DateTime))
        {
            return GetDateTime(ordinal);
        }

        if (targetType == typeof(Guid))
        {
            return GetGuid(ordinal);
        }

        if (targetType == typeof(bool))
        {
            return GetBoolean(ordinal);
        }

        if (targetType == typeof(byte[]) && value is byte[] bytes)
        {
            return bytes;
        }

        throw new InvalidCastException($"Column value cannot be converted to {targetType.Name}.");
    }

    private object GetNonNullValue(int ordinal) => RequireNonNull(GetValue(ordinal));

    private static object RequireNonNull(object value)
    {
        if (value == DBNull.Value)
        {
            throw new InvalidCastException("Column value is NULL.");
        }

        return value;
    }

    private long RecordsAffectedCore =>
        _bufferedResults is null
            ? _streamingRecordsAffected
            : QueryResult.SumRecordsAffected(_bufferedResults);

    private void ReportConnectionCompletion(bool reusable)
    {
        if (_connectionCompletionReported)
        {
            return;
        }

        _connectionCompletionReported = true;
        _connection?.CompleteActiveReader(this, reusable);

        // The result set is done with the connection, so the caller's token must no longer be
        // able to abort it: a cancellation that lands between the last row and disposal would
        // otherwise discard a healthy pooled socket and close the logical connection.
        _operationAbortRegistration.Unregister();
        _operationAbortRegistration = default;
    }

    private void ValidateReadableRow()
    {
        if (_isClosed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        if (_currentRow is null)
        {
            throw new InvalidOperationException("The reader is not positioned on a row.");
        }
    }

    [SuppressMessage(
        "Usage",
        "CA2201:Do not raise reserved exception types",
        Justification = "DbDataReader ordinal access conventionally reports out-of-range ordinals with IndexOutOfRangeException."
    )]
    private void ValidateOrdinal(int ordinal)
    {
        if (ordinal < 0 || ordinal >= FieldCount)
        {
            throw new IndexOutOfRangeException($"Column ordinal {ordinal} is out of range.");
        }
    }
}
