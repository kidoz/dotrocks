using DotRocks.Data;
using DotRocks.Data.Pooling;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.Pooling;

public sealed class DotRocksPhysicalConnectionTests
{
    [Fact]
    public async Task Open_DisablesNagleOnTheSocket()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A second accepted connection would fail the test: there is no handler for it.
        using var server = FakeStarRocksServer.Start(
            FakeStarRocksServer.HandleOpenOnlyConnectionAsync
        );
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            server.ConnectionString
        );

        using DotRocksPhysicalConnection physical = await DotRocksPhysicalConnection
            .OpenAsync(options, ct)
            .ConfigureAwait(true);

        // Each packet is written as its header and then its payload. With Nagle's algorithm the
        // payload waits for the header to be acknowledged before it leaves the client.
        Assert.True(physical.IsNagleDisabled);
    }
}
