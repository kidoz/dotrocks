using System.Diagnostics.CodeAnalysis;

namespace DotRocks.Benchmarks;

/// <summary>Generated scans shared by all three transport benchmarks.</summary>
[SuppressMessage(
    "Design",
    "CA1515:Consider making public types internal",
    Justification = "BenchmarkDotNet requires public parameter types."
)]
public enum FlightScan
{
    Numeric10K,
    Numeric100K,
    Numeric1M,
    Text10K,
    Text100K,
    WideText4MiB,
}

internal sealed class FlightScanData
{
    private readonly string _even;
    private readonly string _odd;
    private readonly int _rowCount;

    public FlightScanData(FlightScan workload)
    {
        (_rowCount, int textLength) = workload switch
        {
            FlightScan.Numeric10K => (10_000, 0),
            FlightScan.Numeric100K => (100_000, 0),
            FlightScan.Numeric1M => (1_000_000, 0),
            FlightScan.Text10K => (10_000, 16),
            FlightScan.Text100K => (100_000, 16),
            FlightScan.WideText4MiB => (64, 65_536),
            _ => throw new ArgumentOutOfRangeException(nameof(workload)),
        };
        _even = new string('a', textLength);
        _odd = new string('b', textLength);
        IsNumeric = textLength == 0;
        string projection = IsNumeric
            ? "CAST(n * 2 AS BIGINT), CAST(-n AS BIGINT), CAST(n * n AS BIGINT)"
            : FormattableString.Invariant($"repeat(if(n % 2 = 0, 'a', 'b'), {textLength})");
        Query = FormattableString.Invariant(
            $"""
            SELECT n, {projection}
            FROM (SELECT CAST(generate_series AS BIGINT) AS n
                  FROM TABLE(generate_series(1, {_rowCount}))) AS generated_rows
            ORDER BY n
            """
        );
    }

    public string Query { get; }
    public bool IsNumeric { get; }

    public static void CheckNumbers(int row, long id, long doubled, long negative, long square)
    {
        if (row != id || doubled != id * 2 || negative != -id || square != id * id)
        {
            throw new InvalidOperationException("Unexpected numeric result.");
        }
    }

    public void CheckText(int row, long id, string? value)
    {
        if (row != id || value != (row % 2 == 0 ? _even : _odd))
        {
            throw new InvalidOperationException("Unexpected text result.");
        }
    }

    public int CheckCount(int rows) =>
        rows == _rowCount
            ? rows
            : throw new InvalidOperationException("Unexpected result row count.");
}
