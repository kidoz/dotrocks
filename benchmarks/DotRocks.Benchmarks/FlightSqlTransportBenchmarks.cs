using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Apache.Arrow;
using BenchmarkDotNet.Attributes;
using DotRocks.Data;
using DotRocks.FlightSql;

namespace DotRocks.Benchmarks;

/// <summary>
/// Compares MySQL-protocol row materialization, Flight SQL row materialization, and direct Arrow
/// record-batch consumption against the same live StarRocks result set.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory(BenchmarkCategories.ServerBacked)]
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "BenchmarkDotNet calls GlobalCleanup to dispose the owned connections and data source."
)]
[SuppressMessage(
    "Design",
    "CA1515:Consider making public types internal",
    Justification = "BenchmarkDotNet requires public benchmark types."
)]
public class FlightSqlTransportBenchmarks
{
    /// <summary>The result shape and number of rows requested from both transports.</summary>
    [ParamsAllValues]
    public FlightScan Workload { get; set; }

    private FlightScanData _scan = null!;
    private DotRocksFlightSqlDataSource _flightDataSource = null!;
    private DotRocksFlightSqlDbConnection _flightConnection = null!;
    private DotRocksConnection _mysqlConnection = null!;

    [GlobalSetup]
    public void Setup()
    {
        _scan = new FlightScanData(Workload);

        string endpoint =
            Environment.GetEnvironmentVariable("DOTROCKS_BENCH_FLIGHT_ENDPOINT")
            ?? "grpc://127.0.0.1:9408";
        Uri[] allowedEndpoints = (
            Environment.GetEnvironmentVariable("DOTROCKS_BENCH_FLIGHT_ALLOWED_ENDPOINTS")
            ?? string.Empty
        )
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => new Uri(value, UriKind.Absolute))
            .ToArray();
        var flightOptions = new DotRocksFlightSqlOptions(
            new Uri(endpoint),
            Environment.GetEnvironmentVariable("DOTROCKS_BENCH_USER") ?? "root",
            Environment.GetEnvironmentVariable("DOTROCKS_BENCH_PASSWORD") ?? string.Empty
        )
        {
            AllowInsecureTransport = endpoint.StartsWith("grpc://", StringComparison.Ordinal),
            AllowedEndpointAddresses = allowedEndpoints,
            CommandTimeout = TimeSpan.FromMinutes(2),
        };

        // Connections are established once so that every iteration measures transport throughput
        // instead of connection and session setup.
        _flightDataSource = new DotRocksFlightSqlDataSource(flightOptions);
        _flightConnection = _flightDataSource.CreateConnection();
        _flightConnection.Open();
        _mysqlConnection = new DotRocksConnection(BenchmarkServer.BaseConnectionString);
        _mysqlConnection.Open();
    }

    /// <summary>Reads typed values from the native SQL protocol.</summary>
    [Benchmark(Baseline = true)]
    public Task<int> MySqlProtocolRows() => ReadRowsAsync(_mysqlConnection);

    /// <summary>Reads the same typed values through the Flight SQL ADO.NET adapter.</summary>
    [Benchmark]
    public Task<int> FlightSqlRows() => ReadRowsAsync(_flightConnection);

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The query is built solely from fixed benchmark cases."
    )]
    private async Task<int> ReadRowsAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = _scan.Query;
        await using var reader = await command.ExecuteReaderAsync();
        int rows = 0;
        while (await reader.ReadAsync())
        {
            long id = reader.GetInt64(0);
            if (_scan.IsNumeric)
            {
                FlightScanData.CheckNumbers(
                    ++rows,
                    id,
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3)
                );
            }
            else
            {
                _scan.CheckText(++rows, id, reader.GetString(1));
            }
        }
        return _scan.CheckCount(rows);
    }

    /// <summary>Reads every projected value directly from Arrow arrays.</summary>
    [Benchmark]
    public async Task<int> FlightSqlRecordBatches()
    {
        DotRocksFlightSqlResult result = await _flightDataSource.ExecuteQueryAsync(_scan.Query);
        int rows = 0;
        await foreach (RecordBatch batch in result.ReadRecordBatchesAsync())
        {
            using (batch)
            {
                var ids = (Int64Array)batch.Column(0);
                if (_scan.IsNumeric)
                {
                    var doubled = (Int64Array)batch.Column(1);
                    var negatives = (Int64Array)batch.Column(2);
                    var squares = (Int64Array)batch.Column(3);
                    for (int i = 0; i < batch.Length; i++)
                    {
                        FlightScanData.CheckNumbers(
                            ++rows,
                            ids.GetValue(i)!.Value,
                            doubled.GetValue(i)!.Value,
                            negatives.GetValue(i)!.Value,
                            squares.GetValue(i)!.Value
                        );
                    }
                }
                else
                {
                    var values = (StringArray)batch.Column(1);
                    for (int i = 0; i < batch.Length; i++)
                    {
                        _scan.CheckText(++rows, ids.GetValue(i)!.Value, values.GetString(i));
                    }
                }
            }
        }
        return _scan.CheckCount(rows);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _flightConnection.Dispose();
        _flightDataSource.Dispose();
        _mysqlConnection.Dispose();
    }
}
