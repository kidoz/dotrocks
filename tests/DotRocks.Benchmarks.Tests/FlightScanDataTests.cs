using Xunit;

namespace DotRocks.Benchmarks.Tests;

public sealed class FlightScanDataTests
{
    [Theory]
    [InlineData(FlightScan.Numeric10K, 10_000)]
    [InlineData(FlightScan.Numeric100K, 100_000)]
    [InlineData(FlightScan.Numeric1M, 1_000_000)]
    [InlineData(FlightScan.Text10K, 10_000)]
    [InlineData(FlightScan.Text100K, 100_000)]
    [InlineData(FlightScan.WideText4MiB, 64)]
    public void CheckCount_RejectsMissingAndExtraRows(FlightScan workload, int rows)
    {
        var scan = new FlightScanData(workload);
        Assert.Equal(rows, scan.CheckCount(rows));
        Assert.Throws<InvalidOperationException>(() => scan.CheckCount(rows - 1));
        Assert.Throws<InvalidOperationException>(() => scan.CheckCount(rows + 1));
    }

    [Fact]
    public void CheckNumbers_RequiresOrderedIdsAndFullWidthValues()
    {
        FlightScanData.CheckNumbers(1_000_000, 1_000_000, 2_000_000, -1_000_000, 1_000_000_000_000);
        Assert.Throws<InvalidOperationException>(() => FlightScanData.CheckNumbers(1, 2, 4, -2, 4));
        Assert.Throws<InvalidOperationException>(() => FlightScanData.CheckNumbers(2, 2, 4, -2, 3));
    }

    [Fact]
    public void CheckText_RejectsWrongRowNullAndCorruptFinalCharacter()
    {
        var scan = new FlightScanData(FlightScan.WideText4MiB);
        string text = new('a', 65_536);
        scan.CheckText(2, 2, text);
        Assert.Throws<InvalidOperationException>(() => scan.CheckText(1, 2, text));
        Assert.Throws<InvalidOperationException>(() => scan.CheckText(2, 2, null));
        Assert.Throws<InvalidOperationException>(() => scan.CheckText(2, 2, text[..^1] + "b"));
    }
}
