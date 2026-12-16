using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using DotRocks.Data;

namespace DotRocks.Benchmarks;

/// <summary>Measures the effect of idle pool size on a single lease without SQL or parsing.</summary>
[MemoryDiagnoser]
[BenchmarkCategory(BenchmarkCategories.ServerBacked)]
[SuppressMessage(
    "Design",
    "CA1515:Consider making public types internal",
    Justification = "BenchmarkDotNet requires public benchmark types."
)]
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "BenchmarkDotNet calls GlobalCleanup to dispose the data source."
)]
public class IdlePoolBenchmarks
{
    private DotRocksDataSource _source = null!;

    [Params(1, 32)]
    public int IdleConnections { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var builder = new DotRocksConnectionStringBuilder(BenchmarkServer.BaseConnectionString)
        {
            Pooling = true,
            MinimumPoolSize = 0,
            MaximumPoolSize = IdleConnections,
        };
        _source = new DotRocksDataSource(builder.ConnectionString);

        // Hold all leases until the pool is full so warmup cannot reuse the first socket.
        var held = new List<DbConnection>(IdleConnections);
        try
        {
            for (int i = 0; i < IdleConnections; i++)
            {
                held.Add(_source.OpenConnection());
            }
        }
        finally
        {
            foreach (var connection in held)
            {
                connection.Dispose();
            }
        }
    }

    [Benchmark]
    public async Task LeaseAndReturn()
    {
        await using var connection = await _source.OpenConnectionAsync();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _source.ClearPool();
        _source.Dispose();
    }
}
