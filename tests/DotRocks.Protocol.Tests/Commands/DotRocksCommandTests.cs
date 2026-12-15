using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using DotRocks.Data;
using DotRocks.Protocol.Tests.TestInfrastructure;
using Xunit;

namespace DotRocks.Protocol.Tests.Commands;

public sealed class DotRocksCommandTests
{
    [Fact]
    public void Parameter_NullNamesReturnEmptyStringsThroughDbParameter()
    {
        DbParameter parameter = new DotRocksParameter
        {
            ParameterName = "name",
            SourceColumn = "column",
        };

        parameter.ParameterName = null;
        parameter.SourceColumn = null;

        Assert.Equal(string.Empty, parameter.ParameterName);
        Assert.Equal(string.Empty, parameter.SourceColumn);
    }

    [Fact]
    public void CommandText_NullClearsPreparedTemplate()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @value" };
        command.Parameters.Add(new DotRocksParameter { ParameterName = "value", Value = 1 });
        command.Prepare();

        command.CommandText = null;
        command.Parameters.Clear();
        command.Prepare();

        Assert.Equal(string.Empty, command.CommandText);
        Assert.Equal(30, command.CommandTimeout);
    }

    [Fact]
    public void CommandType_RejectsNonTextCommands()
    {
        using var command = new DotRocksCommand();

        Assert.Throws<NotSupportedException>(() =>
            command.CommandType = CommandType.StoredProcedure
        );
    }

    [Fact]
    public void CreateParameter_ReturnsDotRocksParameter()
    {
        using var command = new DotRocksCommand();

        Assert.IsType<DotRocksParameter>(command.CreateParameter());
    }

    [Fact]
    public void CommandAndBatchTimeout_RejectValuesAboveTimerLimit()
    {
        using var command = new DotRocksCommand { CommandTimeout = 4_294_967 };
        using var batch = new DotRocksBatch { Timeout = 4_294_967 };
        Assert.Throws<ArgumentOutOfRangeException>(() => command.CommandTimeout = 4_294_968);
        Assert.Throws<ArgumentOutOfRangeException>(() => batch.Timeout = 4_294_968);
        Assert.Equal(4_294_967, command.CommandTimeout);
        Assert.Equal(4_294_967, batch.Timeout);
    }

    [Fact]
    public void CommandTimeout_RejectsNegativeValues()
    {
        using var command = new DotRocksCommand();

        Assert.Throws<ArgumentOutOfRangeException>(() => command.CommandTimeout = -1);
    }

    [Fact]
    public void CommandTimeout_AllowsZeroForInfiniteTimeout()
    {
        using var command = new DotRocksCommand { CommandTimeout = 0 };

        Assert.Equal(0, command.CommandTimeout);
    }

    [Fact]
    public void Prepare_ValidatesTextCommandParameterShape()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @value" };
        command.Parameters.Add(new DotRocksParameter { ParameterName = "value", Value = 1 });

        command.Prepare();
    }

    [Fact]
    public void Prepare_RejectsAMissingParameterWhenOthersAreProvided()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT @id, @missing" };
        command.Parameters.Add(new DotRocksParameter { ParameterName = "id", Value = 1 });

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            command.Prepare
        );

        Assert.Contains("@missing", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The command text is a fixed literal and the server is the in-process fake."
    )]
    public async Task ParameterlessCommand_SendsSessionVariablesAsWrittenWithOrWithoutPrepare(
        bool prepare
    )
    {
        var received = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            received.SetResult(
                await FakeStarRocksServer.ReadCommandAndReplyOkAsync(stream).ConfigureAwait(true)
            );
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        using var command = connection.CreateCommand();
        command.CommandText = "SET @tenant = 7";
        if (prepare)
        {
            await command.PrepareAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        }

        await command
            .ExecuteNonQueryAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        // Prepare() must not change what the command means: with no parameter added, "@tenant"
        // is a StarRocks session variable on both paths.
        Assert.Equal(
            "SET @tenant = 7",
            await received
                .Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)
                .ConfigureAwait(true)
        );
    }

    [Fact]
    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The command text is a fixed literal and the server is the in-process fake."
    )]
    public async Task ParameterAddedAfterAPrepareWithoutParameters_BindsLikeAnUnpreparedCommand()
    {
        var received = new TaskCompletionSource<(string Prepared, string Unprepared)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var server = FakeStarRocksServer.Start(async stream =>
        {
            await FakeStarRocksServer.CompleteAuthenticationAsync(stream).ConfigureAwait(true);
            string receivedFromPrepared = await FakeStarRocksServer
                .ReadCommandAndReplyOkAsync(stream)
                .ConfigureAwait(true);
            string receivedFromUnprepared = await FakeStarRocksServer
                .ReadCommandAndReplyOkAsync(stream)
                .ConfigureAwait(true);
            received.SetResult((receivedFromPrepared, receivedFromUnprepared));
        });
        using var connection = new DotRocksConnection(server.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        using (var prepared = connection.CreateCommand())
        {
            prepared.CommandText = "SELECT @value";
            await prepared.PrepareAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            prepared.Parameters.Add(new DotRocksParameter { ParameterName = "value", Value = 1 });
            await prepared
                .ExecuteNonQueryAsync(TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
        }

        using (var unprepared = connection.CreateCommand())
        {
            unprepared.CommandText = "SELECT @value";
            unprepared.Parameters.Add(new DotRocksParameter { ParameterName = "value", Value = 1 });
            await unprepared
                .ExecuteNonQueryAsync(TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
        }

        var commands = await received
            .Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        Assert.Equal("SELECT 1", commands.Prepared);
        Assert.Equal(commands.Unprepared, commands.Prepared);
    }

    [Fact]
    public async Task PrepareAsync_WithPreCanceledToken_ThrowsOperationCanceled()
    {
        using var command = new DotRocksCommand { CommandText = "SELECT 1" };
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(true);

        await Assert
            .ThrowsAsync<OperationCanceledException>(async () =>
                await command.PrepareAsync(cancellation.Token).ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public async Task ExecuteScalarAsync_WithPreCanceledToken_ThrowsOperationCanceled()
    {
        using var command = new DotRocksCommand();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(true);

        await Assert
            .ThrowsAsync<OperationCanceledException>(async () =>
                await command.ExecuteScalarAsync(cancellation.Token).ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public void Cancel_WithoutActiveCommand_DoesNotThrow()
    {
        using var command = new DotRocksCommand();

        command.Cancel();
    }

    [Fact]
    public void ParameterMode_DefaultsToAuto()
    {
        using var command = new DotRocksCommand();

        Assert.Equal(DotRocksParameterMode.Auto, command.ParameterMode);
    }

    [Fact]
    public void TextProtocolMode_Prepare_ValidatesClientSide()
    {
        using var command = new DotRocksCommand
        {
            CommandText = "SELECT @value",
            ParameterMode = DotRocksParameterMode.TextProtocol,
        };
        command.Parameters.Add(new DotRocksParameter { ParameterName = "value", Value = 1 });

        command.Prepare();
    }

    [Fact]
    public void ServerPreparedMode_Prepare_DoesNotThrow()
    {
        // Server-side preparation happens at execution; Prepare() is a no-op for this mode.
        using var command = new DotRocksCommand
        {
            CommandText = "SELECT ?",
            ParameterMode = DotRocksParameterMode.ServerPrepared,
        };

        command.Prepare();
    }

    [Theory]
    [InlineData(ParameterDirection.Output)]
    [InlineData(ParameterDirection.InputOutput)]
    [InlineData(ParameterDirection.ReturnValue)]
    public async Task ServerPreparedMode_RejectsUnsupportedParameterDirectionsBeforeIo(
        ParameterDirection direction
    )
    {
        using var connection = new DotRocksConnection();
        using var command = new DotRocksCommand("SELECT ?", connection)
        {
            ParameterMode = DotRocksParameterMode.ServerPrepared,
        };
        command.Parameters.Add(new DotRocksParameter { Direction = direction, Value = 1 });

        Assert.Throws<NotSupportedException>(() => command.ExecuteScalar());
        await Assert
            .ThrowsAsync<NotSupportedException>(async () =>
                await command
                    .ExecuteScalarAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task ServerPreparedMode_ExecuteScalarAsync_RequiresConnection()
    {
        using var command = new DotRocksCommand
        {
            CommandText = "SELECT 1",
            ParameterMode = DotRocksParameterMode.ServerPrepared,
        };

        // Without a live connection the mode cannot execute; behavior is verified end-to-end by the
        // ServerPrepared integration test against a real StarRocks server.
        await Assert
            .ThrowsAsync<InvalidOperationException>(async () =>
                await command
                    .ExecuteScalarAsync(TestContext.Current.CancellationToken)
                    .ConfigureAwait(true)
            )
            .ConfigureAwait(true);
    }

    [Fact]
    public void UnsupportedFeatureException_IsDotRocksException() =>
        Assert.IsAssignableFrom<DotRocksException>(new DotRocksUnsupportedFeatureException());

    [Fact]
    public void Transaction_AssignmentSetsConnectionWhenMissing()
    {
        using var connection = new DotRocksConnection();
        using var transaction = new DotRocksTransaction(connection, IsolationLevel.ReadCommitted);
        using var command = new DotRocksCommand();

        command.Transaction = transaction;

        Assert.Same(connection, command.Connection);
        Assert.Same(transaction, command.Transaction);
    }

    [Fact]
    public void Transaction_AssignmentRejectsForeignConnection()
    {
        using var commandConnection = new DotRocksConnection();
        using var transactionConnection = new DotRocksConnection();
        using var transaction = new DotRocksTransaction(
            transactionConnection,
            IsolationLevel.ReadCommitted
        );
        using var command = new DotRocksCommand { Connection = commandConnection };

        Assert.Throws<InvalidOperationException>(() => command.Transaction = transaction);
    }

    [Fact]
    public void Transaction_AssignmentRejectsCompletedTransaction()
    {
        using var connection = new DotRocksConnection();
        using var transaction = new DotRocksTransaction(connection, IsolationLevel.ReadCommitted);
        transaction.MarkCompletedBecauseConnectionClosed();
        using var command = new DotRocksCommand { Connection = connection };

        Assert.Throws<InvalidOperationException>(() => command.Transaction = transaction);
    }
}
