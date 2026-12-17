using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Apache.Arrow;
using Apache.Arrow.Types;
using DotRocks.Data;
using DotRocks.FlightSql;
using Xunit;

namespace DotRocks.FlightSql.Tests;

[SuppressMessage(
    "Reliability",
    "CA2007:Consider calling ConfigureAwait on the awaited task",
    Justification = "Await-using declarations in xUnit tests intentionally retain the test context."
)]
public sealed class DotRocksFlightSqlDataReaderTests
{
    [Fact]
    public async Task TypedNumericReads_DoNotBoxMatchingValues()
    {
        var schema = new Schema(
            [
                new Field("id", Int64Type.Default, false),
                new Field("count", Int32Type.Default, false),
                new Field("weight", DoubleType.Default, false),
                new Field("flags", UInt32Type.Default, false),
            ],
            null
        );
        using var ids = new Int64Array.Builder().Append(10_000_000_000L).Build();
        using var counts = new Int32Array.Builder().Append(-123).Build();
        using var weights = new DoubleArray.Builder().Append(1.25).Build();
        using var flags = new UInt32Array.Builder().Append(uint.MaxValue).Build();
        using var batch = new RecordBatch(schema, [ids, counts, weights, flags], 1);
        var result = new DotRocksFlightSqlResult(schema, 1, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        Assert.True(
            await reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(true)
        );

        double ReadFields() =>
            reader.GetInt64(0)
            + reader.GetInt32(1)
            + reader.GetDouble(2)
            + reader.GetFieldValue<uint>(3);

        const double expected = 10_000_000_000L - 123 + 1.25 + uint.MaxValue;
        Assert.Equal(expected, ReadFields());
        const int iterations = 4096;
        double total = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            total += ReadFields();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expected * iterations, total);
        Assert.True(allocated < 4096, $"Typed numeric reads allocated {allocated} bytes.");
    }

    [Fact]
    public async Task TypedNumericReads_PreserveConversionsNullsAndReaderPosition()
    {
        var schema = new Schema([new Field("id", Int64Type.Default, true)], null);
        using var source = new Int64Array.Builder()
            .Append(42)
            .Append(long.MaxValue)
            .AppendNull()
            .Build();
        using var ids = source.Slice(1, 2);
        using var batch = new RecordBatch(schema, [ids], 2);
        var result = new DotRocksFlightSqlResult(schema, 2, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        var token = TestContext.Current.CancellationToken;

        Assert.Throws<InvalidOperationException>(() => reader.GetInt64(0));
        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Equal(long.MaxValue, reader.GetInt64(0));
        Assert.Equal(
            long.MaxValue,
            await reader.GetFieldValueAsync<long?>(0, token).ConfigureAwait(true)
        );
        Assert.Equal(
            long.MaxValue,
            await reader.GetFieldValueAsync<long>(0, token).ConfigureAwait(true)
        );
        Assert.Equal(long.MaxValue, Assert.IsType<long>(reader.GetValue(0)));
        Assert.Equal((decimal)long.MaxValue, reader.GetDecimal(0));
        Assert.Throws<OverflowException>(() => reader.GetInt32(0));

        Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.True(await reader.IsDBNullAsync(0, token).ConfigureAwait(true));
        Assert.Same(
            DBNull.Value,
            await reader.GetFieldValueAsync<object>(0, token).ConfigureAwait(true)
        );
        Assert.Throws<InvalidCastException>(() => reader.GetInt64(0));
        Assert.Throws<InvalidCastException>(() => reader.GetFieldValue<long?>(0));
        Assert.False(await reader.ReadAsync(token).ConfigureAwait(true));
        Assert.Throws<InvalidOperationException>(() => reader.GetInt64(0));
    }

    [Fact]
    public void GetFieldValue_DoesNotExposeDateAndTimestampStorageAsIntegers()
    {
        var day = new DateOnly(2026, 12, 17);
        var instant = new DateTimeOffset(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);
        using var dates = new Date32Array.Builder().Append(day).Build();
        using var timestamps = new TimestampArray.Builder().Append(instant).Build();

        Assert.Equal(day, ArrowValueConverter.GetFieldValue<DateOnly>(dates, 0));
        Assert.Equal(instant.DateTime, ArrowValueConverter.GetFieldValue<DateTime>(timestamps, 0));
        Assert.Throws<InvalidCastException>(() => ArrowValueConverter.GetFieldValue<int>(dates, 0));
        Assert.Throws<InvalidCastException>(() =>
            ArrowValueConverter.GetFieldValue<long>(timestamps, 0)
        );
    }

    [Fact]
    public void GetFieldValue_ResolvesNumericDictionaryValuesAndNulls()
    {
        var type = new DictionaryType(Int32Type.Default, Int64Type.Default, false);
        using var indices = new Int32Array.Builder().Append(1).Append(0).AppendNull().Build();
        using var values = new Int64Array.Builder().AppendNull().Append(42).Build();
        using var dictionary = new DictionaryArray(type, indices, values);

        Assert.Equal(42L, ArrowValueConverter.GetFieldValue<long>(dictionary, 0));
        Assert.Equal(42, ArrowValueConverter.GetFieldValue<int>(dictionary, 0));
        Assert.Throws<InvalidCastException>(() =>
            ArrowValueConverter.GetFieldValue<long>(dictionary, 1)
        );
        Assert.Throws<InvalidCastException>(() =>
            ArrowValueConverter.GetFieldValue<long>(dictionary, 2)
        );
    }

    [Fact]
    public async Task IsDBNullAsync_ResolvesNullDictionaryEntriesAndIndices()
    {
        var type = new DictionaryType(Int32Type.Default, StringType.Default, false);
        var schema = new Schema([new Field("value", type, true)], null);
        using var indices = new Int32Array.Builder().Append(0).Append(1).AppendNull().Build();
        using var values = new StringArray.Builder().Append("text").AppendNull().Build();
        using var dictionary = new DictionaryArray(type, indices, values);
        using var batch = new RecordBatch(schema, [dictionary], 3);
        var result = new DotRocksFlightSqlResult(schema, 3, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        var token = TestContext.Current.CancellationToken;
        foreach (bool expected in new[] { false, true, true })
        {
            Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
            Assert.Equal(expected, await reader.IsDBNullAsync(0, token).ConfigureAwait(true));
        }
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(1048576)]
    public async Task IsDBNullAsync_DoesNotMaterializeBinaryValues(int size)
    {
        byte[] payload = new byte[size];
        var schema = new Schema([new Field("payload", BinaryType.Default, false)], null);
        using var payloads = new BinaryArray.Builder().Append(payload).Build();
        using var batch = new RecordBatch(schema, [payloads], 1);
        var result = new DotRocksFlightSqlResult(schema, 1, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        Assert.True(
            await reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(true)
        );
        var token = TestContext.Current.CancellationToken;
        Assert.False(await reader.IsDBNullAsync(0, token).ConfigureAwait(true));
        long before = GC.GetAllocatedBytesForCurrentThread();
        int count = 0;
        for (int i = 0; i < 10; i++)
        {
            if (await reader.IsDBNullAsync(0, token).ConfigureAwait(true))
            {
                count++;
            }
        }
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, count);
        Assert.True(delta < 4096, $"Allocated {delta} bytes");
    }

    [Fact]
    public async Task ReadAsync_MaterializesPrimitiveValuesAndNulls()
    {
        var schema = new Schema(
            [
                new Field("enabled", BooleanType.Default, false),
                new Field("name", StringType.Default, true),
                new Field("payload", BinaryType.Default, false),
            ],
            null
        );
        using var enabled = new BooleanArray.Builder().Append(true).Append(false).Build();
        using var names = new StringArray.Builder().Append("alpha").AppendNull().Build();
        using var payloads = new BinaryArray.Builder().Append([1, 2]).Append([3]).Build();
        using var batch = new RecordBatch(schema, [enabled, names, payloads], 2);
        var result = new DotRocksFlightSqlResult(schema, 2, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        Assert.True(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));
        Assert.True(reader.GetBoolean(0));
        Assert.Equal("alpha", reader.GetString(1));
        Assert.Equal(
            [1, 2],
            await reader.GetFieldValueAsync<byte[]>(2, cancellationToken).ConfigureAwait(true)
        );

        Assert.True(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));
        Assert.False(reader.GetBoolean(0));
        Assert.True(await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(true));
        Assert.Equal(
            [3],
            await reader.GetFieldValueAsync<byte[]>(2, cancellationToken).ConfigureAwait(true)
        );
        Assert.False(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));
    }

    [Fact]
    public void SynchronousRead_IsRejectedExplicitly()
    {
        var schema = new Schema([], null);
        var result = new DotRocksFlightSqlResult(schema, 0, 0, true, _ => EmptyBatches());
        using var reader = new DotRocksFlightSqlDataReader(result);

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => reader.Read());

        Assert.Contains("asynchronous only", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_MaterializesListAndStructValues()
    {
        var listType = new ListType(Int32Type.Default);
        var structType = new StructType([
            new Field("code", Int32Type.Default, false),
            new Field("label", StringType.Default, true),
        ]);
        var schema = new Schema(
            [new Field("items", listType, false), new Field("detail", structType, false)],
            null
        );
        using var listValues = new Int32Array.Builder().Append(1).Append(2).Build();
        using var offsets = new ArrowBuffer.Builder<int>().Append(0).Append(2).Build();
        using var list = new ListArray(listType, 1, offsets, listValues, ArrowBuffer.Empty);
        using var codes = new Int32Array.Builder().Append(7).Build();
        using var labels = new StringArray.Builder().Append("seven").Build();
        using var detail = new StructArray(structType, 1, [codes, labels], ArrowBuffer.Empty);
        using var batch = new RecordBatch(schema, [list, detail], 1);
        var result = new DotRocksFlightSqlResult(schema, 1, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        Assert.True(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));
        Assert.Equal([1, 2], Assert.IsType<object[]>(reader.GetValue(0)));
        var structValue = Assert.IsType<Dictionary<string, object?>>(reader.GetValue(1));
        Assert.Equal(7, structValue["code"]);
        Assert.Equal("seven", structValue["label"]);
    }

    [Fact]
    public void GetValue_MaterializesSlicedStructAtLogicalIndex()
    {
        var structType = new StructType([
            new Field("code", Int32Type.Default, false),
            new Field("label", StringType.Default, false),
        ]);
        using var codes = new Int32Array.Builder().Append(7).Append(8).Build();
        using var labels = new StringArray.Builder().Append("seven").Append("eight").Build();
        using var detail = new StructArray(structType, 2, [codes, labels], ArrowBuffer.Empty);
        using IArrowArray slice = detail.Slice(1, 1);

        var value = Assert.IsType<Dictionary<string, object?>>(
            ArrowValueConverter.GetValue(slice, 0)
        );

        Assert.Equal(8, value["code"]);
        Assert.Equal("eight", value["label"]);
    }

    [Fact]
    public async Task ReadAsync_LaterCancellationTokenCancelsActiveStream()
    {
        var schema = new Schema([new Field("value", Int32Type.Default, false)], null);
        using var values = new Int32Array.Builder().Append(1).Build();
        using var batch = new RecordBatch(schema, [values], 1);
        var streamBlocked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var result = new DotRocksFlightSqlResult(
            schema,
            -1,
            -1,
            true,
            token => BlockingAfterBatch(batch, streamBlocked, token)
        );
        await using var reader = new DotRocksFlightSqlDataReader(result);

        Assert.True(await reader.ReadAsync(CancellationToken.None).ConfigureAwait(true));
        using var cancellation = new CancellationTokenSource();
        Task<bool> pendingRead = reader.ReadAsync(cancellation.Token);
        await streamBlocked.Task.ConfigureAwait(true);
        await cancellation.CancelAsync().ConfigureAwait(true);

        await Assert
            .ThrowsAnyAsync<OperationCanceledException>(() => pendingRead)
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task ReadAsync_ReportsDecimalsWithTheTypeItMaterializes()
    {
        var narrowType = new Decimal128Type(18, 4);
        var wideType = new Decimal128Type(38, 0);
        var schema = new Schema(
            [new Field("narrow", narrowType, false), new Field("wide", wideType, false)],
            null
        );
        using var narrow = new Decimal128Array.Builder(narrowType).Append(12.3456m).Build();
        using var wide = new Decimal128Array.Builder(wideType)
            .Append("12345678901234567890123456789012345678")
            .Build();
        using var batch = new RecordBatch(schema, [narrow, wide], 1);
        var result = new DotRocksFlightSqlResult(schema, 1, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        Assert.True(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));

        Assert.Equal(typeof(decimal), reader.GetFieldType(0));
        Assert.IsType<decimal>(reader.GetValue(0));
        Assert.Equal(12.3456m, reader.GetValue(0));
        Assert.Equal(12.3456m, reader.GetDecimal(0));

        // Precision that System.Decimal cannot hold must be reported as DotRocksDecimal so the
        // declared field type matches the materialized value.
        Assert.Equal(typeof(DotRocksDecimal), reader.GetFieldType(1));
        var value = Assert.IsType<DotRocksDecimal>(reader.GetValue(1));
        Assert.Equal("12345678901234567890123456789012345678", value.ToString());
        Assert.Equal(
            value,
            await reader
                .GetFieldValueAsync<DotRocksDecimal>(1, cancellationToken)
                .ConfigureAwait(true)
        );
        Assert.Throws<DotRocksPrecisionLossException>(() => reader.GetDecimal(1));
    }

    [Fact]
    public async Task GetDecimal_ConvertsWideColumnsThatHoldRepresentableValues()
    {
        var wideType = new Decimal128Type(38, 2);
        var schema = new Schema([new Field("amount", wideType, false)], null);
        using var amounts = new Decimal128Array.Builder(wideType).Append("1234.56").Build();
        using var batch = new RecordBatch(schema, [amounts], 1);
        var result = new DotRocksFlightSqlResult(schema, 1, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);

        Assert.True(
            await reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(true)
        );

        Assert.Equal(1234.56m, reader.GetDecimal(0));
        Assert.Equal(
            1234.56m,
            await reader
                .GetFieldValueAsync<decimal>(0, TestContext.Current.CancellationToken)
                .ConfigureAwait(true)
        );
    }

    [Fact]
    public async Task GetOrdinal_ReportsMissingColumnsWithTheAdoNetException()
    {
        var schema = new Schema([new Field("value", Int32Type.Default, false)], null);
        using var values = new Int32Array.Builder().Append(1).Build();
        using var batch = new RecordBatch(schema, [values], 1);
        var result = new DotRocksFlightSqlResult(schema, 1, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);

        Assert.Equal(0, reader.GetOrdinal("VALUE"));
        Assert.Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("missing"));
        Assert.Throws<IndexOutOfRangeException>(() => reader.GetName(1));
        Assert.Throws<IndexOutOfRangeException>(() => reader.GetName(-1));
    }

    [Fact]
    public async Task GetBytes_ReadsInChunksWithoutRematerializingTheValue()
    {
        byte[] payload = [.. Enumerable.Range(0, 4096).Select(value => (byte)value)];
        var schema = new Schema([new Field("payload", BinaryType.Default, false)], null);
        using var payloads = new BinaryArray.Builder().Append(payload).Build();
        using var batch = new RecordBatch(schema, [payloads], 1);
        var result = new DotRocksFlightSqlResult(schema, 1, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);

        Assert.True(
            await reader.ReadAsync(TestContext.Current.CancellationToken).ConfigureAwait(true)
        );

        var buffer = new byte[64];
        var read = new List<byte>(payload.Length);
        long baseline = GC.GetAllocatedBytesForCurrentThread();
        for (long offset = 0; offset < payload.Length; offset += buffer.Length)
        {
            long count = reader.GetBytes(0, offset, buffer, 0, buffer.Length);
            read.AddRange(buffer.AsSpan(0, (int)count));
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
        Assert.Equal(payload, read);

        // Re-materializing per chunk would allocate at least payload.Length per chunk; one shared
        // materialization keeps the whole loop close to a single copy of the value.
        Assert.True(
            allocated < payload.Length * 4,
            $"Chunked reads allocated {allocated} bytes for a {payload.Length}-byte value."
        );
    }

    [Fact]
    public async Task GetChars_ReadsInChunksAcrossRows()
    {
        string first = new('a', 512);
        string second = new('b', 512);
        var schema = new Schema([new Field("text", StringType.Default, false)], null);
        using var values = new StringArray.Builder().Append(first).Append(second).Build();
        using var batch = new RecordBatch(schema, [values], 2);
        var result = new DotRocksFlightSqlResult(schema, 2, -1, true, _ => SingleBatch(batch));
        await using var reader = new DotRocksFlightSqlDataReader(result);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var buffer = new char[128];

        Assert.True(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));
        Assert.Equal(first.Length, reader.GetChars(0, 0, null, 0, 0));
        Assert.Equal(128, reader.GetChars(0, 0, buffer, 0, buffer.Length));
        Assert.Equal(new string('a', 128), new string(buffer));
        Assert.Equal(128, reader.GetChars(0, 384, buffer, 0, buffer.Length));
        Assert.Equal(new string('a', 128), new string(buffer));

        Assert.True(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));
        Assert.Equal(128, reader.GetChars(0, 0, buffer, 0, buffer.Length));
        Assert.Equal(new string('b', 128), new string(buffer));
    }

    private static async IAsyncEnumerable<RecordBatch> SingleBatch(RecordBatch batch)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield return batch;
    }

    private static async IAsyncEnumerable<RecordBatch> EmptyBatches()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    private static async IAsyncEnumerable<RecordBatch> BlockingAfterBatch(
        RecordBatch batch,
        TaskCompletionSource streamBlocked,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return batch;
        streamBlocked.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
    }
}
