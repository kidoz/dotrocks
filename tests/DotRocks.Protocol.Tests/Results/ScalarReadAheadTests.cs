using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;
using Xunit;
using static DotRocks.Protocol.Tests.TestInfrastructure.StarRocksPacketFactory;

namespace DotRocks.Protocol.Tests.Results;

public sealed class ScalarReadAheadTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 4)]
    [InlineData(false, 7)]
    [InlineData(true, 16)]
    [InlineData(false, 512)]
    [InlineData(true, 512)]
    public async Task Response_CompletesSplitPacketsAndConsumesBufferedEof(
        bool asynchronous,
        int size
    )
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = PayloadStream(
            1,
            [1],
            ColumnDefinition("answer", (byte)ColumnType.Long),
            Eof(),
            TextRow("42"),
            Eof()
        );
        var largeWindow = new Lazy<byte[]>(() => new byte[16384]);
        var packets = new PacketReader(stream) { RowBuffer = largeWindow };
        packets.ResetSequence(1);
        StreamingQueryResult result;
        if (asynchronous)
        {
            await packets.ReadAheadAsync(new byte[size], token).ConfigureAwait(true);
            var first = await packets.ReadPayloadAsync(token).ConfigureAwait(true);
            result = await TextResultParser
                .ReadStreamingAsync(first, packets, null, token, includeColumnNames: false)
                .ConfigureAwait(true);
        }
        else
        {
            packets.ReadAhead(new byte[size]);
            result = ReadScalarHeader(packets);
        }

        var rows = result.RowReader;
        Assert.NotNull(rows);
        var values = asynchronous
            ? await rows.ReadRowAsync(token).ConfigureAwait(true)
            : rows.ReadRow();
        Assert.NotNull(values);
        Assert.Equal(42, Assert.Single(values));
        Assert.Equal(size >= stream.Length, rows.TryDrainBufferedPacket());
        if (!rows.IsConsumed)
        {
            await rows.DrainAsync(token).ConfigureAwait(true);
        }
        Assert.True(rows.IsConsumed);
        Assert.Equal(6, packets.SequenceId);
        Assert.False(packets.HasBufferedBytes);
        Assert.False(largeWindow.IsValueCreated);
    }

    private static StreamingQueryResult ReadScalarHeader(PacketReader packets) =>
        TextResultParser.ReadStreaming(
            packets.ReadPayload(),
            packets,
            null,
            includeColumnNames: false
        );

    [Theory]
    [InlineData("ok", false)]
    [InlineData("ok", true)]
    [InlineData("error", false)]
    [InlineData("error", true)]
    [InlineData("columnError", false)]
    [InlineData("columnError", true)]
    public async Task Response_RejectsBytesAfterTerminalPacket(string kind, bool asynchronous)
    {
        byte[][] payloads = kind switch
        {
            "ok" => [Ok(), Ok()],
            "error" => [Error(), Ok()],
            _ =>
            [
                [1],
                Error(),
                Ok(),
            ],
        };
        using var stream = PayloadStream(0, payloads);
        var packets = new PacketReader(stream);
        packets.ReadAhead(new byte[512]);
        var first = await packets
            .ReadPayloadAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        if (asynchronous)
        {
            await Assert
                .ThrowsAsync<MalformedPacketException>(async () =>
                    await TextResultParser
                        .ReadStreamingAsync(
                            first,
                            packets,
                            null,
                            TestContext.Current.CancellationToken,
                            includeColumnNames: false
                        )
                        .ConfigureAwait(true)
                )
                .ConfigureAwait(true);
        }
        else
        {
            Assert.Throws<MalformedPacketException>(() =>
                TextResultParser.ReadStreaming(first, packets, null, includeColumnNames: false)
            );
        }
    }

    [Fact]
    public void BufferedDrain_LeavesPartialEofForTimedDrain()
    {
        using var stream = PayloadStream(0, TextRow("1"), TextRow("2"), Eof());
        var packets = new PacketReader(stream);
        packets.ReadAhead(new byte[stream.Length - 1]);
        var column = TextResultParser.ReadColumnDefinition(
            ColumnDefinition("answer", (byte)ColumnType.Long)
        );
        var rows = ResultRowReader.ForText(packets, [column], null);
        Assert.Equal(1, Assert.Single(rows.ReadRow()!));
        Assert.False(rows.TryDrainBufferedPacket());
        Assert.False(rows.TryDrainBufferedPacket());
        Assert.Equal(2, packets.SequenceId);
        Assert.Equal(stream.Length - 1, stream.Position);
        rows.Drain();
        Assert.True(rows.IsConsumed);
        Assert.False(packets.HasBufferedBytes);
    }

    [Fact]
    public void BufferedDrain_RejectsUnexpectedBytesAfterEof()
    {
        using var stream = PayloadStream(0, Eof(), Ok());
        var packets = new PacketReader(stream);
        packets.ReadAhead(new byte[512]);
        var rows = ResultRowReader.ForText(packets, [], null);
        Assert.Throws<MalformedPacketException>(() => rows.TryDrainBufferedPacket());
        Assert.False(rows.IsConsumed);
    }
}
