using System.Data.Common;
using System.Globalization;
using DotRocks.Data.Pooling;
using Xunit;

namespace DotRocks.Data.IntegrationTests;

[Collection("StarRocks integration")]
public sealed class ConnectionPoolReapIntegrationTests
{
    [Fact]
    public async Task Lease_ValidatesOnlyTheSelectedIdleConnection()
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        var token = TestContext.Current.CancellationToken;
        var options = DotRocksConnectionOptions.Parse(BuildPoolingConnectionString());
        DotRocksConnectionPool.Clear(options);
        try
        {
            var pool = DotRocksConnectionPool.GetPool(options);
            using var first = await pool.LeaseAsync(token).ConfigureAwait(true);
            using var second = await pool.LeaseAsync(token).ConfigureAwait(true);
            first.Return(reusable: true);
            second.Return(reusable: true);

            // Simulate a failure behind the FIFO head. Neither leasing nor returning the
            // healthy head should scan the queue. The next lease must skip the broken socket.
            second.PhysicalConnection.MarkBroken();
            using var head = await pool.LeaseAsync(token).ConfigureAwait(true);
            Assert.Same(first.PhysicalConnection, head.PhysicalConnection);
            Assert.Equal(1, pool.IdleCount);
            head.Return(reusable: true);
            Assert.Equal(2, pool.IdleCount);

            using var next = await pool.LeaseAsync(token).ConfigureAwait(true);
            Assert.Same(first.PhysicalConnection, next.PhysicalConnection);
            Assert.Equal(0, pool.IdleCount);
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Fact]
    public async Task Lease_ExpiresOldestIdleConnectionDownToMinimum()
    {
        IntegrationTestEnvironment.SkipUnlessEnabled();
        var token = TestContext.Current.CancellationToken;
        // A zero interval on internal options expires entries immediately without a timer race.
        var options = DotRocksConnectionOptions.Parse(BuildPoolingConnectionString()) with
        {
            MinimumPoolSize = 1,
            ConnectionIdleTimeout = TimeSpan.Zero,
        };
        try
        {
            var pool = DotRocksConnectionPool.GetPool(options);
            using var first = await pool.LeaseAsync(token).ConfigureAwait(true);
            using var second = await pool.LeaseAsync(token).ConfigureAwait(true);
            first.Return(reusable: true);
            second.Return(reusable: true);

            using var next = await pool.LeaseAsync(token).ConfigureAwait(true);
            Assert.True(first.PhysicalConnection.IsBroken);
            Assert.Same(second.PhysicalConnection, next.PhysicalConnection);
            Assert.Equal(0, pool.IdleCount);
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Fact]
    public async Task Eviction_WithOutstandingLease_DoesNotReapPool()
    {
        // The unit tests cover the dormant-pool reap path but cannot hold a real lease (that needs a
        // physical connection). This verifies the complementary reap/lease atomicity property
        // against a live server: an eviction cycle must not reap a pool that has an outstanding
        // lease, and the leased connection stays usable.
        IntegrationTestEnvironment.SkipUnlessEnabled();
        DotRocksConnection.ClearAllPools();
        try
        {
            string connectionString = BuildPoolingConnectionString();
            DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);

            using var connection = new DotRocksConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

            // The open connection holds exactly one lease, so the pool is not dormant.
            DotRocksConnectionPool pool = DotRocksConnectionPool.GetPool(options);
            Assert.Equal(1, pool.ActiveLeaseCount);

            // An eviction cycle must not reap a pool with an outstanding lease: GetPool returns the
            // same registered instance rather than a fresh one.
            pool.RunEvictionCycleForTests();
            Assert.Same(pool, DotRocksConnectionPool.GetPool(options));

            // The leased connection remains usable through the eviction.
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT 1";
                object? value = await command
                    .ExecuteScalarAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true);
                Assert.Equal(1L, Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }

            // Returning the connection drops the lease; the pool becomes eligible for reaping once
            // it also has no idle connections (the dormant path the unit tests cover).
            await connection.CloseAsync().ConfigureAwait(true);
            Assert.Equal(0, pool.ActiveLeaseCount);
        }
        finally
        {
            DotRocksConnection.ClearAllPools();
        }
    }

    private static string BuildPoolingConnectionString()
    {
        var builder = new DotRocksConnectionStringBuilder(
            IntegrationTestEnvironment.ConnectionString
        )
        {
            Pooling = true,
            MinimumPoolSize = 0,
            MaximumPoolSize = 2,
            ConnectionIdleTimeout = 300,
        };

        return builder.ConnectionString;
    }
}
