using System.Diagnostics.Metrics;
using System.Net.Sockets;
using DotRocks.Data;
using DotRocks.Data.Diagnostics;
using DotRocks.Data.Pooling;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.Pooling;

public sealed class DotRocksConnectionPoolTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task LeaseMetricFailure_ReleasesPermitWithoutRetrying(
        bool afterOpen,
        bool disposedListener
    )
    {
        var token = TestContext.Current.CancellationToken;
        async Task HoldOpenAsync(NetworkStream stream)
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], token).ConfigureAwait(true));
        }
        using var server = FakeStarRocksServer.Start(HoldOpenAsync, HoldOpenAsync);
        string connectionString = server.ConnectionString + ";Pooling=true;Maximum Pool Size=1";
        var options = DotRocksConnectionOptions.Parse(connectionString);
        var pool = DotRocksConnectionPool.GetPool(options);
        try
        {
            using var connection = new DotRocksConnection(connectionString);
            // Meter listeners are process-wide. Only fail this open, never a parallel test.
            var injecting = new AsyncLocal<bool>();
            Exception failure = disposedListener
                ? new ObjectDisposedException("listener")
                : new InvalidOperationException("Failed to record duration.");
            int calls = 0;
            using (var listener = new MeterListener())
            {
                listener.SetMeasurementEventCallback<double>(
                    (_, _, _, _) =>
                    {
                        if (injecting.Value)
                        {
                            calls++;
                            throw failure;
                        }
                    }
                );
                listener.EnableMeasurementEvents(
                    afterOpen
                        ? DotRocksTelemetry.ConnectionOpenDuration
                        : DotRocksTelemetry.PoolLeaseWaitDuration
                );
                injecting.Value = true;
                var error = await Record
                    .ExceptionAsync(() => connection.OpenAsync(token))
                    .ConfigureAwait(true);
                Assert.Same(failure, error);
            }
            Assert.Equal(0, pool.ActiveLeaseCount);
            Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
            Assert.Equal(1, calls);
            Assert.Equal(afterOpen ? 1 : 0, server.ConnectionCount);

            await connection.OpenAsync(token).ConfigureAwait(true);
            Assert.Equal(1, pool.ActiveLeaseCount);
            await connection.CloseAsync().ConfigureAwait(true);
            Assert.Equal(0, pool.ActiveLeaseCount);
            Assert.Equal(1, pool.IdleCount);
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Fact]
    public async Task GetPool_ConcurrentCallsForSameOptions_ReturnOneRegisteredInstance()
    {
        // Regression for the GetOrAdd creation race: every racing caller must converge on the
        // single registered pool, and losing instances are disposed (their eviction timers would
        // otherwise root them and keep firing forever).
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=pool-race.local;User ID=alice;Pooling=true"
        );
        try
        {
            using var startGate = new ManualResetEventSlim(initialState: false);
            Task<DotRocksConnectionPool>[] tasks =
            [
                .. Enumerable
                    .Range(0, 16)
                    .Select(_ =>
                        Task.Run(() =>
                        {
                            startGate.Wait(TestContext.Current.CancellationToken);
                            return DotRocksConnectionPool.GetPool(options);
                        })
                    ),
            ];
            startGate.Set();
            DotRocksConnectionPool[] pools = await Task.WhenAll(tasks)
                .WaitAsync(TestContext.Current.CancellationToken)
                .ConfigureAwait(true);

            Assert.All(pools, pool => Assert.Same(pools[0], pool));
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Fact]
    public void GetPool_AfterClear_ReturnsFreshUndisposedPool()
    {
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=pool-clear.local;User ID=alice;Pooling=true"
        );
        try
        {
            DotRocksConnectionPool first = DotRocksConnectionPool.GetPool(options);
            DotRocksConnectionPool.Clear(options);

            DotRocksConnectionPool second = DotRocksConnectionPool.GetPool(options);

            Assert.NotSame(first, second);
            Assert.Equal(0, second.IdleCount);
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Fact]
    public void EvictionCycle_DormantPool_IsReapedFromRegistry()
    {
        // A pool with no idle connections and no outstanding leases must be removed from the
        // process-wide registry (and its eviction timer disposed) so per-key connection-string
        // churn cannot accumulate pool objects and timers without bound. A subsequent GetPool must
        // return a fresh instance, proving the dormant one was reaped rather than reused.
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(
            "Server=pool-reap.local;User ID=alice;Pooling=true"
        );
        try
        {
            DotRocksConnectionPool first = DotRocksConnectionPool.GetPool(options);

            first.RunEvictionCycleForTests();

            DotRocksConnectionPool second = DotRocksConnectionPool.GetPool(options);
            Assert.NotSame(first, second);
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }
}
