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
    private readonly char[] _characters = new char[4096];
    private byte[] _packets = [];
    private ColumnDefinition[] _textColumns = [];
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
        _textColumns =
        [
            _columns[0] with
            {
                CharacterSet = 33,
                ColumnType = (byte)ColumnType.VarString,
            },
        ];
        using var stream = new MemoryStream();
        var writer = new PacketWriter(stream);
        using var row = new ProtocolWriter();
        byte[] value = new byte[FieldSize];
        value.AsSpan().Fill((byte)'a');
        row.WriteLengthEncodedBytes(value);
        writer.WritePayload(row.WrittenSpan);
        writer.WritePayload([0xfe, 0, 0, 2, 0]);
        _packets = stream.ToArray();
    }

    /// <summary>Reads the entire binary value through the ADO.NET sequential reader.</summary>
    [Benchmark]
    public long StreamBinaryField()
    {
        using var stream = new MemoryStream(_packets, writable: false);
        using var reader = CreateReader(stream, _columns);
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

    /// <summary>Reads UTF-8 chunks with the same per-fetch timeout as a live command.</summary>
    [Benchmark]
    public async Task<int> StreamTextFieldAsync()
    {
        using var stream = new MemoryStream(_packets, writable: false);
        using var scope = new ActiveOperationScope(
            new ActiveOperationGate(),
            30,
            "Reader busy.",
            CancellationToken.None
        );
        using var reader = CreateReader(stream, _textColumns);
        reader.AttachOperationScope(scope);
        int total = 0;
        if (await reader.ReadAsync())
        {
            using var field = reader.GetTextReader(0);
            int count;
            while ((count = await field.ReadAsync(_characters.AsMemory())) > 0)
            {
                total += count;
            }
        }
        if (total != FieldSize || await reader.ReadAsync())
        {
            throw new InvalidOperationException("Unexpected sequential text length.");
        }
        return total;
    }

    private static DotRocksDataReader CreateReader(Stream stream, ColumnDefinition[] columns)
    {
        var rows = ResultRowReader.ForText(new PacketReader(stream), columns, null);
        return new DotRocksDataReader(
            StreamingQueryResult.FromRows(columns, rows),
            behavior: CommandBehavior.SequentialAccess
        );
    }
}
