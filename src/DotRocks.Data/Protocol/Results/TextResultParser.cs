using System.Text;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Data.Protocol.Results;

/// <summary>
/// Parses result sets from the wire. The text and binary protocols share the same response shape
/// (first payload, column definitions, terminator, row packets) and differ only in how a row
/// payload is decoded, so the shared preamble and row loop live here and the row encoding is
/// selected via <see cref="ResultRowReader"/>.
/// </summary>
internal static class TextResultParser
{
    // Upper bound on the column count accepted from the server before any column packet is read.
    // The count is a length-encoded integer that drives an array allocation, so an unbounded
    // value would let a hostile or corrupt server force a multi-gigabyte allocation (OOM) up front.
    // 65535 is far above any realistic result-set width while keeping the pre-allocation small.
    private const int MaxColumnCount = 65535;

    public static async ValueTask<QueryResult> ReadAsync(
        byte[] firstPayload,
        PacketReader reader,
        uint? connectionId,
        CancellationToken cancellationToken
    )
    {
        (OkResult? ok, ColumnDefinition[]? columns) = await ReadResultSetHeaderAsync(
                firstPayload,
                reader,
                connectionId,
                okTerminatesColumns: true,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (ok is { } okResult)
        {
            return QueryResult.FromOk(okResult);
        }

        List<object?[]> rows = await ReadAllRowsAsync(
                ResultRowReader.ForText(reader, columns!, connectionId),
                cancellationToken
            )
            .ConfigureAwait(false);
        return QueryResult.FromRows(columns!, rows);
    }

    public static async ValueTask<StreamingQueryResult> ReadStreamingAsync(
        byte[] firstPayload,
        PacketReader reader,
        uint? connectionId,
        CancellationToken cancellationToken,
        bool includeColumnNames = true
    )
    {
        (OkResult? ok, ColumnDefinition[]? columns) = await ReadResultSetHeaderAsync(
                firstPayload,
                reader,
                connectionId,
                okTerminatesColumns: true,
                cancellationToken,
                includeColumnNames
            )
            .ConfigureAwait(false);
        return ok is { } okResult
            ? StreamingQueryResult.FromOk(okResult)
            : StreamingQueryResult.FromRows(
                columns!,
                ResultRowReader.ForText(reader, columns!, connectionId)
            );
    }

    public static StreamingQueryResult ReadStreaming(
        byte[] firstPayload,
        PacketReader reader,
        uint? connectionId,
        bool includeColumnNames = true
    )
    {
        (OkResult? ok, ColumnDefinition[]? columns) = ReadResultSetHeader(
            firstPayload,
            reader,
            connectionId,
            okTerminatesColumns: true,
            includeColumnNames
        );
        return ok is { } okResult
            ? StreamingQueryResult.FromOk(okResult)
            : StreamingQueryResult.FromRows(
                columns!,
                ResultRowReader.ForText(reader, columns!, connectionId)
            );
    }

    public static async ValueTask<StreamingQueryResult> ReadBinaryStreamingAsync(
        byte[] firstPayload,
        PacketReader reader,
        uint? connectionId,
        CancellationToken cancellationToken,
        bool includeColumnNames = true
    )
    {
        (OkResult? ok, ColumnDefinition[]? columns) = await ReadResultSetHeaderAsync(
                firstPayload,
                reader,
                connectionId,
                okTerminatesColumns: false,
                cancellationToken,
                includeColumnNames
            )
            .ConfigureAwait(false);
        return ok is { } okResult
            ? StreamingQueryResult.FromOk(okResult)
            : StreamingQueryResult.FromRows(
                columns!,
                ResultRowReader.ForBinary(reader, columns!, connectionId)
            );
    }

    public static StreamingQueryResult ReadBinaryStreaming(
        byte[] firstPayload,
        PacketReader reader,
        uint? connectionId,
        bool includeColumnNames = true
    )
    {
        (OkResult? ok, ColumnDefinition[]? columns) = ReadResultSetHeader(
            firstPayload,
            reader,
            connectionId,
            okTerminatesColumns: false,
            includeColumnNames
        );
        return ok is { } okResult
            ? StreamingQueryResult.FromOk(okResult)
            : StreamingQueryResult.FromRows(
                columns!,
                ResultRowReader.ForBinary(reader, columns!, connectionId)
            );
    }

    public static QueryResult Read(byte[] firstPayload, PacketReader reader, uint? connectionId)
    {
        (OkResult? ok, ColumnDefinition[]? columns) = ReadResultSetHeader(
            firstPayload,
            reader,
            connectionId,
            okTerminatesColumns: true
        );
        if (ok is { } okResult)
        {
            return QueryResult.FromOk(okResult);
        }

        var rowReader = ResultRowReader.ForText(reader, columns!, connectionId);
        var rows = new List<object?[]>();
        while (rowReader.ReadRow() is { } row)
        {
            rows.Add(row);
        }

        return QueryResult.FromRows(columns!, rows);
    }

    /// <summary>
    /// Reads the result-set preamble shared by the text and binary protocols: classifies the first
    /// response payload (ERR, OK, LOCAL INFILE, or a column count), then consumes the
    /// column-definition packets and their terminator. Returns the OK result when the response
    /// carries no result set; otherwise returns the column list (exactly one of the two is set).
    /// </summary>
    private static async ValueTask<(
        OkResult? Ok,
        ColumnDefinition[]? Columns
    )> ReadResultSetHeaderAsync(
        byte[] firstPayload,
        PacketReader reader,
        uint? connectionId,
        bool okTerminatesColumns,
        CancellationToken cancellationToken,
        bool includeColumnNames = true
    )
    {
        ArgumentNullException.ThrowIfNull(firstPayload);
        ArgumentNullException.ThrowIfNull(reader);

        if (firstPayload.Length == 0)
        {
            throw new MalformedPacketException("Empty query response packet.");
        }

        if (ResultPacket.IsError(firstPayload))
        {
            reader.EnsureNoBufferedBytes();
            throw ResultPacket.ReadError(firstPayload, connectionId);
        }

        if (ResultPacket.IsOk(firstPayload))
        {
            reader.EnsureNoBufferedBytes();
            return (ResultPacket.ReadOk(firstPayload), null);
        }

        if (firstPayload[0] == ResultPacket.LocalInFileHeader)
        {
            throw new UnsupportedProtocolException(
                "StarRocks requested LOCAL INFILE, which DotRocks does not support."
            );
        }

        int columnCount = ReadColumnCount(firstPayload);
        var columns = new ColumnDefinition[columnCount];
        int remainingMetadata = PacketReader.MaxMetadataBlockLength;
        for (int i = 0; i < columnCount; i++)
        {
            using var columnPayload = await reader
                .ReadMetadataAsync(remainingMetadata, cancellationToken)
                .ConfigureAwait(false);
            if (ResultPacket.IsError(columnPayload.Span))
            {
                reader.EnsureNoBufferedBytes();
                throw ResultPacket.ReadError(columnPayload.Span, connectionId);
            }

            remainingMetadata -= columnPayload.Length;
            columns[i] = ReadColumnDefinition(columnPayload.Span, includeColumnNames);
        }

        using var columnsTerminator = await reader
            .ReadMetadataAsync(PacketReader.MaxMetadataPayloadLength, cancellationToken)
            .ConfigureAwait(false);
        bool terminated =
            ResultPacket.IsEndOfResultSet(columnsTerminator.Span)
            || (okTerminatesColumns && ResultPacket.IsOk(columnsTerminator.Span));
        if (!terminated)
        {
            throw new MalformedPacketException(
                okTerminatesColumns
                    ? "Expected an EOF or OK packet after column definitions."
                    : "Expected an EOF packet after the prepared-statement column definitions."
            );
        }

        return (null, columns);
    }

    private static (OkResult? Ok, ColumnDefinition[]? Columns) ReadResultSetHeader(
        byte[] firstPayload,
        PacketReader reader,
        uint? connectionId,
        bool okTerminatesColumns,
        bool includeColumnNames = true
    )
    {
        ArgumentNullException.ThrowIfNull(firstPayload);
        ArgumentNullException.ThrowIfNull(reader);

        if (firstPayload.Length == 0)
        {
            throw new MalformedPacketException("Empty query response packet.");
        }

        if (ResultPacket.IsError(firstPayload))
        {
            reader.EnsureNoBufferedBytes();
            throw ResultPacket.ReadError(firstPayload, connectionId);
        }

        if (ResultPacket.IsOk(firstPayload))
        {
            reader.EnsureNoBufferedBytes();
            return (ResultPacket.ReadOk(firstPayload), null);
        }

        if (firstPayload[0] == ResultPacket.LocalInFileHeader)
        {
            throw new UnsupportedProtocolException(
                "StarRocks requested LOCAL INFILE, which DotRocks does not support."
            );
        }

        int columnCount = ReadColumnCount(firstPayload);
        var columns = new ColumnDefinition[columnCount];
        int remainingMetadata = PacketReader.MaxMetadataBlockLength;
        for (int i = 0; i < columnCount; i++)
        {
            using var columnPayload = reader.ReadMetadata(remainingMetadata);
            if (ResultPacket.IsError(columnPayload.Span))
            {
                reader.EnsureNoBufferedBytes();
                throw ResultPacket.ReadError(columnPayload.Span, connectionId);
            }

            remainingMetadata -= columnPayload.Length;
            columns[i] = ReadColumnDefinition(columnPayload.Span, includeColumnNames);
        }

        using var columnsTerminator = reader.ReadMetadata(PacketReader.MaxMetadataPayloadLength);
        bool terminated =
            ResultPacket.IsEndOfResultSet(columnsTerminator.Span)
            || (okTerminatesColumns && ResultPacket.IsOk(columnsTerminator.Span));
        if (!terminated)
        {
            throw new MalformedPacketException(
                okTerminatesColumns
                    ? "Expected an EOF or OK packet after column definitions."
                    : "Expected an EOF packet after the prepared-statement column definitions."
            );
        }

        return (null, columns);
    }

    private static async ValueTask<List<object?[]>> ReadAllRowsAsync(
        ResultRowReader rowReader,
        CancellationToken cancellationToken
    )
    {
        var rows = new List<object?[]>();
        while (await rowReader.ReadRowAsync(cancellationToken).ConfigureAwait(false) is { } row)
        {
            rows.Add(row);
        }

        return rows;
    }

    internal static int ReadColumnCount(ReadOnlySpan<byte> payload)
    {
        var reader = new ProtocolReader(payload);
        ulong value = reader.ReadLengthEncodedInteger();
        if (value > MaxColumnCount)
        {
            throw new MalformedPacketException(
                $"Result-set column count {value} exceeds the supported maximum of {MaxColumnCount}."
            );
        }

        return (int)value;
    }

    internal static ColumnDefinition ReadColumnDefinition(
        ReadOnlySpan<byte> payload,
        bool includeColumnNames = true
    )
    {
        var reader = new ProtocolReader(payload);
        string catalog = ReadColumnString(ref reader, includeColumnNames);
        string schema = ReadColumnString(ref reader, includeColumnNames);
        string table = ReadColumnString(ref reader, includeColumnNames);
        string originalTable = ReadColumnString(ref reader, includeColumnNames);
        string name = ReadColumnString(ref reader, includeColumnNames);
        string originalName = ReadColumnString(ref reader, includeColumnNames);
        ulong fixedLength = reader.ReadLengthEncodedInteger();
        if (fixedLength != 0x0C)
        {
            throw new MalformedPacketException(
                $"Unsupported column-definition fixed field length {fixedLength}."
            );
        }

        ushort characterSet = (ushort)reader.ReadFixedInteger(2);
        uint columnLength = (uint)reader.ReadFixedInteger(4);
        byte columnType = reader.ReadByte();
        ushort flags = (ushort)reader.ReadFixedInteger(2);
        byte decimals = reader.ReadByte();
        _ = reader.ReadFixedInteger(2);
        if (!reader.IsAtEnd)
        {
            throw new MalformedPacketException("Column definition contains trailing bytes.");
        }

        return new ColumnDefinition(
            catalog,
            schema,
            table,
            originalTable,
            name,
            originalName,
            characterSet,
            columnLength,
            columnType,
            flags,
            decimals
        );
    }

    internal static object?[] ReadTextRow(
        ReadOnlySpan<byte> payload,
        IReadOnlyList<ColumnDefinition> columns,
        object?[]? destination = null
    )
    {
        ArgumentNullException.ThrowIfNull(columns);

        var reader = new ProtocolReader(payload);
        var values = destination ?? new object?[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            ReadOnlySpan<byte> bytes = reader.ReadLengthEncodedBytes(out bool isNull);
            values[i] = isNull
                ? null
                : ColumnTypeMapper.ParseTextValue(columns[i], bytes, values[i]);
        }

        if (!reader.IsAtEnd)
        {
            throw new MalformedPacketException("Text row contains trailing bytes.");
        }

        return values;
    }

    private static string ReadColumnString(ref ProtocolReader reader, bool includeColumnNames)
    {
        // Scalar commands still validate every field and consume the full metadata block.
        var bytes = reader.ReadLengthEncodedBytes(out bool isNull);
        if (isNull)
        {
            throw new MalformedPacketException(
                "Column definition contained NULL where a string was required."
            );
        }

        return includeColumnNames ? Encoding.UTF8.GetString(bytes) : string.Empty;
    }
}
