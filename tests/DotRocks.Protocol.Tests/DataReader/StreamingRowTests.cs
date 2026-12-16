using System.Data;
using DotRocks.Data;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;
using Xunit;
using static DotRocks.Protocol.Tests.TestInfrastructure.StarRocksPacketFactory;

namespace DotRocks.Protocol.Tests.DataReader;

public sealed class StreamingRowTests
{
    [Fact]
    public void Scalar_DoesNotAllocateTheReadAheadWindow()
    {
        using var stream = PayloadStream(0, TextRow("42"), Eof());
        var buffer = new Lazy<byte[]>(() => new byte[256]);
        var packets = new PacketReader(stream) { RowBuffer = buffer };
        var rows = ResultRowReader.ForText(packets, [Column(ColumnType.Long)], null);
        Assert.Equal(42, rows.ReadRow()![0]);
        Assert.Null(rows.ReadRow());
        Assert.False(buffer.IsValueCreated);
    }

    [Fact]
    public void Window_ReportsServerErrorAfterBufferedRows()
    {
        using var stream = PayloadStream(0, TextRow("1"), TextRow("2"), Error());
        var packets = new PacketReader(stream) { RowBuffer = new(new byte[256]) };
        var rows = ResultRowReader.ForText(packets, [Column(ColumnType.Long)], null);
        var first = rows.ReadRow();
        Assert.True(packets.HasBufferedBytes);
        Assert.Equal(2, rows.ReadRow()![0]);
        var error = Assert.Throws<DotRocksException>(() => rows.ReadRow());
        Assert.Equal(1064, error.ServerErrorCode);
        Assert.Equal(1, first![0]);
        Assert.True(rows.IsConsumed);
        Assert.False(packets.HasBufferedBytes);
    }

    [Theory]
    [InlineData(CommandBehavior.Default)]
    [InlineData(CommandBehavior.SequentialAccess)]
    public async Task ReusedCells_PreserveValuesAndConversionsAcrossRows(CommandBehavior behavior)
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = PayloadStream(
            0,
            TextRow("1", "2", "3.5", "first"),
            TextRow("-9", "42", "12.7500", "second"),
            TextRow("17", "8000000000", "-2.25", "third"),
            [0xfb, 0xfb, 0xfb, 0xfb],
            TextRow("0", "-1", "0", "last"),
            Eof()
        );
        var rows = ResultRowReader.ForText(
            new PacketReader(stream) { RowBuffer = new(new byte[256]) },
            [
                Column(ColumnType.Long),
                Column(ColumnType.LongLong),
                Column(ColumnType.NewDecimal),
                Column(ColumnType.VarString),
            ],
            null
        );
        using var reader = new DotRocksDataReader(
            StreamingQueryResult.FromRows(rows.Columns, rows),
            behavior: behavior
        );
        Assert.True(reader.HasRows);
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        object[] saved = new object[4];
        Assert.Equal(4, reader.GetValues(saved));
        object boxed = await reader.GetFieldValueAsync<object>(1, token).ConfigureAwait(true);
        Assert.Equal(-9L, reader.GetInt64(0));
        Assert.Equal(42, reader.GetInt32(1));
        Assert.Equal(
            12.75m,
            await reader.GetFieldValueAsync<decimal>(2, token).ConfigureAwait(true)
        );
        Assert.Equal(42L, await reader.GetFieldValueAsync<long?>(1, token).ConfigureAwait(true));
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal(17, reader.GetInt32(0));
        Assert.Equal(8000000000L, reader.GetInt64(1));
        Assert.Equal(-2.25m, reader.GetDecimal(2));
        Assert.Throws<OverflowException>(() => reader.GetInt32(1));
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.True(await reader.IsDBNullAsync(0, token).ConfigureAwait(true));
        Assert.Null(await reader.GetFieldValueAsync<long?>(1, token).ConfigureAwait(true));
        Assert.Throws<InvalidCastException>(() => reader.GetDecimal(2));
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal(-1L, reader.GetInt64(1));
        Assert.False(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal(42L, boxed);
        Assert.Equal(new object[] { -9, 42L, 12.7500m, "second" }, saved);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(12)]
    [InlineData(32)]
    [InlineData(256)]
    public async Task Window_SplitHeadersAndContinuationPacketsKeepSequence(int size)
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream();
        var writer = new PacketWriter(stream, maxPayloadPerPacket: 12);
        writer.ResetSequence(254);
        string[] values = ["a", "bravo", "elevenchars", new string('x', 42), "last"];
        foreach (string value in values)
        {
            await writer.WritePayloadAsync(TextRow(value), token).ConfigureAwait(true);
        }
        await writer.WritePayloadAsync(Eof(), token).ConfigureAwait(true);
        stream.Position = 0;
        var packets = new PacketReader(stream, maxPayloadPerPacket: 12)
        {
            RowBuffer = new(new byte[size]),
        };
        packets.ResetSequence(254);
        var rows = ResultRowReader.ForText(packets, [Column(ColumnType.VarString)], null);
        for (int i = 0; i < values.Length; i++)
        {
#pragma warning disable CA1849 // Alternate synchronous and asynchronous consumers of the same window.
            var row =
                i % 2 == 0 ? rows.ReadRow() : await rows.ReadRowAsync(token).ConfigureAwait(true);
#pragma warning restore CA1849
            Assert.Equal(values[i], row![0]);
        }
        Assert.Null(await rows.ReadRowAsync(token).ConfigureAwait(true));
        Assert.Equal(writer.SequenceId, packets.SequenceId);
        Assert.False(packets.HasBufferedBytes);
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("limit")]
    [InlineData("trailing")]
    [InlineData("truncated")]
    public void Window_RejectsMalformedBufferedPackets(string fault)
    {
        var first = TextRow("ok");
        using var stream = PayloadStream(
            0,
            first,
            fault == "trailing" ? Eof() : TextRow("second"),
            Eof()
        );
        if (fault == "sequence")
        {
            stream.GetBuffer()[MySqlPacket.HeaderLength + first.Length + 3] = 22;
        }
        if (fault == "truncated")
        {
            stream.SetLength(MySqlPacket.HeaderLength + first.Length + 2);
        }
        var packets = new PacketReader(stream, maxLogicalPayloadLength: fault == "limit" ? 5 : 256)
        {
            RowBuffer = new(new byte[256]),
        };
        var rows = ResultRowReader.ForText(packets, [Column(ColumnType.VarString)], null);
        Assert.Equal("ok", rows.ReadRow()![0]);
        Assert.True(packets.HasBufferedBytes);
        var error = Assert.Throws<MalformedPacketException>(() => rows.ReadRow());
        Assert.Equal(fault == "limit", error.IsPayloadTooLarge);
    }

    [Fact]
    public async Task Window_CancellationStopsBeforeConsumingAnotherBufferedRow()
    {
        using var stream = PayloadStream(0, TextRow("first"), TextRow("second"), Eof());
        var packets = new PacketReader(stream) { RowBuffer = new(new byte[256]) };
        var rows = ResultRowReader.ForText(packets, [Column(ColumnType.VarString)], null);
        Assert.NotNull(
            await rows.ReadRowAsync(TestContext.Current.CancellationToken).ConfigureAwait(true)
        );
        Assert.True(packets.HasBufferedBytes);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await rows.ReadRowAsync(new CancellationToken(true)).ConfigureAwait(true)
        );
        Assert.Equal(1, packets.SequenceId);
        await rows.DrainAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(rows.IsConsumed);
        Assert.False(packets.HasBufferedBytes);
    }

    private static ColumnDefinition Column(ColumnType type) =>
        new("def", "", "", "", "value", "value", 33, 20, (byte)type, 0, 4);
}
