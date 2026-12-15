using System.Data;
using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using DotRocks.Data;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Benchmarks;

/// <summary>Measures the cost of reading one wide field in fixed-size chunks.</summary>
[MemoryDiagnoser]
[BenchmarkCategory(BenchmarkCategories.Local)]
[SuppressMessage(
    "Design",
    "CA1515:Consider making public types internal",
    Justification = "BenchmarkDotNet requires public benchmark types."
)]
public class SequentialAccessBenchmarks
{
    private readonly byte[] _chunk = new byte[4096];
    private byte[] _packets = [];
    private ColumnDefinition[] _columns = [];

    /// <summary>Size of the binary value, excluding packet headers.</summary>
    [Params(256 * 1024, 4 * 1024 * 1024)]
    public int FieldSize { get; set; }

    /// <summary>Constructs the result packets outside the timed operation.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _columns =
        [
            new ColumnDefinition(
                "def",
                "",
                "",
                "",
                "payload",
                "payload",
                63,
                (uint)FieldSize,
                (byte)ColumnType.Blob,
                0,
                0
            ),
        ];
        using var stream = new MemoryStream();
        var writer = new PacketWriter(stream);
        using var row = new ProtocolWriter();
        row.WriteLengthEncodedBytes(new byte[FieldSize]);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload([0xfe, 0, 0, 2, 0]);
        _packets = stream.ToArray();
    }

    /// <summary>Reads the entire binary value through the ADO.NET sequential reader.</summary>
    [Benchmark]
    public long StreamBinaryField()
    {
        using var stream = new MemoryStream(_packets, writable: false);
        var rows = ResultRowReader.ForText(new PacketReader(stream), _columns, null);
        using var reader = new DotRocksDataReader(
            StreamingQueryResult.FromRows(_columns, rows),
            behavior: CommandBehavior.SequentialAccess
        );
        long total = 0;
        if (reader.Read())
        {
            long count;
            while ((count = reader.GetBytes(0, total, _chunk, 0, _chunk.Length)) > 0)
            {
                total += count;
            }
        }
        if (total != FieldSize || reader.Read())
        {
            throw new InvalidOperationException("Unexpected sequential result size.");
        }
        return total;
    }
}
