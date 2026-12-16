using System.Diagnostics.CodeAnalysis;
using System.Text;
using BenchmarkDotNet.Attributes;
using DotRocks.Data;
using DotRocks.Data.Protocol.Commands;
using DotRocks.Data.Protocol.Results;
using DotRocks.Data.Protocol.Serialization;

namespace DotRocks.Benchmarks;

/// <summary>
/// Benchmarks the protocol serialization and value-parsing hot paths.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory(BenchmarkCategories.Local)]
[SuppressMessage(
    "Design",
    "CA1515:Consider making public types internal",
    Justification = "BenchmarkDotNet requires public benchmark types."
)]
public class SerializationBenchmarks
{
    private static readonly byte[] IntegerText = Encoding.UTF8.GetBytes("1234567");
    private static readonly byte[] StringText = Encoding.UTF8.GetBytes("the quick brown fox");
    private static readonly ColumnDefinition IntegerColumn = Column((byte)ColumnType.Long, 11);
    private static readonly ColumnDefinition StringColumn = Column((byte)ColumnType.VarString, 0);

    [Benchmark]
    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "BenchmarkDotNet requires public instance benchmark methods."
    )]
    public string ConstructLogicalConnection()
    {
        using var connection = new DotRocksConnection(
            "Server=127.0.0.1;Port=9030;User ID=bench;Ssl Mode=Required;Pooling=true;Maximum Pool Size=8"
        );
        return connection.DataSource;
    }

    [Benchmark]
    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "BenchmarkDotNet requires public instance benchmark methods."
    )]
    public byte[] WriteLengthEncodedRow()
    {
        using var writer = new ProtocolWriter();
        writer.WriteLengthEncodedInteger(3);
        writer.WriteLengthEncodedString("warehouse", Encoding.UTF8);
        writer.WriteLengthEncodedString("events", Encoding.UTF8);
        writer.WriteLengthEncodedString("the quick brown fox", Encoding.UTF8);
        return writer.ToArray();
    }

    [Benchmark]
    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "BenchmarkDotNet requires public instance benchmark methods."
    )]
    public string? ReadLengthEncodedString()
    {
        using var writer = new ProtocolWriter();
        writer.WriteLengthEncodedString("the quick brown fox", Encoding.UTF8);
        var reader = new ProtocolReader(writer.ToArray());
        return reader.ReadLengthEncodedString(Encoding.UTF8, out _);
    }

    [Benchmark]
    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "BenchmarkDotNet requires public instance benchmark methods."
    )]
    public object ParseIntegerValue() =>
        ColumnTypeMapper.ParseTextValue(IntegerColumn, IntegerText);

    [Benchmark]
    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "BenchmarkDotNet requires public instance benchmark methods."
    )]
    public object ParseStringValue() => ColumnTypeMapper.ParseTextValue(StringColumn, StringText);

    [Benchmark]
    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "BenchmarkDotNet requires public instance benchmark methods."
    )]
    public string FormatSqlLiteral() => SqlLiteralFormatter.Format("O'Brien \\ \"value\"");

    private static ColumnDefinition Column(byte columnType, uint columnLength) =>
        new(
            "def",
            string.Empty,
            string.Empty,
            string.Empty,
            "c",
            "c",
            CharacterSet: 33,
            columnLength,
            columnType,
            Flags: 0,
            Decimals: 0
        );
}
