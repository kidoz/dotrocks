using System.Data;
using System.Net.Sockets;
using System.Text;
using DotRocks.Data;
using DotRocks.Data.Pooling;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.DataReader;

public sealed class SequentialAccessTests
{
    [Fact]
    public void Read_ReusesSequentialBufferAcrossWideRows()
    {
        const int rowCount = 32;
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets);
        using var row = new ProtocolWriter();
        row.WriteLengthEncodedBytes(new byte[64 * 1024]);
        for (int i = 0; i < rowCount; i++)
        {
            writer.WritePayload(row.WrittenSpan);
        }
        writer.WritePayload(StarRocksPacketFactory.Eof());
        packets.Position = 0;

        using var reader = CreateReader(packets, [Column(ColumnType.Blob)]);
        // The first row grows the cursor to its maximum size. Advancing past unread
        // fields must reuse that storage even when every packet exceeds the window.
        Assert.True(reader.Read());
        long before = GC.GetAllocatedBytesForCurrentThread();
        int count = 1;
        while (reader.Read())
        {
            count++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(rowCount, count);
        Assert.True(
            allocated < 32 * 1024,
            $"Advancing across wide rows allocated {allocated} bytes."
        );
    }

    [Theory]
    [InlineData(256 * 1024)]
    [InlineData(4 * 1024 * 1024)]
    public void GetBytes_ReadsWideFieldsWithBoundedMemory(int size)
    {
        byte[] value = new byte[size];
        for (int i = 0; i < size; i++)
        {
            value[i] = (byte)(i % 251);
        }
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets);
        using var row = new ProtocolWriter();
        row.WriteLengthEncodedBytes(value);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload([0xfe, 0, 0, 2, 0]);
        packets.Position = 0;
        var buffer = new byte[4096];
        long before = GC.GetAllocatedBytesForCurrentThread();
        using var reader = CreateReader(packets, [Column(ColumnType.Blob)]);
        Assert.True(reader.Read());
        Assert.Equal(size, reader.GetBytes(0, 0, null, 0, 0));
        long firstRead = packets.Position;
        int offset = 0;
        while (offset < size)
        {
            int read = (int)reader.GetBytes(0, offset, buffer, 0, buffer.Length);
            if (read == 0 || !buffer.AsSpan(0, read).SequenceEqual(value.AsSpan(offset, read)))
            {
                Assert.Fail("Binary chunk mismatch.");
            }
            offset += read;
        }
        Assert.False(reader.Read());
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Payload {size}, initial read {firstRead}, allocated {allocated}"
        );
        Assert.True(
            firstRead <= 65536 && allocated < 131072,
            $"Payload {size}, initial read {firstRead}, allocated {allocated}"
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_SkipsPartialFieldsAndDecodesFollowingColumns(bool binary)
    {
        var token = TestContext.Current.CancellationToken;
        using var packets = new MemoryStream();
        const int packetSize = 4096;
        var writer = new PacketWriter(packets, packetSize);
        using var row = new ProtocolWriter();
        if (binary)
        {
            row.WriteByte(0);
            row.WriteByte(1 << 3);
        }
        row.WriteLengthEncodedBytes(new byte[50_000]);
        if (binary)
        {
            row.WriteFixedInteger(42, 4);
        }
        else
        {
            row.WriteByte(ProtocolConstants.NullValueMarker);
            row.WriteLengthEncodedBytes("42"u8);
        }
        row.WriteLengthEncodedString(new string('λ', 25_000), Encoding.UTF8);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload([0xfe, 0, 0, 2, 0]);
        packets.Position = 0;
        using var reader = CreateReader(
            packets,
            [
                Column(ColumnType.Blob),
                Column(ColumnType.VarString),
                Column(ColumnType.Long),
                Column(ColumnType.VarString),
            ],
            binary,
            packetSize
        );
        Assert.True(reader.HasRows);
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        using var stream = reader.GetStream(0);
        var buffer = new byte[128];
        Assert.Equal(128, await stream.ReadAsync(buffer, token).ConfigureAwait(true));
        Assert.True(await reader.IsDBNullAsync(1, token).ConfigureAwait(true));
        Assert.Equal(42, await reader.GetFieldValueAsync<int>(2, token).ConfigureAwait(true));
        Assert.Throws<InvalidOperationException>(() => reader.GetValue(0));
        using var text = reader.GetTextReader(3);
        Assert.Equal(
            new string('λ', 25_000),
            await text.ReadToEndAsync(token).ConfigureAwait(true)
        );
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        await Assert
            .ThrowsAsync<InvalidOperationException>(() => stream.ReadAsync(buffer, token).AsTask())
            .ConfigureAwait(true);
        Assert.Equal(
            50_000,
            (await reader.GetFieldValueAsync<byte[]>(0, token).ConfigureAwait(true)).Length
        );
        Assert.Equal(42, reader.GetInt32(2));
        Assert.False(await reader.ReadAsync(token).ConfigureAwait(true));
    }

    [Fact]
    public void Read_TransitionsBetweenSmallAndWideRows()
    {
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets);
        writer.WritePayload(StarRocksPacketFactory.TextRow("first"));
        writer.WritePayload(StarRocksPacketFactory.TextRow(new string('x', 50000)));
        writer.WritePayload(StarRocksPacketFactory.TextRow("last"));
        writer.WritePayload(StarRocksPacketFactory.Eof());
        packets.Position = 0;
        using var reader = CreateReader(packets, [Column(ColumnType.VarString)]);
        Assert.True(reader.Read());
        Assert.Equal("first", reader.GetString(0));
        Assert.True(reader.Read());
        using (var field = reader.GetTextReader(0))
        {
            Assert.Equal('x', field.Read());
        }
        Assert.True(reader.Read());
        Assert.Equal("last", reader.GetString(0));
        Assert.False(reader.Read());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(11)]
    [InlineData(16 * 1024)]
    public async Task ReadAsync_HandlesPartialPacketsAcrossSmallAndWideRows(int windowSize)
    {
        var token = TestContext.Current.CancellationToken;
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets);
        byte[] small = StarRocksPacketFactory.TextRow("abc");
        // Cross a sequence-id rollover, then switch to a field larger than both windows.
        for (int i = 0; i < 260; i++)
        {
            writer.WritePayload(small);
        }
        string wide = new('λ', 25_000);
        writer.WritePayload(StarRocksPacketFactory.TextRow(wide));
        writer.WritePayload(StarRocksPacketFactory.TextRow("last"));
        writer.WritePayload(StarRocksPacketFactory.Eof());
        packets.Position = 0;
        var window = new Lazy<byte[]>(() => new byte[windowSize]);
        using var reader = CreateReader(packets, [Column(ColumnType.VarString)], rowBuffer: window);
        for (int i = 0; i < 260; i++)
        {
            Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
            Assert.Equal("abc", reader.GetString(0));
        }
        Assert.True(window.IsValueCreated);
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        using (var field = reader.GetTextReader(0))
        {
            Assert.Equal(wide, await field.ReadToEndAsync(token).ConfigureAwait(true));
        }
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal("last", reader.GetString(0));
        Assert.False(await reader.ReadAsync(token).ConfigureAwait(true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_RejectsInvalidPrefetchedPackets(bool badSequence)
    {
        byte[] row = StarRocksPacketFactory.TextRow("abc");
        using var packets = StarRocksPacketFactory.PayloadStream(
            0,
            row,
            row,
            StarRocksPacketFactory.Eof(),
            StarRocksPacketFactory.Ok()
        );
        if (badSequence)
        {
            packets.GetBuffer()[MySqlPacket.HeaderLength + row.Length + 3] = 77;
        }
        using var reader = CreateReader(
            packets,
            [Column(ColumnType.VarString)],
            rowBuffer: new Lazy<byte[]>(new byte[128])
        );
        Assert.True(reader.Read());
        if (!badSequence)
        {
            Assert.True(reader.Read());
            Assert.Equal(packets.Length, packets.Position);
        }
        Assert.Throws<DotRocksException>(() => reader.Read());
    }

    [Fact]
    public void Read_EnforcesLogicalSizeLimitAcrossContinuations()
    {
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets, 4096);
        writer.WritePayload(StarRocksPacketFactory.TextRow(new string('x', 50000)));
        packets.Position = 0;
        var rows = ResultRowReader.ForText(
            new PacketReader(packets, 4096, 32768),
            [Column(ColumnType.VarString)],
            null
        );
        using var reader = new DotRocksDataReader(
            StreamingQueryResult.FromRows(rows.Columns, rows),
            behavior: CommandBehavior.SequentialAccess
        );
        Assert.Throws<DotRocksException>(() => reader.Read());
    }

    [Fact]
    public async Task GetTextReader_PreservesUtf8AcrossRefillsAndStopsAtNextColumn()
    {
        var token = TestContext.Current.CancellationToken;
        // Split a four-byte character at the text reader's 1 KiB boundary and a
        // two-byte character at the cursor boundary after the three-byte length.
        string value = new string('a', 1023) + "😀" + new string('b', 15353) + "λend";
        using var packets = StarRocksPacketFactory.PayloadStream(
            0,
            StarRocksPacketFactory.TextRow(value, "next"),
            StarRocksPacketFactory.Eof()
        );
        using var reader = CreateReader(
            packets,
            [Column(ColumnType.VarString), Column(ColumnType.VarString)]
        );
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        using (var field = reader.GetTextReader(0))
        {
            var chars = new char[257];
            var result = new StringBuilder();
            int read;
            while ((read = await field.ReadAsync(chars, token).ConfigureAwait(true)) > 0)
            {
                result.Append(chars, 0, read);
            }
            Assert.Equal(value, result.ToString());
        }
        Assert.Equal("next", reader.GetString(1));
        Assert.False(await reader.ReadAsync(token).ConfigureAwait(true));
    }

    [Fact]
    public async Task GetStream_CanceledBufferedReadLeavesDestinationUntouched()
    {
        var token = TestContext.Current.CancellationToken;
        using var packets = StarRocksPacketFactory.PayloadStream(
            0,
            StarRocksPacketFactory.BinaryRow(new byte[50_000]),
            StarRocksPacketFactory.Eof()
        );
        using var reader = CreateReader(packets, [Column(ColumnType.Blob)]);
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        using var field = reader.GetStream(0);
        byte[] destination = [42];
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(true);
        await Assert
            .ThrowsAnyAsync<OperationCanceledException>(() =>
                field.ReadAsync(destination, canceled.Token).AsTask()
            )
            .ConfigureAwait(true);
        Assert.Equal(42, destination[0]);
        Assert.Equal(0, field.Position);
    }

    [Fact]
    public void GetBytes_AlternatesBufferedReadsAndForwardSkipsWithoutCrossingFields()
    {
        byte[] data = new byte[40_000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 251);
        }
        using var packets = StarRocksPacketFactory.PayloadStream(
            0,
            StarRocksPacketFactory.BinaryRow(data, "next"u8.ToArray()),
            StarRocksPacketFactory.Eof()
        );
        using var reader = CreateReader(
            packets,
            [Column(ColumnType.Blob), Column(ColumnType.VarString)]
        );
        Assert.True(reader.Read());
        byte[] buffer = new byte[512];
        foreach (int offset in new[] { 0, 512, 16_200, 16_712, 39_400, 39_912 })
        {
            int length = Math.Min(buffer.Length, data.Length - offset);
            Assert.Equal(length, reader.GetBytes(0, offset, buffer, 0, buffer.Length));
            Assert.True(data.AsSpan(offset, length).SequenceEqual(buffer.AsSpan(0, length)));
        }
        Assert.Equal(0, reader.GetBytes(0, data.Length, buffer, 0, buffer.Length));
        Assert.Throws<InvalidOperationException>(() =>
            reader.GetBytes(0, 0, buffer, 0, buffer.Length)
        );
        Assert.Equal("next", reader.GetString(1));
        Assert.False(reader.Read());
    }

    [Fact]
    public void GetChars_PreservesUtf8AcrossChunksAndRejectsBackwardSeeks()
    {
        string value = "\uFEFF" + string.Concat(Enumerable.Repeat("aλ😀", 10_000));
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets);
        using var row = new ProtocolWriter();
        row.WriteLengthEncodedString(value, Encoding.UTF8);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload([0xfe, 0, 0, 2, 0]);
        packets.Position = 0;
        using var reader = CreateReader(packets, [Column(ColumnType.VarString)]);
        Assert.True(reader.Read());
        char[] chars = new char[value.Length];
        for (int offset = 0; offset < value.Length; offset += 257)
        {
            int length = Math.Min(257, value.Length - offset);
            Assert.Equal(length, reader.GetChars(0, offset, chars, offset, length));
        }
        Assert.Equal(value, new string(chars));
        Assert.Throws<InvalidOperationException>(() => reader.GetChars(0, 0, chars, 0, 1));
        Assert.False(reader.Read());
    }

    [Fact]
    public async Task DisposeAsync_DrainsExactMultipleAndStopsBeforeNextMessage()
    {
        var token = TestContext.Current.CancellationToken;
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets, 4096);
        using var row = new ProtocolWriter();
        row.WriteLengthEncodedBytes(new byte[32768 - 3]);
        Assert.Equal(32768, row.Length);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload([0xfe, 0, 0, 2, 0]);
        long end = packets.Position;
        writer.WritePayload([1, 2, 3]);
        packets.Position = 0;
        using var reader = CreateReader(packets, [Column(ColumnType.Blob)], packetSize: 4096);
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        using var stream = reader.GetStream(0);
        Assert.Equal(7, await stream.ReadAsync(new byte[7], token).ConfigureAwait(true));
        await reader.DisposeAsync().ConfigureAwait(true);
        Assert.Equal(end, packets.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_RejectsMalformedWideRow(bool badSequence)
    {
        using var packets = new MemoryStream();
        var writer = new PacketWriter(packets, 4096);
        using var row = new ProtocolWriter();
        row.WriteLengthEncodedBytes(new byte[50000]);
        if (!badSequence)
        {
            row.WriteByte(1);
        }
        writer.WritePayload(row.WrittenSpan);
        if (badSequence)
        {
            packets.GetBuffer()[5 * 4100 + 3] = 123;
        }
        packets.Position = 0;
        using var reader = CreateReader(packets, [Column(ColumnType.Blob)], packetSize: 4096);
        Assert.True(reader.Read());
        Assert.Throws<DotRocksException>(() => reader.Read());
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("timeout")]
    [InlineData("disconnect")]
    public async Task InterruptedFieldRead_RetiresTheConnectionAndUnblocksWaiter(string fault)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task StallAsync(NetworkStream stream)
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            var request = new PacketReader(stream);
            await request.ReadPayloadAsync(token).ConfigureAwait(true);
            var response = new PacketWriter(stream);
            response.ResetSequence(request.SequenceId);
            await response.WritePayloadAsync(new byte[] { 1 }, token).ConfigureAwait(true);
            await response
                .WritePayloadAsync(
                    StarRocksPacketFactory.ColumnDefinition("data", (byte)ColumnType.Blob),
                    token
                )
                .ConfigureAwait(true);
            await response
                .WritePayloadAsync(StarRocksPacketFactory.Eof(), token)
                .ConfigureAwait(true);

            // Declare a 50,000-byte blob, deliver only the first 16 KiB, then stall.
            byte[] prefix = new byte[MySqlPacket.HeaderLength + 16 * 1024];
            new PacketHeader(50_003, response.SequenceId).WriteTo(prefix);
            prefix[4] = ProtocolConstants.LengthEncodedTwoBytePrefix;
            prefix[5] = 0x50;
            prefix[6] = 0xc3;
            await stream.WriteAsync(prefix, token).ConfigureAwait(true);
            await release.Task.WaitAsync(token).ConfigureAwait(true);
        }

        async Task RecoverAsync(NetworkStream stream)
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            await FakeStarRocksServer
                .ReadCommandAndReplyResultSetAsync(stream, "42")
                .ConfigureAwait(true);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], token).ConfigureAwait(true));
        }

        using var server = FakeStarRocksServer.Start(StallAsync, RecoverAsync);
        string connectionString = server.ConnectionString + ";Pooling=true;Maximum Pool Size=1";
        var options = DotRocksConnectionOptions.Parse(connectionString);
        var pool = DotRocksConnectionPool.GetPool(options);
        try
        {
            using var connection = new DotRocksConnection(connectionString);
            await connection.OpenAsync(token).ConfigureAwait(true);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT data FROM test";
            command.CommandTimeout = fault == "timeout" ? 1 : 0;
            using var reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess, token)
                .ConfigureAwait(true);
            Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
            using var field = reader.GetStream(0);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task read = field.ReadAsync(new byte[32 * 1024], cancellation.Token).AsTask();
            Assert.False(read.IsCompleted);
            using var waiter = new DotRocksConnection(connectionString);
            Task opening = waiter.OpenAsync(token);
            Assert.False(opening.IsCompleted);
            Assert.Equal(1, pool.ActiveLeaseCount);
            if (fault == "cancel")
            {
                await cancellation.CancelAsync().ConfigureAwait(true);
                await Assert
                    .ThrowsAnyAsync<OperationCanceledException>(() => read)
                    .ConfigureAwait(true);
            }
            else
            {
                if (fault == "disconnect")
                {
                    release.SetResult();
                }
                var error = await Assert
                    .ThrowsAsync<DotRocksException>(() => read)
                    .ConfigureAwait(true);
                Assert.True(error.IsTransient);
                if (fault == "timeout")
                {
                    Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    Assert.DoesNotContain(
                        "timed out",
                        error.Message,
                        StringComparison.OrdinalIgnoreCase
                    );
                }
            }
            Assert.Equal(ConnectionState.Closed, connection.State);
            release.TrySetResult();
            await opening.ConfigureAwait(true);
            Assert.Equal(2, server.ConnectionCount);
            using var probe = waiter.CreateCommand();
            probe.CommandText = "SELECT 42";
            Assert.Equal("42", await probe.ExecuteScalarAsync(token).ConfigureAwait(true));
            await waiter.CloseAsync().ConfigureAwait(true);
            Assert.Equal(0, pool.ActiveLeaseCount);
            Assert.Equal(1, pool.IdleCount);
        }
        finally
        {
            release.TrySetResult();
            DotRocksConnectionPool.Clear(options);
        }
    }

    private static DotRocksDataReader CreateReader(
        Stream stream,
        ColumnDefinition[] columns,
        bool binary = false,
        int packetSize = MySqlPacket.MaxPacketPayloadLength,
        Lazy<byte[]>? rowBuffer = null
    )
    {
        var packets = new PacketReader(stream, packetSize) { RowBuffer = rowBuffer };
        var rows = binary
            ? ResultRowReader.ForBinary(packets, columns, null)
            : ResultRowReader.ForText(packets, columns, null);
        return new DotRocksDataReader(
            StreamingQueryResult.FromRows(columns, rows),
            behavior: CommandBehavior.SequentialAccess
        );
    }

    private static ColumnDefinition Column(ColumnType type) =>
        new("def", "", "", "", "value", "value", 0x21, uint.MaxValue, (byte)type, 0, 0);
}
