using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using DotRocks.Data;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.Commands;

/// <summary>
/// StarRocks executes every ';'-separated statement of one COM_QUERY even though DotRocks never
/// negotiates CLIENT_MULTI_STATEMENTS, and DotRocks reads back exactly one result. These tests pin
/// both halves of the defense: multi-statement text is rejected before anything reaches the wire,
/// and a server response that still carries further results fails explicitly instead of leaving
/// unread packets for the next command to misread.
/// </summary>
public sealed class MultiStatementCommandTests
{
    [Fact]
    public void ExecuteNonQuery_RejectsMultipleStatementsBeforeDispatch()
    {
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            // The first packet to arrive must be the follow-up command: the rejected text is
            // never written to the socket.
            Assert.Equal(
                "SELECT 2",
                await FakeStarRocksServer.ReadCommandAndReplyOkAsync(stream).ConfigureAwait(true)
            );
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1; USE other";

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            command.ExecuteNonQuery()
        );

        Assert.Contains("Multi-statement", exception.Message, StringComparison.Ordinal);
        Assert.Equal(ConnectionState.Open, connection.State);

        // The rejection happened client-side, so the connection is untouched and still usable.
        command.CommandText = "SELECT 2";
        Assert.Equal(0, command.ExecuteNonQuery());
    }

    [Fact]
    public async Task ExecuteReaderAsync_RejectsMultipleStatementsBeforeDispatch()
    {
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            Assert.Equal(
                "SELECT 2",
                await FakeStarRocksServer.ReadCommandAndReplyOkAsync(stream).ConfigureAwait(true)
            );
        });
        CancellationToken ct = TestContext.Current.CancellationToken;
        DotRocksConnection connection = new(server.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(true);
        await using (connection.ConfigureAwait(true))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1; SET query_timeout = 1";

            NotSupportedException exception = await Assert
                .ThrowsAsync<NotSupportedException>(() => command.ExecuteReaderAsync(ct))
                .ConfigureAwait(true);

            Assert.Contains("Multi-statement", exception.Message, StringComparison.Ordinal);
            Assert.Equal(ConnectionState.Open, connection.State);

            command.CommandText = "SELECT 2";
            Assert.Equal(0, await command.ExecuteNonQueryAsync(ct).ConfigureAwait(true));
        }
    }

    [Fact]
    public void ServerPreparedCommand_RejectsMultipleStatementsBeforeDispatch()
    {
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            Assert.Equal(
                "SELECT 2",
                await FakeStarRocksServer.ReadCommandAndReplyOkAsync(stream).ConfigureAwait(true)
            );
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        // Server-prepared text bypasses the named-parameter binder, so it needs the same rule.
        command.ParameterMode = DotRocksParameterMode.ServerPrepared;
        command.CommandText = "SELECT 1; USE other";

        NotSupportedException exception = Assert.Throws<NotSupportedException>(() =>
            command.ExecuteNonQuery()
        );

        Assert.Contains("Multi-statement", exception.Message, StringComparison.Ordinal);

        command.ParameterMode = DotRocksParameterMode.Auto;
        command.CommandText = "SELECT 2";
        Assert.Equal(0, command.ExecuteNonQuery());
    }

    [Fact]
    public void TrailingTerminatorAndSemicolonsInLiterals_ReachTheServer()
    {
        const string insert = "INSERT INTO t (name) VALUES ('a;b');";
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            Assert.Equal(
                insert,
                await FakeStarRocksServer.ReadCommandAndReplyOkAsync(stream).ConfigureAwait(true)
            );
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = insert;

        Assert.Equal(0, command.ExecuteNonQuery());
    }

    [Fact]
    public void OkPacketWithMoreResults_FailsExplicitlyAndClosesTheConnection()
    {
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            _ = await FakeStarRocksServer
                .ReadCommandAndReplyOkWithMoreResultsAsync(stream)
                .ConfigureAwait(true);
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        // Single-statement text, so only the protocol defense is exercised: the server answers as
        // it would for multi-statement text whose first statement returns no rows.
        command.CommandText = "INSERT INTO t VALUES (1)";

        DotRocksException exception = Assert.ThrowsAny<DotRocksException>(() =>
            command.ExecuteNonQuery()
        );

        Assert.Contains("more than one result set", exception.Message, StringComparison.Ordinal);
        // The unread second result makes the wire unusable, so the connection must not survive.
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public void ResultSetTerminatorWithMoreResults_FailsExplicitlyAndClosesTheConnection()
    {
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            _ = await FakeStarRocksServer
                .ReadCommandAndReplyResultSetWithMoreResultsAsync(stream, "1")
                .ConfigureAwait(true);
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";

        DotRocksException exception = Assert.ThrowsAny<DotRocksException>(() =>
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                // Rows of the first statement read normally; the terminator carries the failure.
            }
        });

        Assert.Contains("more than one result set", exception.Message, StringComparison.Ordinal);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage(
        "Usage",
        "CA1849:Call async methods when in an async method",
        Justification = "The theory deliberately verifies synchronous and asynchronous disposal."
    )]
    public async Task ResultSetWithMoreResults_EarlyReaderDisposalClosesTheConnection(
        bool asynchronous
    )
    {
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            _ = await FakeStarRocksServer
                .ReadCommandAndReplyResultSetWithMoreResultsAsync(stream, "1", "2")
                .ConfigureAwait(true);
        });
        CancellationToken ct = TestContext.Current.CancellationToken;
        DotRocksConnection connection = new(server.ConnectionString);
        await using (connection.ConfigureAwait(true))
        {
            await connection.OpenAsync(ct).ConfigureAwait(true);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            DbDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(true);
            Assert.True(await reader.ReadAsync(ct).ConfigureAwait(true));

            if (asynchronous)
            {
                await reader.DisposeAsync().ConfigureAwait(true);
            }
            else
            {
                reader.Close();
            }

            // Draining encounters the non-final terminator. Its remaining response makes the wire
            // unusable even though the caller abandoned the reader instead of reading to the end.
            Assert.Equal(ConnectionState.Closed, connection.State);
        }
    }
}
