namespace DotRocks.Data;

/// <summary>
/// Tracks the cancellation source of the operation currently executing on an ADO.NET surface
/// object (a command or a batch), enforcing the single-active-operation rule and giving
/// <c>Cancel()</c> a race-free handle to the in-flight operation.
/// </summary>
internal sealed class ActiveOperationGate
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _active;

    public void Set(CancellationTokenSource operationCancellation, string conflictMessage)
    {
        lock (_gate)
        {
            if (_active is not null)
            {
                throw new InvalidOperationException(conflictMessage);
            }

            _active = operationCancellation;
        }
    }

    public void Clear(CancellationTokenSource operationCancellation)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_active, operationCancellation))
            {
                _active = null;
            }
        }
    }

    /// <summary>
    /// Cancels the in-flight operation, if any. The operation owns its I/O token and any
    /// socket abort callback so cancellation cannot affect a later use of the connection.
    /// </summary>
    public bool TryCancelActiveOperation()
    {
        CancellationTokenSource? active;
        lock (_gate)
        {
            active = _active;
        }

        if (active is null)
        {
            return false;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The executing thread can dispose the scope after this method snapshots the source
            // and before Cancel runs. The operation is already finished, so Cancel must not throw.
            return false;
        }

        return true;
    }
}

/// <summary>
/// Owns the cancellation plumbing for one command or batch execution: the operation's own
/// cancellation source (the <c>Cancel()</c> target), the optional timeout source, and the linked
/// source combining both with the caller's token. Registers with the gate on creation and
/// unregisters (then disposes the sources) on dispose.
/// </summary>
internal sealed class ActiveOperationScope : IDisposable
{
    private readonly ActiveOperationGate _gate;
    private readonly CancellationTokenSource _operationCancellation;
    private readonly CancellationTokenSource? _timeoutCancellation;
    private readonly CancellationTokenSource? _linkedCancellation;
    private readonly CancellationToken _externalToken;
    private readonly TimeSpan _timeout;

    // Tokens are captured up front because a reader can outlive the disposal of its scope: an
    // abort completes the reader (disposing the scope) before the interrupted fetch classifies
    // the failure. Reading an already-issued token stays valid after its source is disposed,
    // whereas CancellationTokenSource.Token throws.
    private readonly CancellationToken _linkedToken;
    private readonly CancellationToken _operationToken;
    private int _disposed;

    public ActiveOperationScope(
        ActiveOperationGate gate,
        int timeoutSeconds,
        string conflictMessage,
        CancellationToken externalToken
    )
    {
        _gate = gate;
        _externalToken = externalToken;
        _operationCancellation = new CancellationTokenSource();
        // A timeout of zero means "no timeout" per the ADO.NET CommandTimeout convention.
        _timeout =
            timeoutSeconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(timeoutSeconds);
        _timeoutCancellation =
            timeoutSeconds == 0
                ? null
                : new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        _operationToken = _operationCancellation.Token;
        // Only link sources that can fire. With no caller token and no timeout,
        // Cancel() already owns the only token the operation needs.
        if (_timeoutCancellation is not null && externalToken.CanBeCanceled)
        {
            _linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                externalToken,
                _operationToken,
                _timeoutCancellation.Token
            );
        }
        else
        {
            var otherToken = _timeoutCancellation?.Token ?? externalToken;
            if (otherToken.CanBeCanceled)
            {
                _linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    _operationToken,
                    otherToken
                );
            }
        }
        _linkedToken = _linkedCancellation?.Token ?? _operationToken;

        try
        {
            gate.Set(_operationCancellation, conflictMessage);
        }
        catch
        {
            DisposeSources();
            throw;
        }
    }

    /// <summary>The token the operation observes (caller token + timeout + <c>Cancel()</c>).</summary>
    public CancellationToken Token => _linkedToken;

    /// <summary>
    /// The operation's own cancellation token — the <c>Cancel()</c> target — used to attribute a
    /// rethrown <see cref="OperationCanceledException"/> to <c>Cancel()</c> rather than to the
    /// caller's token or the timeout.
    /// </summary>
    public CancellationToken OperationToken => _operationToken;

    /// <summary>
    /// The caller-supplied cancellation token, retained so a reader can preserve cancellation
    /// semantics when aborting the connection turns an in-flight row read into a transport error.
    /// </summary>
    public CancellationToken ExternalToken => _externalToken;

    // The failure is attributable to the timeout: it fired while neither the caller's token nor
    // Cancel() did.
    public bool IsTimeout =>
        _timeoutCancellation?.IsCancellationRequested == true
        && !_externalToken.IsCancellationRequested
        && !_operationCancellation.IsCancellationRequested;

    // The failure is attributable to Cancel(): the operation source fired and the caller's token
    // did not.
    public bool IsCanceledByCancelMethod =>
        _operationCancellation.IsCancellationRequested && !_externalToken.IsCancellationRequested;

    /// <summary>Whether the caller-supplied token canceled the operation.</summary>
    public bool IsCanceledByExternalToken => _externalToken.IsCancellationRequested;

    /// <summary>
    /// Suspends the timeout. A scope handed to a data reader must not cap the reader's total
    /// lifetime — a long streaming scan is not a stalled one — so the reader re-arms the timeout
    /// around each row fetch instead of letting one budget cover the whole result set.
    /// </summary>
    public void SuspendTimeout() => TryRescheduleTimeout(Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Re-arms the timeout to bound a single upcoming operation, such as fetching the next row.
    /// </summary>
    public void ResumeTimeout()
    {
        if (_timeout != Timeout.InfiniteTimeSpan)
        {
            TryRescheduleTimeout(_timeout);
        }
    }

    private void TryRescheduleTimeout(TimeSpan timeout)
    {
        if (Volatile.Read(ref _disposed) != 0 || _timeoutCancellation is null)
        {
            return;
        }

        try
        {
            _timeoutCancellation.CancelAfter(timeout);
        }
        catch (ObjectDisposedException)
        {
            // Dispose can release the timeout source between the check and CancelAfter. Readers
            // call this from a finally, so a throw here would replace the timeout exception.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _gate.Clear(_operationCancellation);
        DisposeSources();
    }

    private void DisposeSources()
    {
        _linkedCancellation?.Dispose();
        _timeoutCancellation?.Dispose();
        _operationCancellation.Dispose();
    }
}
