using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using BenchmarkDotNet.Attributes;
using DotRocks.Data;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Benchmarks;

/// <summary>
/// Measures end-to-end row materialization — packet framing, text decoding, and the typed
/// <see cref="DotRocksDataReader"/> accessors — over an in-memory result set, so per-row cost and
/// allocation are guarded by the performance budget without needing a live server. The
/// server-backed <see cref="LargeResultStreamingBenchmarks"/> covers real network behavior but is
/// excluded from the budget gate, which left the read path's per-row allocation ungoverned.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory(BenchmarkCategories.Local)]
[SuppressMessage(
    "Design",
    "CA1515:Consider making public types internal",
    Justification = "BenchmarkDotNet requires public benchmark types."
)]
public class ResultMaterializationBenchmarks
{
    /// <summary>
    /// Rows per operation. The budget divided by this count is the effective per-row allocation
    /// ceiling, so changing it requires re-deriving the budget.
    /// </summary>
    public const int RowCount = 256;

    private byte[] _resultSetPackets = [];
    private byte[] _scalarPackets = [];
    private ColumnDefinition[] _columns = [];

    [GlobalSetup]
    public void Setup()
    {
        _scalarPackets = BuildScalarPackets();
        _columns =
        [
            Column("id", ColumnType.LongLong, length: 20),
            Column("name", ColumnType.VarString, length: 64),
            Column("amount", ColumnType.NewDecimal, length: 18, decimals: 4),
        ];

        using var stream = new MemoryStream();
        var writer = new PacketWriter(stream);
        for (int i = 0; i < RowCount; i++)
        {
            using var row = new ProtocolWriter();
            row.WriteLengthEncodedString(i.ToString(CultureInfo.InvariantCulture), Encoding.UTF8);
            row.WriteLengthEncodedString(
                string.Create(CultureInfo.InvariantCulture, $"warehouse-{i}"),
                Encoding.UTF8
            );
            row.WriteLengthEncodedString(
                string.Create(CultureInfo.InvariantCulture, $"{i}.{i % 10000:D4}"),
                Encoding.UTF8
            );
            writer.WritePayload(row.WrittenSpan);
        }

        writer.WritePayload([0xFE, 0x00, 0x00, 0x02, 0x00]);
        _resultSetPackets = stream.ToArray();
    }

    /// <summary>
    /// Reads every row through the public reader surface with typed accessors, which is what a
    /// consumer scanning a large result set actually pays per row.
    /// </summary>
    [Benchmark]
    public long MaterializeRows()
    {
        using var stream = new MemoryStream(_resultSetPackets, writable: false);
        using var reader = CreateReader(stream);
        long checksum = 0;
        while (reader.Read())
        {
            checksum += ReadValues(reader);
        }
        return checksum;
    }

    /// <summary>Guards the async reader against allocating a task per row.</summary>
    [Benchmark]
    public async Task<long> MaterializeRowsAsync()
    {
        using var stream = new MemoryStream(_resultSetPackets, writable: false);
        using var reader = CreateReader(stream);
        long checksum = 0;
        while (await reader.ReadAsync())
        {
            checksum += ReadValues(reader);
        }
        return checksum;
    }

    [Benchmark]
    public async Task<object> MaterializeScalarAsync()
    {
        using var stream = new MemoryStream(_scalarPackets, writable: false);
        var result = await TextResultParser.ReadStreamingAsync(
            [1],
            new PacketReader(stream),
            null,
            CancellationToken.None,
            includeColumnNames: false
        );
        await using var reader = new DotRocksDataReader(result);
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException("The scalar result was empty.");
        }
        return reader.GetValue(0);
    }

    private static byte[] BuildScalarPackets()
    {
        // Long aliases make accidental metadata copies visible in the allocation budget.
        using var stream = new MemoryStream();
        var writer = new PacketWriter(stream);
        using var column = new ProtocolWriter();
        column.WriteLengthEncodedString("def", Encoding.UTF8);
        column.WriteBytes([0, 0, 0]); // Empty schema, table and original table.
        string alias = new('x', 512);
        column.WriteLengthEncodedString(alias, Encoding.UTF8);
        column.WriteLengthEncodedString(alias, Encoding.UTF8);
        column.WriteLengthEncodedInteger(12);
        column.WriteFixedInteger(33, 2);
        column.WriteFixedInteger(11, 4);
        column.WriteByte((byte)ColumnType.Long);
        column.WriteFixedInteger(0, 5); // Flags, decimals and filler.
        writer.WritePayload(column.WrittenSpan);
        writer.WritePayload([0xFE, 0, 0, 2, 0]);
        writer.WritePayload([2, (byte)'4', (byte)'2']);
        writer.WritePayload([0xFE, 0, 0, 2, 0]);
        return stream.ToArray();
    }

    private DotRocksDataReader CreateReader(Stream stream)
    {
        var rows = ResultRowReader.ForText(new PacketReader(stream), _columns, connectionId: null);
        return new DotRocksDataReader(StreamingQueryResult.FromRows(_columns, rows));
    }

    private static long ReadValues(DotRocksDataReader reader) =>
        reader.GetInt64(0) + reader.GetString(1).Length + (long)reader.GetDecimal(2);

    private static ColumnDefinition Column(
        string name,
        ColumnType type,
        uint length,
        byte decimals = 0
    ) =>
        new(
            "def",
            string.Empty,
            string.Empty,
            string.Empty,
            name,
            name,
            CharacterSet: 33,
            ColumnLength: length,
            (byte)type,
            Flags: 0,
            decimals
        );
}
