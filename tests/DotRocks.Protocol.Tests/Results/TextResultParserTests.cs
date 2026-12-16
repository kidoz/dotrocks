using DotRocks.Data;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.Results;

public sealed class TextResultParserTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ScalarMetadata_ValidatesTypesWithoutReadingAhead(
        bool binary,
        bool asynchronous
    )
    {
        var token = TestContext.Current.CancellationToken;
        byte[] row = binary ? [0, 0, 42, 0, 0, 0] : StarRocksPacketFactory.TextRow("42");
        using var stream = StarRocksPacketFactory.PayloadStream(
            0,
            StarRocksPacketFactory.ColumnDefinition("answer", (byte)ColumnType.Long),
            StarRocksPacketFactory.Eof(),
            row,
            StarRocksPacketFactory.Eof()
        );
        // A previous query on this physical connection already allocated its row window.
        var reader = new PacketReader(stream) { RowBuffer = new Lazy<byte[]>(new byte[4096]) };
        var result = (binary, asynchronous) switch
        {
            (true, true) => await TextResultParser
                .ReadBinaryStreamingAsync([1], reader, null, token, includeColumnNames: false)
                .ConfigureAwait(true),
            (true, false) => TextResultParser.ReadBinaryStreaming(
                [1],
                reader,
                null,
                includeColumnNames: false
            ),
            (false, true) => await TextResultParser
                .ReadStreamingAsync([1], reader, null, token, includeColumnNames: false)
                .ConfigureAwait(true),
            (false, false) => TextResultParser.ReadStreaming(
                [1],
                reader,
                null,
                includeColumnNames: false
            ),
        };
        Assert.False(reader.HasBufferedBytes);
        Assert.Equal(2, reader.SequenceId);
        var column = Assert.Single(result.Columns);
        Assert.Empty(column.Catalog);
        Assert.Empty(column.Name);
        Assert.Empty(column.OriginalName);
        Assert.Equal(typeof(int), ColumnTypeMapper.GetFieldType(column));
        Assert.NotNull(result.RowReader);
        var values = await result.RowReader.ReadRowAsync(token).ConfigureAwait(true);
        Assert.NotNull(values);
        Assert.Equal(42, Assert.Single(values));
        Assert.Null(await result.RowReader.ReadRowAsync(token).ConfigureAwait(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataBlock_RejectsExcessiveAggregateBeforeRows(bool asynchronous)
    {
        byte[] column = StarRocksPacketFactory.ColumnDefinition(new string('x', 30000));
        byte[][] definitions = Enumerable.Repeat(column, 70).ToArray();
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(0, definitions);
        var reader = new PacketReader(stream);
        if (asynchronous)
        {
            await Assert
                .ThrowsAsync<MalformedPacketException>(async () =>
                    await TextResultParser
                        .ReadAsync([70], reader, null, TestContext.Current.CancellationToken)
                        .ConfigureAwait(true)
                )
                .ConfigureAwait(true);
        }
        else
        {
            Assert.Throws<MalformedPacketException>(() =>
                TextResultParser.ReadStreaming([70], reader, null)
            );
        }
        Assert.True(stream.Position < stream.Length);
    }

    [Fact]
    public async Task ReadAsync_ParsesSingleColumnTextResult()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.ColumnDefinition("answer"),
            StarRocksPacketFactory.Eof(),
            StarRocksPacketFactory.TextRow("42"),
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        QueryResult result = await TextResultParser.ReadAsync([0x01], packetReader, null, ct);

        Assert.True(result.HasResultSet);
        Assert.Equal(-1, result.RecordsAffected);
        Assert.Single(result.Columns);
        Assert.Equal("answer", result.Columns[0].Name);
        Assert.Single(result.Rows);
        Assert.Equal("42", result.Rows[0][0]);
    }

    [Fact]
    public async Task ReadAsync_ParsesNullTextValue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.ColumnDefinition("value"),
            StarRocksPacketFactory.Eof(),
            [ProtocolConstants.NullValueMarker],
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        QueryResult result = await TextResultParser.ReadAsync([0x01], packetReader, null, ct);

        Assert.Null(result.Rows[0][0]);
    }

    [Fact]
    public async Task ReadAsync_EmptyLeadingColumnValue_DoesNotTruncateResult()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.ColumnDefinition("value"),
            StarRocksPacketFactory.Eof(),
            StarRocksPacketFactory.TextRow(""),
            StarRocksPacketFactory.TextRow("second"),
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        QueryResult result = await TextResultParser.ReadAsync([0x01], packetReader, null, ct);

        // A row whose first column is the empty string (0x00) must not be mistaken for an
        // OK terminator and silently drop this and every following row.
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal("", result.Rows[0][0]);
        Assert.Equal("second", result.Rows[1][0]);
    }

    [Fact]
    public async Task ResultRowReader_EmptyLeadingColumnValue_DoesNotTerminateEarly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.TextRow(""),
            StarRocksPacketFactory.TextRow("second"),
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);
        ColumnDefinition[] columns = [Column("value")];
        var rowReader = ResultRowReader.ForText(packetReader, columns, connectionId: null);

        var rows = new List<object?[]>();
        object?[]? row;
        while ((row = await rowReader.ReadRowAsync(ct)) is not null)
        {
            rows.Add(row);
        }

        Assert.Equal(2, rows.Count);
        Assert.Equal("", rows[0][0]);
        Assert.Equal("second", rows[1][0]);
    }

    [Fact]
    public async Task ReadAsync_ParsesTypedTextValues()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.ColumnDefinition("i32", (byte)ColumnType.Long),
            StarRocksPacketFactory.ColumnDefinition("i64", (byte)ColumnType.LongLong),
            StarRocksPacketFactory.ColumnDefinition("amount", (byte)ColumnType.NewDecimal),
            StarRocksPacketFactory.ColumnDefinition("ratio", (byte)ColumnType.Double),
            StarRocksPacketFactory.ColumnDefinition("created_on", (byte)ColumnType.Date),
            StarRocksPacketFactory.ColumnDefinition("created_at", (byte)ColumnType.DateTime),
            StarRocksPacketFactory.Eof(),
            StarRocksPacketFactory.TextRow(
                "42",
                "9007199254740991",
                "12.34",
                "1.5",
                "2026-06-19",
                "2026-06-19 13:14:15"
            ),
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        QueryResult result = await TextResultParser.ReadAsync([0x06], packetReader, null, ct);

        object?[] row = result.Rows[0];
        Assert.Equal(42, row[0]);
        Assert.Equal(9007199254740991L, row[1]);
        Assert.Equal(DotRocksDecimal.Parse("12.34"), row[2]);
        Assert.Equal(1.5d, row[3]);
        Assert.Equal(new DateTime(2026, 6, 19), row[4]);
        Assert.Equal(new DateTime(2026, 6, 19, 13, 14, 15), row[5]);
    }

    [Fact]
    public async Task ReadAsync_DecimalPrecisionSelectsMaterializedType()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // StarRocks reports a DECIMAL's wire column length as precision + 3, plus one more when
        // the scale is non-zero. decimal(28,12) → 32 fits System.Decimal exactly;
        // decimal(38,4) → 42 does not.
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.ColumnDefinition(
                "narrow",
                (byte)ColumnType.NewDecimal,
                columnLength: 32,
                decimals: 12
            ),
            StarRocksPacketFactory.ColumnDefinition(
                "wide",
                (byte)ColumnType.NewDecimal,
                columnLength: 42,
                decimals: 4
            ),
            StarRocksPacketFactory.Eof(),
            StarRocksPacketFactory.TextRow(
                "-12.340000000000",
                "1234567890123456789012345678901234.5678"
            ),
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        QueryResult result = await TextResultParser.ReadAsync([0x02], packetReader, null, ct);

        object?[] row = result.Rows[0];
        Assert.Equal(-12.340000000000m, Assert.IsType<decimal>(row[0]));
        Assert.Equal(
            DotRocksDecimal.Parse("1234567890123456789012345678901234.5678"),
            Assert.IsType<DotRocksDecimal>(row[1])
        );
    }

    [Fact]
    public async Task ReadAsync_PreservesBlobValuesAsBytes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.ColumnDefinition("bytes", (byte)ColumnType.Blob),
            StarRocksPacketFactory.Eof(),
            StarRocksPacketFactory.BinaryRow([0x00, 0xFF, 0x10]),
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        QueryResult result = await TextResultParser.ReadAsync([0x01], packetReader, null, ct);

        byte[] bytes = Assert.IsType<byte[]>(result.Rows[0][0]);
        Assert.Equal([0x00, 0xFF, 0x10], bytes);
    }

    [Fact]
    public async Task ReadAsync_ParsesOkResult()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream();
        var packetReader = new PacketReader(stream);

        QueryResult result = await TextResultParser.ReadAsync(
            StarRocksPacketFactory.Ok(3),
            packetReader,
            null,
            ct
        );

        Assert.False(result.HasResultSet);
        Assert.Equal(3, result.RecordsAffected);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public async Task ReadBinaryStreamingAsync_ReturnsMetadataBeforeReadingRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] binaryRow = [0x00, 0x00, 0x02, (byte)'h', (byte)'i'];
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            StarRocksPacketFactory.ColumnDefinition("value"),
            StarRocksPacketFactory.Eof(),
            binaryRow,
            StarRocksPacketFactory.Eof()
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        StreamingQueryResult result = await TextResultParser.ReadBinaryStreamingAsync(
            [0x01],
            packetReader,
            null,
            ct
        );

        Assert.True(result.HasResultSet);
        Assert.NotNull(result.RowReader);
        Assert.True(stream.Position < stream.Length);

        object?[]? row = await result.RowReader.ReadRowAsync(ct);
        Assert.NotNull(row);
        Assert.Equal("hi", row[0]);
        Assert.Null(await result.RowReader.ReadRowAsync(ct));
    }

    [Fact]
    public async Task ReadAsync_ErrorPacket_ThrowsDotRocksException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream();
        var packetReader = new PacketReader(stream);

        DotRocksException exception = await Assert
            .ThrowsAsync<DotRocksException>(async () =>
                await TextResultParser
                    .ReadAsync(StarRocksPacketFactory.Error(), packetReader, 42, ct)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);

        Assert.Equal(1064, exception.ServerErrorCode);
        Assert.Equal("42000", exception.SqlState);
        Assert.Equal(42u, exception.ConnectionId);
        Assert.Contains("syntax error", exception.ServerMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("syntax error", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadColumnCount_WhenCountExceedsInt32_ThrowsMalformedPacketException()
    {
        using var writer = new ProtocolWriter();
        writer.WriteLengthEncodedInteger((ulong)int.MaxValue + 1UL);

        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            TextResultParser.ReadColumnCount(writer.WrittenSpan)
        );

        Assert.Contains("column count", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadColumnCount_WhenCountExceedsSupportedMaximum_ThrowsMalformedPacketException()
    {
        using var writer = new ProtocolWriter();
        writer.WriteLengthEncodedInteger(65_536);

        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            TextResultParser.ReadColumnCount(writer.WrittenSpan)
        );

        // A hostile column count must be rejected before the parser pre-allocates a per-column list.
        Assert.Contains("maximum", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadError_StripsControlCharactersFromServerMessage()
    {
        DotRocksException exception = ResultPacket.ReadError(
            StarRocksPacketFactory.Error("line1\r\nFAKE LOG ENTRY\tcol"),
            connectionId: null
        );

        // Untrusted server text must not be able to forge log lines via embedded CR/LF.
        Assert.DoesNotContain('\r', exception.Message);
        Assert.DoesNotContain('\n', exception.Message);
        Assert.DoesNotContain('\t', exception.Message);
        Assert.DoesNotContain('\r', exception.ServerMessage!);
        Assert.DoesNotContain('\n', exception.ServerMessage!);
        Assert.DoesNotContain('\t', exception.ServerMessage!);
        Assert.Contains("line1", exception.ServerMessage, StringComparison.Ordinal);
        Assert.Contains("FAKE LOG ENTRY", exception.ServerMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData('\u2028')] // line separator
    [InlineData('\u2029')] // paragraph separator
    [InlineData('\u202A')] // left-to-right embedding
    [InlineData('\u202B')] // right-to-left embedding
    [InlineData('\u202C')] // pop directional formatting
    [InlineData('\u202D')] // left-to-right override
    [InlineData('\u202E')] // right-to-left override
    [InlineData('\u2066')] // left-to-right isolate
    [InlineData('\u2069')] // pop directional isolate
    [InlineData('\u200B')] // zero-width space
    [InlineData('\u200D')] // zero-width joiner
    [InlineData('\uFEFF')] // zero-width no-break space
    [InlineData('\u00AD')] // soft hyphen
    public void ReadError_StripsUnicodeFormatCharactersFromServerMessage(char character)
    {
        DotRocksException exception = ResultPacket.ReadError(
            StarRocksPacketFactory.Error("before" + character + "after"),
            connectionId: null
        );

        // Line separators start a new line in many viewers; bidi controls and zero-width
        // characters can hide or reorder what a reader believes the text says.
        Assert.Equal("before after", exception.ServerMessage);
    }

    [Fact]
    public void ReadError_KeepsOrdinaryNonAsciiTextInServerMessage()
    {
        const string serverText = "Ошибка: 表 '用户' 😀 café";

        DotRocksException exception = ResultPacket.ReadError(
            StarRocksPacketFactory.Error(serverText),
            connectionId: null
        );

        Assert.Equal(serverText, exception.ServerMessage);
    }

    [Fact]
    public void ReadError_ServerEchoesSqlAndParameterValues_OrdinaryExceptionIsRedacted()
    {
        const string serverText = "SELECT * FROM users WHERE token = 'super-secret-token'";
        DotRocksException exception = ResultPacket.ReadError(
            StarRocksPacketFactory.Error(serverText),
            connectionId: 42
        );

        Assert.Equal(serverText, exception.ServerMessage);
        Assert.DoesNotContain("super-secret-token", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT", exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-token", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadTextRow_WhenValueLengthClaimExceedsPayload_ThrowsMalformedPacketException()
    {
        ColumnDefinition[] columns = [Column("value")];
        byte[] payload = [0x05, 0x01, 0x02];

        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            TextResultParser.ReadTextRow(payload, columns)
        );

        Assert.Contains("claims", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadTextRow_WithTrailingBytes_ThrowsMalformedPacketException()
    {
        ColumnDefinition[] columns = [Column("value")];
        byte[] payload = StarRocksPacketFactory.TextRow("ok");
        byte[] withTrailing = [.. payload, 0xAA];

        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            TextResultParser.ReadTextRow(withTrailing, columns)
        );

        Assert.Contains("trailing", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadOk_WithInvalidHeader_ThrowsMalformedPacketException()
    {
        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            ResultPacket.ReadOk([0x01])
        );

        Assert.Contains("OK packet", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadOk_WithTruncatedPayload_ThrowsMalformedPacketException()
    {
        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            ResultPacket.ReadOk([ResultPacket.OkHeader])
        );

        Assert.Contains("packet", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadOk_WhenAffectedRowsExceedsInt64_ThrowsMalformedPacketException()
    {
        using var writer = new ProtocolWriter();
        writer.WriteByte(ResultPacket.OkHeader);
        writer.WriteLengthEncodedInteger((ulong)long.MaxValue + 1UL);
        writer.WriteLengthEncodedInteger(0);

        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            ResultPacket.ReadOk(writer.WrittenSpan)
        );

        Assert.Contains("affected-row", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadError_WithInvalidHeader_ThrowsMalformedPacketException()
    {
        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            ResultPacket.ReadError([0x00], null)
        );

        Assert.Contains("ERR packet", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadError_WithTruncatedPayload_ThrowsMalformedPacketException()
    {
        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            ResultPacket.ReadError([ProtocolConstants.ErrorPacketHeader, 0x01], null)
        );

        Assert.Contains("packet", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadError_WithTruncatedSqlStateMarker_ThrowsMalformedPacketException()
    {
        MalformedPacketException exception = Assert.Throws<MalformedPacketException>(() =>
            ResultPacket.ReadError(
                [ProtocolConstants.ErrorPacketHeader, 0x28, 0x04, (byte)'#', (byte)'4'],
                null
            )
        );

        Assert.Contains("SQLSTATE", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(MalformedColumnDefinitionPayloads))]
    public void ReadColumnDefinition_MalformedPayload_ThrowsMalformedPacketException(byte[] payload)
    {
        Assert.Throws<MalformedPacketException>(() =>
            TextResultParser.ReadColumnDefinition(payload)
        );
        Assert.Throws<MalformedPacketException>(() =>
            TextResultParser.ReadColumnDefinition(payload, includeColumnNames: false)
        );
    }

    [Fact]
    public async Task ReadAsync_MalformedColumnDefinitionPacket_ThrowsMalformedPacketException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream stream = StarRocksPacketFactory.PayloadStream(
            firstSequenceId: 1,
            [ProtocolConstants.NullValueMarker]
        );
        var packetReader = new PacketReader(stream);
        packetReader.ResetSequence(1);

        await Assert
            .ThrowsAsync<MalformedPacketException>(async () =>
                await TextResultParser
                    .ReadAsync([0x01], packetReader, null, ct)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    public static TheoryData<byte[]> MalformedColumnDefinitionPayloads() =>
        new()
        {
            { [] },
            { [ProtocolConstants.NullValueMarker] },
            { StarRocksPacketFactory.ColumnDefinition("bad_length", fixedFieldsLength: 0x0B) },
            { StarRocksPacketFactory.ColumnDefinition("truncated")[..^1] },
            { [.. StarRocksPacketFactory.ColumnDefinition("trailing"), 0xAA] },
        };

    private static ColumnDefinition Column(string name) =>
        TextResultParser.ReadColumnDefinition(StarRocksPacketFactory.ColumnDefinition(name));
}
