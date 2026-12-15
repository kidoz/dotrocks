using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using DotRocks.Data.Diagnostics;
using DotRocks.Data.Pooling;
using DotRocks.Data.Protocol.Commands;
using DotRocks.Data.Protocol.Results;

namespace DotRocks.Data;

/// <summary>
/// Represents a connection to a StarRocks FE query endpoint.
/// </summary>
public sealed class DotRocksConnection : DbConnection, ICloneable
{
    private DotRocksConnectionOptions _options;
    private DotRocksConnectionPoolLease? _lease;

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "The executing command, batch or transaction owns and disposes the reservation. Close retires its socket."
    )]
    private Operation? _operation;
    private DotRocksDataReader? _activeReader;

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "The active transaction is owned by the caller; the connection only tracks and completes it."
    )]
    private DotRocksTransaction? _activeTransaction;
    private string _serverVersion = string.Empty;

    // Serializes the lifecycle transitions so the state and the lease slot always change
    // together: an open publishes a lease only while it is still the current open, and a close
    // takes the lease in the same step that closes. Only field reads and assignments happen
    // under the gate, so it never waits on anything, and CloseCore stays safe to enter from
    // Cancel, a command timeout, or Dispose.
    private readonly Lock _lifecycleGate = new();

    // Both change only under _lifecycleGate; _state is volatile because State is read without it.
    // _openAttempt counts the opens that claimed Connecting, so an open that a close and a later
    // open superseded recognizes that the connection is no longer its own.
    private volatile ConnectionState _state;
    private int _openAttempt;

    /// <summary>
    /// Initializes a new instance of the <see cref="DotRocksConnection"/> class.
    /// </summary>
    public DotRocksConnection()
    {
        _options = DotRocksConnectionOptions.Default;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DotRocksConnection"/> class.
    /// </summary>
    /// <param name="connectionString">The connection string to use.</param>
    public DotRocksConnection(string connectionString)
        : this()
    {
        ConnectionString = connectionString;
    }

    // Used by DotRocksDataSource so credentialed options flow without a round trip through the
    // public ConnectionString property, which is redacted and would drop the password.
    internal DotRocksConnection(DotRocksConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// Creates a closed connection with the same configuration, including credentials.
    /// </summary>
    /// <returns>A new closed connection; no session or transaction state is copied.</returns>
    object ICloneable.Clone() => new DotRocksConnection(_options);

    /// <summary>
    /// Closes and removes all idle physical connections from all DotRocks connection pools.
    /// </summary>
    public static void ClearAllPools() => DotRocksConnectionPool.ClearAll();

    /// <summary>
    /// Closes and removes idle physical connections from the pool for the given connection's
    /// configuration. Connections currently in use are unaffected.
    /// </summary>
    /// <param name="connection">A connection identifying the pool to clear.</param>
    public static void ClearPool(DotRocksConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        DotRocksConnectionPool.Clear(connection._options);
    }

    /// <inheritdoc />
    [AllowNull]
    public override string ConnectionString
    {
        // Never return the password from the getter (ADO PersistSecurityInfo=false convention), so
        // logging or echoing ConnectionString cannot leak the secret.
        get => _options.ToRedactedConnectionString();
        set
        {
            if (_state != ConnectionState.Closed)
            {
                throw new InvalidOperationException(
                    "The connection string cannot be changed while the connection is open."
                );
            }

            _options = DotRocksConnectionOptions.Parse(value);
        }
    }

    /// <inheritdoc />
    public override string Database => _options.Database;

    /// <inheritdoc />
    public override string DataSource => _options.Server;

    /// <inheritdoc />
    public override string ServerVersion => _serverVersion;

    /// <inheritdoc />
    public override ConnectionState State => _state;

    /// <inheritdoc />
    protected override DbProviderFactory DbProviderFactory => DotRocksFactory.Instance;

    /// <inheritdoc />
    public override void ChangeDatabase(string databaseName) =>
        throw new NotSupportedException(
            "Changing the database on an open DotRocks connection is not supported yet."
        );

    /// <inheritdoc />
    public override void Close()
    {
        CloseCore(reusable: true);
    }

    /// <inheritdoc />
    public override Task CloseAsync()
    {
        Close();
        return Task.CompletedTask;
    }

    internal void Abort() => CloseCore(reusable: false);

    private void CloseCore(
        bool reusable,
        Operation? operation = null,
        DotRocksDataReader? reader = null,
        DotRocksTransaction? transaction = null
    )
    {
        DotRocksConnectionPoolLease? lease;
        DotRocksDataReader? activeReader;
        lock (_lifecycleGate)
        {
            // A cancellation or failure from an earlier use must never close a newer lease.
            if (
                (operation is not null && operation != _operation)
                || (reader is not null && reader != _activeReader)
                || (transaction is not null && transaction != _activeTransaction)
            )
            {
                return;
            }

            lease = _lease;
            activeReader = _activeReader;
            reusable &= _operation is null && activeReader is null && _activeTransaction is null;
            _activeTransaction?.MarkCompletedBecauseConnectionClosed();
            _activeTransaction = null;
            _activeReader = null;
            _operation = null;
            _lease = null;
            _serverVersion = string.Empty;
            _state = ConnectionState.Closed;
            _openAttempt++;
        }

        activeReader?.MarkCompletedBecauseConnectionClosed();
        lease?.Return(reusable);
    }

    /// <inheritdoc />
    public override void Open() =>
        OpenAsync(CancellationToken.None).ConfigureAwait(false).GetAwaiter().GetResult();

    /// <inheritdoc />
    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        int attempt;
        lock (_lifecycleGate)
        {
            if (_state != ConnectionState.Closed)
            {
                throw new InvalidOperationException("The connection is already open.");
            }

            _state = ConnectionState.Connecting;
            attempt = ++_openAttempt;
        }

        try
        {
            await OpenCoreAsync(attempt, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Include timer and diagnostic setup failures in the lifecycle recovery.
            lock (_lifecycleGate)
            {
                if (_openAttempt == attempt && _state == ConnectionState.Connecting)
                {
                    _state = ConnectionState.Closed;
                }
            }
            throw;
        }
    }

    private async Task OpenCoreAsync(int attempt, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.ConnectionTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token
        );

        using Activity? activity = DotRocksTelemetry.ActivitySource.StartActivity(
            "dotrocks.connection.open",
            ActivityKind.Client
        );
        DotRocksTelemetryTags.TagConnectionOpen(activity, _options);
        long startTimestamp = Stopwatch.GetTimestamp();
        bool recordingDuration = false;
        try
        {
            DotRocksConnectionPoolLease lease = await OpenLeaseWithRetryAsync(linked.Token)
                .ConfigureAwait(false);

            bool published;
            lock (_lifecycleGate)
            {
                // Close ran while the open was in flight if this is no longer the current open,
                // and a later open may have claimed the connection since. Either way the state
                // and the lease slot belong to that open, not to this one.
                published = _openAttempt == attempt;
                if (published)
                {
                    // The slot is free: a close empties it in the step that lets the next open
                    // claim the connection, and nothing else publishes while this open is current.
                    _lease = lease;
                    _serverVersion = lease.PhysicalConnection.ServerVersion;
                    _state = ConnectionState.Open;
                }
            }

            if (!published)
            {
                // The lease arrived after Close had nothing to return, so it goes straight back.
                lease.Return(reusable: true);
            }
            else
            {
                DotRocksTelemetry.ConnectionsOpened.Add(1);
            }

            recordingDuration = true;
            RecordConnectionOpenDuration(startTimestamp, "success");
            activity?.SetStatus(ActivityStatusCode.Ok);
        }
        catch (Exception ex)
        {
            // Never attach the raw exception message to the span; classify it instead. The
            // physical open has its own connection-timeout token, so an OCE can arrive before
            // this layer's timer fires; with a live caller token it is still an internal timeout.
            bool timedOut =
                !cancellationToken.IsCancellationRequested
                && (timeout.IsCancellationRequested || ex is OperationCanceledException);
            (string errorType, string? statusCode) = DotRocksTelemetryTags.Classify(ex);
            DotRocksTelemetryTags.TagError(
                activity,
                timedOut ? DotRocksTelemetryTags.ErrorTimeout : errorType,
                statusCode
            );

            // Release this open's own claim and nothing else. A close or a later open that took
            // over in the meantime owns the state and the lease slot, and this open must not
            // return the lease of that one.
            DotRocksConnectionPoolLease? unused;
            lock (_lifecycleGate)
            {
                unused = null;
                if (_openAttempt == attempt)
                {
                    unused = _lease;
                    _lease = null;
                    _serverVersion = string.Empty;
                    _state = ConnectionState.Closed;
                }
            }

            if (unused is not null)
            {
                unused.Return(reusable: false);
            }

            // A failing duration listener must not run again or prevent lease cleanup.
            if (!recordingDuration)
            {
                RecordConnectionOpenDuration(startTimestamp, timedOut ? "timeout" : "error");
            }

            if (timedOut && ex is OperationCanceledException)
            {
                // The internal timeout canceled the linked token, not the caller's. Report a
                // connect failure rather than caller cancellation so callers see a transient
                // open error and the retry policy can classify it.
                throw new DotRocksException(
                    "Could not connect to the StarRocks server within the connection timeout.",
                    serverErrorCode: null,
                    sqlState: null,
                    isTransient: true,
                    connectionId: null,
                    innerException: ex
                );
            }

            throw;
        }
    }

    private static void RecordConnectionOpenDuration(long startTimestamp, string outcome) =>
        DotRocksTelemetry.ConnectionOpenDuration.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            new TagList { { "outcome", outcome } }
        );

    private async ValueTask<DotRocksConnectionPoolLease> OpenLeaseWithRetryAsync(
        CancellationToken cancellationToken
    )
    {
        int maxAttempts = _options.MaxConnectionRetries + 1;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await OpenLeaseAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DotRocksException ex)
                when (ex.IsTransient
                    && attempt < maxAttempts
                    && !cancellationToken.IsCancellationRequested
                )
            {
                // Opening a connection is idempotent, so a transient failure is safe to retry.
                if (_options.ConnectionRetryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_options.ConnectionRetryDelay, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    /// <inheritdoc />
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        BeginDbTransactionAsync(isolationLevel, CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

    /// <inheritdoc />
    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    )
    {
        ValidateTransactionIsolationLevel(isolationLevel);
        DotRocksTransaction transaction;
        lock (_lifecycleGate)
        {
            if (_state != ConnectionState.Open || _lease is null)
            {
                throw new InvalidOperationException("The connection is not open.");
            }
            if (_activeTransaction is not null)
            {
                throw new InvalidOperationException(
                    "The DotRocks connection already has an active transaction."
                );
            }
            // Track START before dispatch so Close retires a session awaiting its reply.
            transaction = new DotRocksTransaction(this, isolationLevel);
            _activeTransaction = transaction;
        }
        try
        {
            await ExecuteTransactionCommandAsync(
                    TransactionControlCommand.Begin,
                    transaction,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            transaction.MarkCompleted();
            throw;
        }
    }

    /// <summary>
    /// Creates a <see cref="DotRocksCommand"/> associated with this connection.
    /// </summary>
    public new DotRocksCommand CreateCommand() => CreateDotRocksCommand();

    /// <inheritdoc />
    protected override DbCommand CreateDbCommand() => CreateDotRocksCommand();

    private DotRocksCommand CreateDotRocksCommand() => new(this);

    /// <summary>Returns the list of supported schema metadata collections.</summary>
    public override DataTable GetSchema() =>
        Metadata.DotRocksSchema.GetSchema(this, collectionName: null, restrictions: null);

    /// <summary>Returns the named schema metadata collection from StarRocks INFORMATION_SCHEMA.</summary>
    /// <param name="collectionName">The metadata collection name (for example "Tables" or "Columns").</param>
    public override DataTable GetSchema(string collectionName) =>
        Metadata.DotRocksSchema.GetSchema(this, collectionName, restrictions: null);

    /// <summary>Returns the named schema metadata collection filtered by the given restrictions.</summary>
    /// <param name="collectionName">The metadata collection name.</param>
    /// <param name="restrictionValues">Restriction values applied in the collection's documented order.</param>
    public override DataTable GetSchema(string collectionName, string?[] restrictionValues) =>
        Metadata.DotRocksSchema.GetSchema(this, collectionName, restrictionValues);

    /// <inheritdoc />
    public override bool CanCreateBatch => true;

    /// <inheritdoc />
    protected override DbBatch CreateDbBatch() => new DotRocksBatch(this);

    // Reserve the wire before the first write. A streaming command publishes its reader
    // before releasing this reservation, so Close cannot observe a gap between the two.
    internal Operation BeginOperation(DotRocksTransaction? transaction)
    {
        lock (_lifecycleGate)
        {
            if (_state != ConnectionState.Open || _lease is null)
            {
                throw new InvalidOperationException("The connection is not open.");
            }
            ValidateCommandTransaction(transaction);
            ValidateNoActiveReader();
            if (_operation is not null)
            {
                throw new InvalidOperationException(
                    "The DotRocks connection already has an active operation."
                );
            }
            return _operation = new Operation(this, _lease.PhysicalConnection);
        }
    }

    internal sealed class Operation(DotRocksConnection owner, DotRocksPhysicalConnection physical)
        : IDisposable
    {
        internal DotRocksPhysicalConnection Physical => physical;

        internal void Abort() => owner.CloseCore(reusable: false, operation: this);

        internal void PublishReader(DotRocksDataReader reader, ActiveOperationScope scope)
        {
            // Install cancellation before publication. A concurrent Close must either
            // find a fully initialized reader or leave cleanup to this operation.
            reader.AttachOperationScope(scope);
            lock (owner._lifecycleGate)
            {
                if (owner._operation == this && !scope.Token.IsCancellationRequested)
                {
                    owner.SetActiveReader(reader);
                    return;
                }
            }

            reader.MarkCompletedBecauseConnectionClosed();
            Abort();
            scope.Token.ThrowIfCancellationRequested();
            throw new DotRocksException("The connection closed during command execution.");
        }

        public void Dispose()
        {
            if (physical.IsBroken)
            {
                Abort();
                return;
            }
            lock (owner._lifecycleGate)
            {
                if (owner._operation == this)
                {
                    owner._operation = null;
                }
            }
        }
    }

    internal void SetActiveReader(DotRocksDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ValidateNoActiveReader();
        _activeReader = reader;
    }

    internal void CompleteActiveReader(DotRocksDataReader reader, bool reusable)
    {
        if (!reusable)
        {
            CloseCore(reusable: false, reader: reader);
            return;
        }
        lock (_lifecycleGate)
        {
            if (_activeReader == reader)
            {
                _activeReader = null;
            }
        }
    }

    internal async ValueTask ExecuteTransactionCommandAsync(
        TransactionControlCommand command,
        DotRocksTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.DotRocksConnection, this))
        {
            throw new InvalidOperationException(
                "The transaction does not belong to this DotRocks connection."
            );
        }

        using var operation = BeginOperation(transaction);
        _ = await operation
            .Physical.ExecuteTransactionControlAsync(command, cancellationToken)
            .ConfigureAwait(false);
    }

    internal void ClearActiveTransaction(DotRocksTransaction transaction)
    {
        lock (_lifecycleGate)
        {
            if (_activeTransaction == transaction)
            {
                _activeTransaction = null;
            }
        }
    }

    internal void AbortTransaction(DotRocksTransaction transaction) =>
        CloseCore(reusable: false, transaction: transaction);

    internal void RollbackTransactionForDispose(DotRocksTransaction transaction) =>
        RollbackTransactionForDisposeAsync(transaction)
            .AsTask()
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();

    internal async ValueTask RollbackTransactionForDisposeAsync(DotRocksTransaction transaction)
    {
        if (!ReferenceEquals(_activeTransaction, transaction))
        {
            return;
        }

        if (State != ConnectionState.Open || _lease is null)
        {
            // The physical connection is already gone; just detach the transaction.
            ClearActiveTransaction(transaction);
            return;
        }

        if (_operation is not null || _activeReader is { HasPendingResult: true })
        {
            // A rollback cannot be sent while a result is still streaming. Dispose must not throw,
            // and the session must not outlive its open transaction, so the connection is retired:
            // closing the session ends the transaction on the server.
            AbortTransaction(transaction);
            return;
        }

        try
        {
            await ExecuteTransactionCommandAsync(
                    TransactionControlCommand.Rollback,
                    transaction,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            ClearActiveTransaction(transaction);
        }
        catch (DotRocksException)
        {
            // The rollback itself failed (e.g. a broken connection). Discard the physical
            // connection rather than returning a connection with an undefined transaction state.
            AbortTransaction(transaction);
        }
        catch (InvalidOperationException)
        {
            // A concurrent close or command prevented rollback.
            AbortTransaction(transaction);
        }
    }

    internal void ValidateCommandTransaction(DotRocksTransaction? transaction)
    {
        if (transaction is not null)
        {
            transaction.EnsureActive();
            if (!ReferenceEquals(transaction.DotRocksConnection, this))
            {
                throw new InvalidOperationException(
                    "The command transaction does not belong to its DotRocks connection."
                );
            }
        }

        if (_activeTransaction is null)
        {
            return;
        }

        if (!ReferenceEquals(_activeTransaction, transaction))
        {
            throw new InvalidOperationException(
                "Commands executed while a transaction is active must reference that transaction."
            );
        }
    }

    internal void ValidateNoActiveReader()
    {
        if (_activeReader is not null)
        {
            throw new InvalidOperationException(
                "The DotRocks connection already has an active reader."
            );
        }
    }

    private async ValueTask<DotRocksConnectionPoolLease> OpenLeaseAsync(
        CancellationToken cancellationToken
    )
    {
        if (_options.Pooling)
        {
            return await DotRocksConnectionPool
                .LeaseFromPoolAsync(_options, cancellationToken)
                .ConfigureAwait(false);
        }

        DotRocksPhysicalConnection physicalConnection = await DotRocksPhysicalConnection
            .OpenAsync(_options, cancellationToken)
            .ConfigureAwait(false);
        return DotRocksConnectionPoolLease.Unpooled(physicalConnection);
    }

    private static void ValidateTransactionIsolationLevel(IsolationLevel isolationLevel)
    {
        if (isolationLevel is IsolationLevel.Unspecified or IsolationLevel.ReadCommitted)
        {
            return;
        }

        throw new NotSupportedException(
            $"DotRocks does not support transaction isolation level '{isolationLevel}'."
        );
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }

        base.Dispose(disposing);
    }
}
