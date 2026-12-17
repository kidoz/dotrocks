using System.Data;
using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using DotRocks.Data;

namespace DotRocks.Benchmarks;

/// <summary>
/// Measures the cost of transferring and decoding 64 wide text fields on an open connection.
/// The two wide scans request identical rows. The ID-only query omits the 4 MiB payload.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory(BenchmarkCategories.ServerBacked)]
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "BenchmarkDotNet calls GlobalCleanup to dispose the connection."
)]
[SuppressMessage(
    "Design",
    "CA1515:Consider making public types internal",
    Justification = "BenchmarkDotNet requires public benchmark types."
)]
public class WideTextStreamingBenchmarks
{
    private enum Scan
    {
        SkipText,
        ReadText,
        IdsOnly,
    }

    private const string WideQuery = """
        SELECT CAST(generate_series AS INT) AS id,
               repeat(if(generate_series % 2 = 0, 'a', 'b'), 65536)
        FROM TABLE(generate_series(1, 64)) ORDER BY id
        """;
    private const string IdQuery = """
        SELECT CAST(generate_series AS INT) AS id
        FROM TABLE(generate_series(1, 64)) ORDER BY id
        """;
    private readonly char[] _buffer = new char[4096];
    private DotRocksConnection _connection = null!;

    /// <summary>Excludes connection setup from the timed scans.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _connection = new DotRocksConnection(BenchmarkServer.BaseConnectionString);
        _connection.Open();
    }

    /// <summary>Transfers the text and advances past it without decoding it.</summary>
    [Benchmark(Baseline = true)]
    public Task SkipText() => ScanAsync(Scan.SkipText);

    /// <summary>Streams and checks every character of the same result.</summary>
    [Benchmark]
    public Task ReadText() => ScanAsync(Scan.ReadText);

    /// <summary>Requests only the IDs, avoiding generation and transfer of the text.</summary>
    [Benchmark]
    public Task SelectIdsOnly() => ScanAsync(Scan.IdsOnly);

    /// <summary>Releases the connection after the last scan.</summary>
    [GlobalCleanup]
    public void Cleanup() => _connection.Dispose();

    private async Task ScanAsync(Scan scan)
    {
        using var command = _connection.CreateCommand();
        if (scan == Scan.IdsOnly)
        {
            command.CommandText = IdQuery;
        }
        else
        {
            command.CommandText = WideQuery;
        }
        using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        for (int id = 1; id <= 64; id++)
        {
            if (!await reader.ReadAsync() || reader.GetInt32(0) != id)
            {
                throw new InvalidOperationException("Missing or out-of-order result row.");
            }
            if (scan != Scan.ReadText)
            {
                continue;
            }

            using var field = reader.GetTextReader(1);
            int total = 0;
            int count;
            while ((count = await field.ReadAsync(_buffer.AsMemory())) > 0)
            {
                if (_buffer.AsSpan(0, count).ContainsAnyExcept(id % 2 == 0 ? 'a' : 'b'))
                {
                    throw new InvalidOperationException("Unexpected text contents.");
                }
                total += count;
            }
            if (total != 65_536)
            {
                throw new InvalidOperationException("Unexpected text length.");
            }
        }
        if (await reader.ReadAsync())
        {
            throw new InvalidOperationException("Unexpected extra result row.");
        }
    }
}
