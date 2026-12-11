using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using DotRocks.Data;
using DotRocks.Data.Pooling;
using DotRocks.Data.Protocol.Framing;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.Pooling;

public sealed class DotRocksConnectionCloseRaceTests
{
    [Fact]
    public async Task StaleOperation_CannotAbortOrReleaseTheNextLease()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var server = FakeStarRocksServer.Start(
            HoldConnectionOpenAsync,
            HoldConnectionOpenAsync
        );
        using var connection = new DotRocksConnection(server.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var original = connection.BeginOperation(null);
        await connection.CloseAsync().ConfigureAwait(true);
        await connection.OpenAsync(token).ConfigureAwait(true);
        using var current = connection.BeginOperation(null);
        original.Abort();
        original.Dispose();
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
        Assert.False(current.Physical.IsBroken);
        Assert.Throws<InvalidOperationException>(() => connection.BeginOperation(null));
    }

    [Theory]
    [InlineData("async")]
    [InlineData("sync")]
    [InlineData("prepare")]
    [InlineData("batch")]
    public async Task CloseDuringDispatch_RetiresBusySocket(string mode)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = FakeStarRocksServer.Start(
            async stream =>
            {
                await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
                var packets = new PacketReader(stream);
                _ = await packets.ReadPayloadAsync(token).ConfigureAwait(true);
                received.SetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(true);
            },
            HoldConnectionOpenAsync
        );
        string cs = server.ConnectionString + ";Pooling=true;Maximum Pool Size=1";
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(cs);
        using var connection = new DotRocksConnection(cs);
        try
        {
            await connection.OpenAsync(token).ConfigureAwait(true);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            if (mode == "prepare")
            {
                command.ParameterMode = DotRocksParameterMode.ServerPrepared;
            }
            using var batch = connection.CreateBatch();
            batch.BatchCommands.Add(new DotRocksBatchCommand { CommandText = "SELECT 1" });
            Task pending = mode switch
            {
                "sync" => Task.Run(command.ExecuteScalar, token),
                "batch" => batch.ExecuteNonQueryAsync(token),
                _ => command.ExecuteScalarAsync(token),
            };
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(true);
            using var other = connection.CreateCommand();
            other.CommandText = "SELECT 2";
            await Assert
                .ThrowsAsync<InvalidOperationException>(() =>
                    other.ExecuteScalarAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token)
                )
                .ConfigureAwait(true);
            await connection.CloseAsync().ConfigureAwait(true);
            Assert.Equal(0, DotRocksConnectionPool.GetPool(options).IdleCount);
            release.TrySetResult();
            await connection.OpenAsync(token).ConfigureAwait(true);
            await Assert
                .ThrowsAnyAsync<DotRocksException>(() =>
                    pending.WaitAsync(TimeSpan.FromSeconds(5), token)
                )
                .ConfigureAwait(true);
            Assert.Equal(System.Data.ConnectionState.Open, connection.State);
            Assert.Equal(2, server.ConnectionCount);
        }
        finally
        {
            release.TrySetResult();
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedReader_WithInfiniteCommandTimeout_HasBoundedDrain(bool asynchronous)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            await FakeStarRocksServer
                .ReadCommandAndStallMidResultSetAsync(stream, release.Task, "1")
                .ConfigureAwait(true);
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        try
        {
            await connection.OpenAsync(token).ConfigureAwait(true);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT stalled";
            command.CommandTimeout = 0;
            var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(true);
            Assert.True(await reader.ReadAsync(token).ConfigureAwait(true));
            Task dispose = asynchronous
                ? reader.DisposeAsync().AsTask()
                : Task.Run(reader.Dispose, token);
            await dispose.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(true);
            Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReopenAfterCancellation_ReusesSubsequentCleanLease(bool pooling)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = FakeStarRocksServer.Start(
            async stream =>
            {
                await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
                await FakeStarRocksServer
                    .ReadCommandAndStallMidResultSetAsync(stream, release.Task, "1")
                    .ConfigureAwait(true);
            },
            ServeCleanLeaseAsync,
            HoldConnectionOpenAsync
        );
        string connectionString =
            server.ConnectionString + $";Pooling={pooling};Maximum Pool Size=1";
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);
        try
        {
            using var connection = new DotRocksConnection(connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(true);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT value FROM stalled";
                command.CommandTimeout = 0;
                using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(true);
                Assert.True(await reader.ReadAsync(ct).ConfigureAwait(true));
                Task<bool> stalledRead = reader.ReadAsync(ct);
                command.Cancel();
                await Assert
                    .ThrowsAnyAsync<OperationCanceledException>(() => stalledRead)
                    .ConfigureAwait(true);
            }
            release.TrySetResult();

            await connection.OpenAsync(ct).ConfigureAwait(true);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT 1";
                Assert.Equal("1", await command.ExecuteScalarAsync(ct).ConfigureAwait(true));
            }
            await connection.CloseAsync().ConfigureAwait(true);
            if (pooling)
            {
                Assert.Equal(1, DotRocksConnectionPool.GetPool(options).IdleCount);
            }
            await connection.OpenAsync(ct).ConfigureAwait(true);
            await connection.CloseAsync().ConfigureAwait(true);
            Assert.Equal(pooling ? 2 : 3, server.ConnectionCount);
        }
        finally
        {
            release.TrySetResult();
            DotRocksConnectionPool.Clear(options);
        }
    }

    private static async Task ServeCleanLeaseAsync(NetworkStream stream)
    {
        await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
        await FakeStarRocksServer
            .ReadCommandAndReplyResultSetAsync(stream, "1")
            .ConfigureAwait(true);
        // Keep the socket alive so liveness polling cannot mask the regression.
        var buffer = new byte[1];
        Assert.Equal(
            0,
            await stream
                .ReadAsync(buffer, TestContext.Current.CancellationToken)
                .ConfigureAwait(true)
        );
    }

    [Fact]
    public async Task CloseAndAbort_ConcurrentCalls_ReturnThePoolLeaseOnce()
    {
        const int iterations = 24;
        using var server = FakeStarRocksServer.Start(
            Enumerable
                .Repeat<Func<NetworkStream, Task>>(HoldConnectionOpenAsync, iterations)
                .ToArray()
        );
        string connectionString = server.ConnectionString + ";Pooling=true;Maximum Pool Size=1";
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);
        try
        {
            for (int iteration = 0; iteration < iterations; iteration++)
            {
                using var connection = new DotRocksConnection(connectionString);
                await connection
                    .OpenAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true);
                using var started = new Barrier(2);
                CancellationToken cancellationToken = TestContext.Current.CancellationToken;
                await Task.WhenAll(
                        Task.Run(
                            () =>
                            {
                                started.SignalAndWait(cancellationToken);
                                connection.Close();
                            },
                            cancellationToken
                        ),
                        Task.Run(
                            () =>
                            {
                                started.SignalAndWait(cancellationToken);
                                connection.Abort();
                            },
                            cancellationToken
                        )
                    )
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(true);

                DotRocksConnectionPool pool = DotRocksConnectionPool.GetPool(options);
                Assert.Equal(0, pool.ActiveLeaseCount);
                Assert.InRange(pool.IdleCount, 0, 1);
            }
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Fact]
    public async Task CancelDuringStalledRead_DoesNotDoubleReturnThePoolLease()
    {
        const int iterations = 4;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            CancellationToken cancellationToken = TestContext.Current.CancellationToken;
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            using var server = FakeStarRocksServer.Start(async stream =>
            {
                await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
                await FakeStarRocksServer
                    .ReadCommandAndStallMidResultSetAsync(stream, release.Task, "1")
                    .ConfigureAwait(true);
            });
            string connectionString = server.ConnectionString + ";Pooling=true;Maximum Pool Size=1";
            DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);
            try
            {
                using var connection = new DotRocksConnection(connectionString);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(true);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT value FROM stalled";
                command.CommandTimeout = 0;
                using var reader = await command
                    .ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(true);
                Assert.True(await reader.ReadAsync(cancellationToken).ConfigureAwait(true));

                Task<bool> stalledRead = reader.ReadAsync(cancellationToken);
                command.Cancel();
                await Assert
                    .ThrowsAnyAsync<OperationCanceledException>(() => stalledRead)
                    .ConfigureAwait(true);

                DotRocksConnectionPool pool = DotRocksConnectionPool.GetPool(options);
                Assert.Equal(0, pool.ActiveLeaseCount);
            }
            finally
            {
                release.TrySetResult();
                DotRocksConnectionPool.Clear(options);
            }
        }
    }

    [Fact]
    [SuppressMessage(
        "Reliability",
        "CA2025:Do not pass IDisposables into unawaited tasks",
        Justification = "Both open attempts are awaited before the connection leaves its using scope."
    )]
    public async Task ConcurrentOpens_TakeASingleLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A second accepted connection would fail the test: there is no handler for it.
        using var server = FakeStarRocksServer.Start(HoldConnectionOpenAsync);
        string connectionString = server.ConnectionString + ";Pooling=true;Maximum Pool Size=1";
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);
        try
        {
            using var connection = new DotRocksConnection(connectionString);
            using var started = new Barrier(2);
            Task<bool>[] attempts =
            [
                Task.Run(
                    () =>
                    {
                        started.SignalAndWait(ct);
                        return TryOpenAsync(connection, ct);
                    },
                    ct
                ),
                Task.Run(
                    () =>
                    {
                        started.SignalAndWait(ct);
                        return TryOpenAsync(connection, ct);
                    },
                    ct
                ),
            ];

            bool[] opened = await Task.WhenAll(attempts).WaitAsync(ct).ConfigureAwait(true);

            Assert.Single(opened, succeeded => succeeded);
            Assert.Equal(System.Data.ConnectionState.Open, connection.State);
            Assert.Equal(1, DotRocksConnectionPool.GetPool(options).ActiveLeaseCount);
            Assert.Equal(1, server.ConnectionCount);
        }
        finally
        {
            DotRocksConnectionPool.Clear(options);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseDuringOpen_ReturnsTheLateLeaseAndStaysClosed(bool pooling)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = FakeStarRocksServer.Start(
            async stream =>
            {
                accepted.TrySetResult();
                // Hold the handshake until the caller has closed the connection.
                await release.Task.WaitAsync(ct).ConfigureAwait(true);
                await HoldConnectionOpenAsync(stream).ConfigureAwait(true);
                closed.TrySetResult();
            },
            HoldConnectionOpenAsync
        );
        string connectionString =
            server.ConnectionString + $";Pooling={pooling};Maximum Pool Size=1";
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);
        try
        {
            using var connection = new DotRocksConnection(connectionString);
            Task open = connection.OpenAsync(ct);
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(true);

            await connection.CloseAsync().ConfigureAwait(true);
            Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
            release.TrySetResult();
            await open.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(true);

            // The lease arrived after Close had nothing to return, so it went straight back.
            Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
            Assert.Empty(connection.ServerVersion);

            // A later open reuses that lease instead of leaking it and opening a second socket.
            await connection.OpenAsync(ct).ConfigureAwait(true);
            Assert.Equal(System.Data.ConnectionState.Open, connection.State);
            await connection.CloseAsync().ConfigureAwait(true);
            Assert.Equal(pooling ? 1 : 2, server.ConnectionCount);
            if (pooling)
            {
                DotRocksConnectionPool pool = DotRocksConnectionPool.GetPool(options);
                Assert.Equal(0, pool.ActiveLeaseCount);
                Assert.Equal(1, pool.IdleCount);
            }
        }
        finally
        {
            release.TrySetResult();
            DotRocksConnectionPool.Clear(options);
        }

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SupersededOpenFailsAfterTheLaterOpenCompleted_LeavesTheConnectionOpen(
        bool pooling
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = FakeStarRocksServer.Start(
            _ =>
            {
                // Returning closes the socket, which fails the first attempt of the open.
                dropped.TrySetResult();
                return Task.CompletedTask;
            },
            HoldConnectionOpenAsync
        );
        string connectionString = server.ConnectionString + $";Pooling={pooling}" + DelayedRetry;
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);
        using var supersededCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        DotRocksConnection connection = new(connectionString);
        await using (connection.ConfigureAwait(true))
        {
            Task superseded = Task.CompletedTask;
            try
            {
                superseded = connection.OpenAsync(supersededCancellation.Token);
                await dropped.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(true);
                await connection.CloseAsync().ConfigureAwait(true);

                await connection.OpenAsync(ct).ConfigureAwait(true);
                Assert.Equal(System.Data.ConnectionState.Open, connection.State);

                await supersededCancellation.CancelAsync().ConfigureAwait(true);
                // The superseded open reports the failure to its own caller.
                Assert.NotNull(await Record.ExceptionAsync(() => superseded).ConfigureAwait(true));

                // The failed open never held a lease, so it must not return the one the later
                // open took.
                Assert.Equal(System.Data.ConnectionState.Open, connection.State);
                Assert.NotEmpty(connection.ServerVersion);
                if (pooling)
                {
                    Assert.Equal(1, DotRocksConnectionPool.GetPool(options).ActiveLeaseCount);
                }

                await connection.CloseAsync().ConfigureAwait(true);
                if (pooling)
                {
                    DotRocksConnectionPool pool = DotRocksConnectionPool.GetPool(options);
                    Assert.Equal(0, pool.ActiveLeaseCount);
                    Assert.Equal(1, pool.IdleCount);
                }

                Assert.Equal(2, server.ConnectionCount);
            }
            finally
            {
                await supersededCancellation.CancelAsync().ConfigureAwait(true);
                await WaitOutAsync(superseded).ConfigureAwait(true);
                DotRocksConnectionPool.Clear(options);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SupersededOpenFailsWhileTheLaterOpenConnects_LeavesItConnecting(bool pooling)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = FakeStarRocksServer.Start(
            _ =>
            {
                dropped.TrySetResult();
                return Task.CompletedTask;
            },
            async stream =>
            {
                accepted.TrySetResult();
                // Hold the handshake until the superseded open has failed.
                await release.Task.WaitAsync(ct).ConfigureAwait(true);
                await HoldConnectionOpenAsync(stream).ConfigureAwait(true);
            }
        );
        string connectionString = server.ConnectionString + $";Pooling={pooling}" + DelayedRetry;
        DotRocksConnectionOptions options = DotRocksConnectionOptions.Parse(connectionString);
        using var supersededCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        DotRocksConnection connection = new(connectionString);
        await using (connection.ConfigureAwait(true))
        {
            Task superseded = Task.CompletedTask;
            Task later = Task.CompletedTask;
            try
            {
                superseded = connection.OpenAsync(supersededCancellation.Token);
                await dropped.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(true);
                await connection.CloseAsync().ConfigureAwait(true);
                later = connection.OpenAsync(ct);
                await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(true);

                await supersededCancellation.CancelAsync().ConfigureAwait(true);
                // The superseded open reports the failure to its own caller.
                Assert.NotNull(await Record.ExceptionAsync(() => superseded).ConfigureAwait(true));

                // The later open still holds its own claim and keeps connecting.
                Assert.Equal(System.Data.ConnectionState.Connecting, connection.State);

                release.TrySetResult();
                await later.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(true);
                Assert.Equal(System.Data.ConnectionState.Open, connection.State);
                Assert.NotEmpty(connection.ServerVersion);
                if (pooling)
                {
                    Assert.Equal(1, DotRocksConnectionPool.GetPool(options).ActiveLeaseCount);
                }

                await connection.CloseAsync().ConfigureAwait(true);
                if (pooling)
                {
                    DotRocksConnectionPool pool = DotRocksConnectionPool.GetPool(options);
                    Assert.Equal(0, pool.ActiveLeaseCount);
                    Assert.Equal(1, pool.IdleCount);
                }

                Assert.Equal(2, server.ConnectionCount);
            }
            finally
            {
                release.TrySetResult();
                await supersededCancellation.CancelAsync().ConfigureAwait(true);
                await WaitOutAsync(superseded).ConfigureAwait(true);
                await WaitOutAsync(later).ConfigureAwait(true);
                DotRocksConnectionPool.Clear(options);
            }
        }
    }

    // A dropped first attempt is retried after the retry delay, which keeps that open in flight
    // without a lease until the test cancels it.
    private const string DelayedRetry =
        ";Maximum Pool Size=2;Connection Retries=1;Connection Retry Delay=60000";

    // Lets an open the test is no longer interested in finish before teardown, whichever way it
    // ends.
    private static async Task WaitOutAsync(Task open) =>
        _ = await Record
            .ExceptionAsync(() => open.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            .ConfigureAwait(true);

    private static async Task<bool> TryOpenAsync(
        DotRocksConnection connection,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(true);
            return true;
        }
        catch (InvalidOperationException)
        {
            // The other open claimed the Closed -> Connecting transition first.
            return false;
        }
    }

    private static async Task HoldConnectionOpenAsync(NetworkStream stream)
    {
        await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
        var buffer = new byte[1];
        try
        {
            while (await stream.ReadAsync(buffer).ConfigureAwait(true) > 0) { }
        }
        catch (IOException)
        {
            // The client closed or the pool discarded the socket.
        }
        catch (ObjectDisposedException)
        {
            // Server teardown disposed the accepted stream.
        }
    }
}
