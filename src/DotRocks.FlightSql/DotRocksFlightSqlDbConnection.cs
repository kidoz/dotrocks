using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using DotRocks.Data;

namespace DotRocks.FlightSql;

/// <summary>
/// Represents an asynchronous ADO.NET connection that executes commands over Arrow Flight SQL.
/// </summary>
public sealed class DotRocksFlightSqlDbConnection : DbConnection, ICloneable, IConnectionProbe
{
    private readonly DotRocksFlightSqlDataSource _flightDataSource;
    private readonly bool _ownsFlightDataSource;
    private readonly DotRocksFlightSqlOptions _options;
    private readonly DotRocksConnection? _fallbackConnection;
    private readonly SemaphoreSlim _fallbackOpenGate = new(1, 1);
    private DotRocksFlightSqlDbTransaction? _activeTransaction;
    private ConnectionState _state;
    private int _disposed;

    // Cancelled when the connection closes. Every reader a command leaves open links its stream
    // token to it, so closing the connection stops the reader's Flight stream, and with it the
    // query the server is still running, instead of leaving both until the reader is disposed.
    // Open creates a fresh one for the next session.
    private CancellationTokenSource _closedSignal = new();

    /// <summary>
    /// Initializes an ADO.NET connection backed by Arrow Flight SQL.
    /// </summary>
    /// <param name="options">The Flight SQL endpoint, credentials, and endpoint policy.</param>
    /// <param name="fallbackConnectionString">
    /// An optional DotRocks MySQL-protocol connection string used only by the explicitly enabled
    /// fallback modes.
    /// </param>
    /// <param name="fallbackMode">The operations that may use the MySQL-protocol fallback.</param>
    /// <remarks>
    /// This connection owns a private data source, and therefore a private channel and server
    /// session. Pass a shared <see cref="DotRocksFlightSqlDataSource" /> instead when several
    /// short-lived connections should reuse one authenticated session.
    /// </remarks>
    public DotRocksFlightSqlDbConnection(
        DotRocksFlightSqlOptions options,
        string? fallbackConnectionString = null,
        DotRocksFlightSqlFallbackMode fallbackMode = DotRocksFlightSqlFallbackMode.None
    )
        : this(
            CreateOwnedDataSource(options),
            ownsFlightDataSource: true,
            fallbackConnectionString,
            fallbackMode
        ) { }

    /// <summary>
    /// Initializes an ADO.NET connection that shares an existing Flight SQL data source, which
    /// keeps ownership of its channels and server sessions.
    /// </summary>
    internal DotRocksFlightSqlDbConnection(
        DotRocksFlightSqlDataSource dataSource,
        string? fallbackConnectionString,
        DotRocksFlightSqlFallbackMode fallbackMode
    )
        : this(dataSource, ownsFlightDataSource: false, fallbackConnectionString, fallbackMode) { }

    private DotRocksFlightSqlDbConnection(
        DotRocksFlightSqlDataSource dataSource,
        bool ownsFlightDataSource,
        string? fallbackConnectionString,
        DotRocksFlightSqlFallbackMode fallbackMode
    )
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ValidateFallbackMode(fallbackMode);
        if (fallbackMode != DotRocksFlightSqlFallbackMode.None)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fallbackConnectionString);
            _fallbackConnection = new DotRocksConnection(fallbackConnectionString);
        }
        else if (!string.IsNullOrWhiteSpace(fallbackConnectionString))
        {
            throw new ArgumentException(
                "A fallback connection string requires an explicit fallback mode.",
                nameof(fallbackConnectionString)
            );
        }

        _options = dataSource.Options;
        FallbackMode = fallbackMode;
        _flightDataSource = dataSource;
        _ownsFlightDataSource = ownsFlightDataSource;
    }

    private DotRocksFlightSqlDbConnection(DotRocksFlightSqlDbConnection source)
    {
        _options = source._options;
        _fallbackConnection = source._fallbackConnection is null
            ? null
            : (DotRocksConnection)((ICloneable)source._fallbackConnection).Clone();
        FallbackMode = source.FallbackMode;
        _flightDataSource = CreateOwnedDataSource(_options);
        _ownsFlightDataSource = true;
    }

    /// <summary>
    /// Creates a closed connection with the same credentials and endpoint policy and an independent server session.
    /// </summary>
    object ICloneable.Clone()
    {
        ThrowIfDisposed();
        return new DotRocksFlightSqlDbConnection(this);
    }

    /// <summary>
    /// Gets the explicitly enabled MySQL-protocol fallback operations.
    /// </summary>
    public DotRocksFlightSqlFallbackMode FallbackMode { get; }

    /// <inheritdoc />
    [AllowNull]
    public override string ConnectionString
    {
        get => _options.ToString();
        set =>
            throw new NotSupportedException(
                "Configure Flight SQL connections with DotRocksFlightSqlOptions."
            );
    }

    /// <inheritdoc />
    public override string Database => _fallbackConnection?.Database ?? string.Empty;

    /// <inheritdoc />
    public override string DataSource => _options.Endpoint.Host;

    /// <inheritdoc />
    public override string ServerVersion => string.Empty;

    /// <inheritdoc />
    public override ConnectionState State => _state;

    /// <inheritdoc />
    public override int ConnectionTimeout => checked((int)_options.CommandTimeout.TotalSeconds);

    /// <inheritdoc />
    public override void ChangeDatabase(string databaseName) =>
        throw new NotSupportedException(
            "Changing the database on a Flight SQL connection is not supported."
        );

    /// <inheritdoc />
    /// <remarks>
    /// Opening records connection state without contacting the server. The Flight session is
    /// authenticated on first execution so that an explicitly enabled MySQL-protocol fallback can
    /// still take over when the Flight endpoint is unreachable.
    /// </remarks>
    public override void Open()
    {
        ThrowIfDisposed();
        if (_state != ConnectionState.Closed)
        {
            throw new InvalidOperationException("The Flight SQL connection is already open.");
        }

        _closedSignal.Dispose();
        _closedSignal = new CancellationTokenSource();
        _state = ConnectionState.Open;
    }

    /// <inheritdoc />
    public override Task OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Open();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void Close()
    {
        if (_state == ConnectionState.Closed)
        {
            return;
        }

        try
        {
            CompleteActiveTransaction();
        }
        finally
        {
            _fallbackConnection?.Close();
            _state = ConnectionState.Closed;
            CancelClosedSignal();
        }
    }

    /// <inheritdoc />
    public override async Task CloseAsync()
    {
        if (_state == ConnectionState.Closed)
        {
            return;
        }

        try
        {
            await CompleteActiveTransactionAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_fallbackConnection is not null)
            {
                await _fallbackConnection.CloseAsync().ConfigureAwait(false);
            }

            _state = ConnectionState.Closed;
            CancelClosedSignal();
        }
    }

    /// <summary>
    /// Creates a Flight SQL command associated with this connection.
    /// </summary>
    public new DotRocksFlightSqlCommand CreateCommand() => new(this);

    /// <inheritdoc />
    protected override DbCommand CreateDbCommand() => CreateCommand();

    /// <inheritdoc />
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException(
            "Flight SQL transaction creation is asynchronous only. Use BeginTransactionAsync."
        );

    /// <inheritdoc />
    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
        IsolationLevel isolationLevel,
        CancellationToken cancellationToken
    )
    {
        EnsureOpen();
        if (_activeTransaction is not null)
        {
            throw new InvalidOperationException(
                "The Flight SQL connection already has an active transaction."
            );
        }

        if (isolationLevel is not IsolationLevel.Unspecified and not IsolationLevel.ReadCommitted)
        {
            throw new NotSupportedException(
                "Flight SQL does not expose transaction isolation selection for this transport."
            );
        }

        DotRocksFlightSqlTransaction transaction = await _flightDataSource
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var dbTransaction = new DotRocksFlightSqlDbTransaction(this, transaction, isolationLevel);
        AdoptActiveTransaction(dbTransaction);
        return dbTransaction;
    }

    // Check the same path as an application read, including explicitly enabled read fallback.
    async Task<bool> IConnectionProbe.CanConnectAsync(CancellationToken cancellationToken)
    {
        using var command = CreateCommand();
        command.CommandText = "SELECT 1";
        command.Transaction = _activeTransaction;
        try
        {
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                is not (null or DBNull);
        }
        catch (Exception exception) when (FlightSqlErrors.IsRemoteFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    internal DotRocksFlightSqlDataSource FlightDataSource => _flightDataSource;

    internal DotRocksFlightSqlDbTransaction? ActiveTransaction => _activeTransaction;

    internal void EnsureOpen()
    {
        ThrowIfDisposed();
        if (_state != ConnectionState.Open)
        {
            throw new InvalidOperationException("The Flight SQL connection is not open.");
        }
    }

    internal void ValidateTransaction(DotRocksFlightSqlDbTransaction? transaction)
    {
        if (_activeTransaction is null)
        {
            if (transaction is not null)
            {
                throw new InvalidOperationException("The command transaction has completed.");
            }

            return;
        }

        if (!ReferenceEquals(_activeTransaction, transaction))
        {
            throw new InvalidOperationException(
                "Commands must reference the connection's active Flight SQL transaction."
            );
        }
    }

    internal void AdoptActiveTransaction(DotRocksFlightSqlDbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        _activeTransaction = transaction;
    }

    internal void ClearActiveTransaction(DotRocksFlightSqlDbTransaction transaction)
    {
        if (ReferenceEquals(_activeTransaction, transaction))
        {
            _activeTransaction = null;
        }
    }

    internal async Task<DotRocksConnection> GetFallbackConnectionAsync(
        CancellationToken cancellationToken
    )
    {
        EnsureOpen();
        if (_activeTransaction is not null)
        {
            throw new InvalidOperationException(
                "MySQL-protocol fallback cannot participate in a Flight SQL transaction."
            );
        }

        DotRocksConnection fallback =
            _fallbackConnection
            ?? throw new InvalidOperationException("No fallback connection is configured.");
        if (fallback.State == ConnectionState.Open)
        {
            return fallback;
        }

        await _fallbackOpenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (fallback.State == ConnectionState.Closed)
            {
                await fallback.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            return fallback;
        }
        finally
        {
            _fallbackOpenGate.Release();
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                Close();
            }
            finally
            {
                _fallbackConnection?.Dispose();
                if (_ownsFlightDataSource)
                {
                    _flightDataSource.Dispose();
                }

                _fallbackOpenGate.Dispose();
                _closedSignal.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await CompleteActiveTransactionAsync().ConfigureAwait(false);

            if (_fallbackConnection is not null)
            {
                await _fallbackConnection.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (_ownsFlightDataSource)
            {
                await _flightDataSource.DisposeAsync().ConfigureAwait(false);
            }

            _fallbackOpenGate.Dispose();
            _state = ConnectionState.Closed;
            CancelClosedSignal();
            _closedSignal.Dispose();
        }

        await base.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    internal CancellationToken ClosedSignalToken => _closedSignal.Token;

    // Linked sources and gRPC do not throw from their cancellation callbacks, but Close and
    // Dispose must never surface one: it would replace an exception already in flight.
    private void CancelClosedSignal()
    {
        try
        {
            _closedSignal.Cancel();
        }
        catch (AggregateException) { }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "An implicit rollback failure must not escape Close or Dispose. The server expires the transaction, and a throw here would replace an exception already in flight."
    )]
    private void CompleteActiveTransaction()
    {
        if (_activeTransaction is null)
        {
            return;
        }

        try
        {
            _activeTransaction
                .DisposeAsync()
                .AsTask()
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception)
        {
            // The transaction clears itself from this connection even when the rollback fails.
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "An implicit rollback failure must not escape Close or Dispose. The server expires the transaction, and a throw here would replace an exception already in flight."
    )]
    private async Task CompleteActiveTransactionAsync()
    {
        if (_activeTransaction is null)
        {
            return;
        }

        try
        {
            await _activeTransaction.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The transaction clears itself from this connection even when the rollback fails.
        }
    }

    private static DotRocksFlightSqlDataSource CreateOwnedDataSource(
        DotRocksFlightSqlOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        return new DotRocksFlightSqlDataSource(options, allowSessionMutation: true);
    }

    private static void ValidateFallbackMode(DotRocksFlightSqlFallbackMode fallbackMode)
    {
        const DotRocksFlightSqlFallbackMode all =
            DotRocksFlightSqlFallbackMode.ReadQueries | DotRocksFlightSqlFallbackMode.WriteCommands;
        if ((fallbackMode & ~all) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fallbackMode));
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed != 0, this);
}
