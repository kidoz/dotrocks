using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using DotRocks.Data.Diagnostics;
using DotRocks.Data.Protocol.Commands;
using DotRocks.Data.Protocol.Results;

namespace DotRocks.Data;

/// <summary>
/// Represents a SQL command executed against StarRocks.
/// </summary>
public sealed class DotRocksCommand : DbCommand
{
    private readonly ActiveOperationGate _activeOperationGate = new();
    private readonly DotRocksParameterCollection _parameters = new();
    private DotRocksConnection? _connection;
    private DbTransaction? _transaction;
    private PreparedCommandText? _preparedCommand;
    private DotRocksParameterMode _parameterMode = DotRocksParameterMode.Auto;

    /// <summary>
    /// Initializes a new instance of the <see cref="DotRocksCommand"/> class.
    /// </summary>
    public DotRocksCommand() { }

    /// <summary>
    /// Initializes a new instance of the <see cref="DotRocksCommand"/> class.
    /// </summary>
    /// <param name="commandText">The SQL command text.</param>
    /// <param name="connection">The open DotRocks connection.</param>
    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "This constructor stores command text; execution and parameterization are validated separately."
    )]
    public DotRocksCommand(string commandText, DotRocksConnection connection)
    {
        CommandText = commandText;
        Connection = connection;
    }

    internal DotRocksCommand(DotRocksConnection connection)
    {
        Connection = connection;
    }

    /// <inheritdoc />
    [AllowNull]
    public override string CommandText
    {
        get;
        set
        {
            field = value ?? string.Empty;
            _preparedCommand = null;
        }
    } = string.Empty;

    /// <inheritdoc />
    public override int CommandTimeout
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(
                value,
                DotRocksConnectionOptions.MaximumTimerSeconds
            );
            field = value;
        }
    } = 30;

    /// <inheritdoc />
    public override CommandType CommandType
    {
        get => CommandType.Text;
        set
        {
            if (value != CommandType.Text)
            {
                throw new NotSupportedException("DotRocks supports only text commands.");
            }
        }
    }

    /// <summary>
    /// Gets or sets how parameters are bound and the command is executed. Defaults to
    /// <see cref="DotRocksParameterMode.Auto"/>. <see cref="DotRocksParameterMode.ServerPrepared"/>
    /// uses the StarRocks server-side prepared-statement protocol.
    /// </summary>
    public DotRocksParameterMode ParameterMode
    {
        get => _parameterMode;
        set => _parameterMode = value;
    }

    /// <inheritdoc />
    public override bool DesignTimeVisible { get; set; }

    /// <inheritdoc />
    public override UpdateRowSource UpdatedRowSource { get; set; }

    /// <inheritdoc />
    protected override DbConnection? DbConnection
    {
        get => _connection;
        set => _connection = (DotRocksConnection?)value;
    }

    /// <inheritdoc />
    protected override DbParameterCollection DbParameterCollection => _parameters;

    /// <inheritdoc />
    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set
        {
            if (value is null)
            {
                _transaction = null;
                return;
            }

            if (value is not DotRocksTransaction transaction)
            {
                throw new InvalidOperationException(
                    "DotRocksCommand accepts only DotRocksTransaction instances."
                );
            }

            transaction.EnsureActive();
            if (
                _connection is not null
                && !ReferenceEquals(_connection, transaction.DotRocksConnection)
            )
            {
                throw new InvalidOperationException(
                    "The command transaction does not belong to the command connection."
                );
            }

            _connection ??= transaction.DotRocksConnection;
            _transaction = transaction;
        }
    }

    /// <inheritdoc />
    public override void Cancel()
    {
        _activeOperationGate.TryCancelActiveOperation();
    }

    /// <inheritdoc />
    public override int ExecuteNonQuery()
    {
        using DbDataReader reader = ExecuteDbDataReader(CommandBehavior.Default);
        return reader.RecordsAffected;
    }

    /// <inheritdoc />
    public override object? ExecuteScalar()
    {
        using DbDataReader reader = ExecuteReaderCore(
            CommandBehavior.SingleResult | CommandBehavior.SingleRow,
            includeColumnNames: false
        );
        if (!reader.Read())
        {
            return null;
        }

        object? value = reader.FieldCount == 0 ? null : reader.GetValue(0);
        return value;
    }

    /// <inheritdoc />
    public override void Prepare()
    {
        EnsureTextCommand();
        if (_parameterMode == DotRocksParameterMode.ServerPrepared)
        {
            // Server-side preparation happens at execution against the live connection.
            return;
        }

        _preparedCommand = CommandTextParameterBinder.Prepare(CommandText, _parameters);
    }

    /// <inheritdoc />
    public override Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Prepare();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        DbDataReader reader = await ExecuteDbDataReaderAsync(
                CommandBehavior.Default,
                cancellationToken
            )
            .ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            return reader.RecordsAffected;
        }
    }

    /// <inheritdoc />
    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        DbDataReader reader = await ExecuteReaderCoreAsync(
                CommandBehavior.SingleResult | CommandBehavior.SingleRow,
                includeColumnNames: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            object? value = reader.FieldCount == 0 ? null : reader.GetValue(0);
            return value;
        }
    }

    /// <inheritdoc />
    protected override DbParameter CreateDbParameter() => new DotRocksParameter();

    /// <inheritdoc />
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
        ExecuteReaderCore(behavior, includeColumnNames: true);

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of the operation scope transfers to the returned reader when a result set is produced, so the reader disposes it; the finally block disposes it on every other path."
    )]
    private DotRocksDataReader ExecuteReaderCore(CommandBehavior behavior, bool includeColumnNames)
    {
        if (_connection is null)
        {
            throw new InvalidOperationException("Command requires a DotRocksConnection.");
        }

        _connection.ValidateCommandTransaction((DotRocksTransaction?)_transaction);
        bool serverPrepared = _parameterMode == DotRocksParameterMode.ServerPrepared;
        string commandText = serverPrepared ? ServerPreparedCommandText() : BindCommandText();
        var scope = new ActiveOperationScope(
            _activeOperationGate,
            CommandTimeout,
            "Concurrent execution of the same DotRocksCommand is not supported.",
            CancellationToken.None
        );
        bool readerOwnsScope = false;
        using Activity? activity = DotRocksTelemetry.ActivitySource.StartActivity(
            "dotrocks.command.execute",
            ActivityKind.Client
        );
        DotRocksTelemetryTags.TagCommandStart(activity, commandText);
        long startTimestamp = Stopwatch.GetTimestamp();
        bool succeeded = false;
        string? errorType = null;
        string? statusCode = null;
        try
        {
            object?[]? preparedValues = serverPrepared ? ExtractServerPreparedValues() : null;
            using var operation = _connection.BeginOperation((DotRocksTransaction?)_transaction);
            using CancellationTokenRegistration cancellationRegistration = scope.Token.Register(
                static state => ((DotRocksConnection.Operation)state!).Abort(),
                operation
            );
            StreamingQueryResult result = preparedValues is not null
                ? operation.Physical.ExecuteCached(commandText, preparedValues, includeColumnNames)
                : operation.Physical.ExecuteQueryStreaming(commandText, includeColumnNames);
            var reader = new DotRocksDataReader(result, _connection, behavior);
            if (result.HasResultSet)
            {
                operation.PublishReader(reader, scope);
                readerOwnsScope = true;
            }

            succeeded = true;
            return reader;
        }
        catch (Exception ex) when (scope.IsTimeout)
        {
            errorType = DotRocksTelemetryTags.ErrorTimeout;
            throw CreateCommandTimeoutException(ex);
        }
        catch (Exception ex) when (scope.IsCanceledByCancelMethod)
        {
            errorType = DotRocksTelemetryTags.ErrorCanceled;
            throw new OperationCanceledException(
                "The DotRocks command was canceled.",
                ex,
                scope.OperationToken
            );
        }
        catch (DotRocksException ex)
        {
            (errorType, statusCode) = DotRocksTelemetryTags.Classify(ex);
            throw;
        }
        catch (Exception ex)
        {
            (errorType, statusCode) = DotRocksTelemetryTags.Classify(ex);
            throw;
        }
        finally
        {
            if (!readerOwnsScope)
            {
                scope.Dispose();
            }

            RecordCommandCompletion(
                activity,
                startTimestamp,
                commandText,
                succeeded,
                errorType,
                statusCode
            );
        }
    }

    /// <inheritdoc />
    protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior,
        CancellationToken cancellationToken
    ) => ExecuteReaderCoreAsync(behavior, includeColumnNames: true, cancellationToken).AsTask();

    // Only the public reader contract needs a Task. Scalar execution awaits the
    // internal operation once and never exposes its reader or column names.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership of the operation scope transfers to the returned reader when a result set is produced, so the reader disposes it; the finally block disposes it on every other path."
    )]
    private async ValueTask<DbDataReader> ExecuteReaderCoreAsync(
        CommandBehavior behavior,
        bool includeColumnNames,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_connection is null)
        {
            throw new InvalidOperationException("Command requires a DotRocksConnection.");
        }

        _connection.ValidateCommandTransaction((DotRocksTransaction?)_transaction);
        bool serverPrepared = _parameterMode == DotRocksParameterMode.ServerPrepared;

        // Server-prepared statements use positional `?` placeholders, so the raw command text is
        // sent to COM_STMT_PREPARE and values are bound positionally. The text path tokenizes
        // named `@` parameters and inlines safely-formatted literals.
        string commandText = serverPrepared ? ServerPreparedCommandText() : BindCommandText();
        var scope = new ActiveOperationScope(
            _activeOperationGate,
            CommandTimeout,
            "Concurrent execution of the same DotRocksCommand is not supported.",
            cancellationToken
        );
        bool readerOwnsScope = false;

        using Activity? activity = DotRocksTelemetry.ActivitySource.StartActivity(
            "dotrocks.command.execute",
            ActivityKind.Client
        );
        DotRocksTelemetryTags.TagCommandStart(activity, commandText);
        long startTimestamp = Stopwatch.GetTimestamp();
        bool succeeded = false;
        string? errorType = null;
        string? statusCode = null;
        try
        {
            object?[]? preparedValues = serverPrepared ? ExtractServerPreparedValues() : null;
            using var operation = _connection.BeginOperation((DotRocksTransaction?)_transaction);
            StreamingQueryResult result;
            if (preparedValues is not null)
            {
                result = await operation
                    .Physical.ExecuteCachedAsync(
                        commandText,
                        preparedValues,
                        includeColumnNames,
                        scope.Token
                    )
                    .ConfigureAwait(false);
            }
            else
            {
                result = await operation
                    .Physical.ExecuteQueryStreamingAsync(
                        commandText,
                        includeColumnNames,
                        scope.Token
                    )
                    .ConfigureAwait(false);
            }

            var reader = new DotRocksDataReader(result, _connection, behavior);

            if (result.HasResultSet)
            {
                operation.PublishReader(reader, scope);
                readerOwnsScope = true;
            }

            succeeded = true;
            return reader;
        }
        catch (OperationCanceledException ex) when (scope.IsTimeout)
        {
            errorType = DotRocksTelemetryTags.ErrorTimeout;
            throw CreateCommandTimeoutException(ex);
        }
        catch (DotRocksException ex) when (scope.IsTimeout)
        {
            errorType = DotRocksTelemetryTags.ErrorTimeout;
            throw CreateCommandTimeoutException(ex);
        }
        catch (OperationCanceledException ex) when (scope.IsCanceledByCancelMethod)
        {
            errorType = DotRocksTelemetryTags.ErrorCanceled;
            throw new OperationCanceledException(
                "The DotRocks command was canceled.",
                ex,
                scope.OperationToken
            );
        }
        catch (DotRocksException ex) when (scope.IsCanceledByCancelMethod)
        {
            errorType = DotRocksTelemetryTags.ErrorCanceled;
            throw new OperationCanceledException(
                "The DotRocks command was canceled.",
                ex,
                scope.OperationToken
            );
        }
        catch (OperationCanceledException)
        {
            errorType = DotRocksTelemetryTags.ErrorCanceled;
            throw;
        }
        catch (DotRocksException ex)
        {
            (errorType, statusCode) = DotRocksTelemetryTags.Classify(ex);
            throw;
        }
        catch (Exception ex)
        {
            (errorType, statusCode) = DotRocksTelemetryTags.Classify(ex);
            throw;
        }
        finally
        {
            if (!readerOwnsScope)
            {
                scope.Dispose();
            }

            RecordCommandCompletion(
                activity,
                startTimestamp,
                commandText,
                succeeded,
                errorType,
                statusCode
            );
        }
    }

    private static void RecordCommandCompletion(
        Activity? activity,
        long startTimestamp,
        string commandText,
        bool succeeded,
        string? errorType,
        string? statusCode
    )
    {
        if (succeeded)
        {
            activity?.SetStatus(ActivityStatusCode.Ok);
        }
        else
        {
            DotRocksTelemetryTags.TagError(activity, errorType ?? "OTHER", statusCode);
        }

        var tags = new TagList
        {
            { "outcome", DotRocksTelemetryTags.OutcomeFor(succeeded, errorType) },
            { "operation", DotRocksTelemetryTags.ClassifyOperation(commandText) },
        };
        DotRocksTelemetry.CommandDuration.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            tags
        );
        DotRocksTelemetry.CommandsExecuted.Add(1, tags);
    }

    internal static DotRocksException CreateCommandTimeoutException(Exception innerException) =>
        new(
            "The DotRocks command timed out.",
            serverErrorCode: null,
            sqlState: null,
            isTransient: true,
            connectionId: null,
            innerException
        );

    private string BindCommandText()
    {
        // A prepared command whose text still matches binds from the cached tokenized template,
        // avoiding a re-scan of the command text on every execution.
        if (
            _preparedCommand is not null
            && string.Equals(_preparedCommand.CommandText, CommandText, StringComparison.Ordinal)
            // A template made without parameters treats "@name" as text. Once parameters are
            // supplied it must be lexed again, so "@name" is a placeholder exactly as it is for a
            // command that was never prepared.
            && (_preparedCommand.HasPlaceholders || _parameters.Count == 0)
        )
        {
            return CommandTextParameterBinder.BindPrepared(_preparedCommand, _parameters);
        }

        _preparedCommand = null;
        return CommandTextParameterBinder.Bind(CommandText, _parameters);
    }

    // Server-prepared text bypasses the named-parameter binder, so the one-statement rule has to
    // be applied to it here as well.
    private string ServerPreparedCommandText()
    {
        CommandTextParameterBinder.EnsureSingleStatement(CommandText);
        return CommandText;
    }

    private void EnsureTextCommand()
    {
        if (CommandType != CommandType.Text)
        {
            throw new NotSupportedException("DotRocks supports only text commands.");
        }
    }

    // Positional parameter values for a server-prepared statement, in collection order.
    private object?[] ExtractServerPreparedValues()
    {
        object?[] values = new object?[_parameters.Count];
        for (int i = 0; i < _parameters.Count; i++)
        {
            DbParameter parameter = _parameters[i];
            if (parameter.Direction != ParameterDirection.Input)
            {
                throw new NotSupportedException(
                    "Only input parameters are supported for server-prepared commands."
                );
            }

            values[i] = parameter.Value;
        }

        return values;
    }
}
