using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using DotRocks.Data.Diagnostics;

namespace DotRocks.Data.Pooling;

internal sealed class DotRocksConnectionPool : IDisposable
{
    private static readonly ConcurrentDictionary<
        DotRocksConnectionPoolKey,
        DotRocksConnectionPool
    > Pools = new();

    [SuppressMessage(
        "Performance",
        "CA1810:Initialize reference type static fields inline",
        Justification = "Observable gauges must be registered exactly once with the shared meter."
    )]
    static DotRocksConnectionPool()
    {
        DotRocksTelemetry.Meter.CreateObservableGauge(
            "dotrocks.pool.connections.idle",
            ObserveIdleConnections,
            unit: "{connection}",
            description: "Idle pooled StarRocks connections across all pools."
        );
        DotRocksTelemetry.Meter.CreateObservableGauge(
            "dotrocks.pool.connections.active",
            ObserveActiveLeases,
            unit: "{connection}",
            description: "Leased (in-use) pooled StarRocks connections across all pools."
        );
    }

    private readonly Lock _gate = new();
    private readonly DotRocksConnectionOptions _options;

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "Disposing the SemaphoreSlim strands pending WaitAsync waiters (deadlocking in-flight leases on ClearAllPools); it holds no unmanaged handle, so it is intentionally left undisposed."
    )]
    private readonly SemaphoreSlim _leaseGate;
    private readonly Queue<PooledPhysicalConnection> _idleConnections = new();
    private readonly Timer? _evictionTimer;

    // Number of outstanding leases (permits held). Mutated only under _gate so the reap dormancy
    // check (_idleConnections.Count == 0 && _activeLeases == 0) is a true single-lock invariant
    // rather than deriving from the semaphore's count, which is mutated outside _gate.
    private int _activeLeases;
    private volatile bool _isDisposed;

    private DotRocksConnectionPool(DotRocksConnectionOptions options)
    {
        _options = options;
        _leaseGate = new SemaphoreSlim(options.MaximumPoolSize, options.MaximumPoolSize);

        // Periodically prune connections that have been idle past ConnectionIdleTimeout even when
        // the pool sees no rent/return activity. Without this an idle pool keeps sockets open.
        if (options.ConnectionIdleTimeout > TimeSpan.Zero)
        {
            _evictionTimer = new Timer(
                static state => ((DotRocksConnectionPool)state!).EvictExpiredIdleConnections(),
                this,
                options.ConnectionIdleTimeout,
                options.ConnectionIdleTimeout
            );
        }
    }

    public static DotRocksConnectionPool GetPool(DotRocksConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        DotRocksConnectionPoolKey key = options.CreatePoolKey();
        while (true)
        {
            if (Pools.TryGetValue(key, out DotRocksConnectionPool? existing))
            {
                if (!existing._isDisposed)
                {
                    return existing;
                }

                // A concurrent ClearAllPools() disposed the cached pool; evict that exact
                // instance (only if it is still the cached one) and try again with a fresh pool.
                (
                    (ICollection<KeyValuePair<DotRocksConnectionPoolKey, DotRocksConnectionPool>>)
                        Pools
                ).Remove(
                    new KeyValuePair<DotRocksConnectionPoolKey, DotRocksConnectionPool>(
                        key,
                        existing
                    )
                );
                continue;
            }

            var created = new DotRocksConnectionPool(options);
            if (Pools.TryAdd(key, created))
            {
                return created;
            }

            // Another thread registered a pool for this key first. Dispose the losing instance:
            // its periodic eviction timer roots it, so an undisposed loser would keep firing
            // (and stay reachable) forever.
            created.Dispose();
        }
    }

    // Leases from the current pool for the options, transparently retrying when a concurrent
    // ClearAllPools()/Dispose() disposes the pool mid-lease so callers never observe the race.
    public static async ValueTask<DotRocksConnectionPoolLease> LeaseFromPoolAsync(
        DotRocksConnectionOptions options,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DotRocksConnectionPool pool = GetPool(options);
            try
            {
                return await pool.LeaseAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (pool._isDisposed)
            {
                // The pool was disposed between selection and lease; loop to a fresh pool.
            }
        }
    }

    public async ValueTask<DotRocksConnectionPoolLease> LeaseAsync(
        CancellationToken cancellationToken
    )
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        long waitStart = Stopwatch.GetTimestamp();
        await _leaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        double waitMilliseconds = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
        try
        {
            // Count this lease and re-check disposal under the gate, after the permit is held. Both
            // happen in the same locked region the reap uses to read _activeLeases, so reaping is
            // atomic with leasing: if this runs first, _activeLeases >= 1 blocks the reap; if a reap
            // ran first, _isDisposed is set and this throws so LeaseFromPoolAsync retries on a fresh
            // pool. The increment is paired with the decrement in ReleaseLease (always called via
            // this method's catch or via Return).
            lock (_gate)
            {
                _activeLeases++;
                ObjectDisposedException.ThrowIf(_isDisposed, this);
            }

            // Metric listeners run inline and may throw. Keep them outside the lock but
            // inside the cleanup path for both the active count and the semaphore permit.
            DotRocksTelemetry.PoolLeaseWaitDuration.Record(waitMilliseconds);
            DotRocksPhysicalConnection? physicalConnection = TryTakeIdleConnection();
            physicalConnection ??= await DotRocksPhysicalConnection
                .OpenAsync(_options, cancellationToken)
                .ConfigureAwait(false);
            return DotRocksConnectionPoolLease.Pooled(physicalConnection, this);
        }
        catch
        {
            ReleaseLease();
            throw;
        }
    }

    public void Return(DotRocksPhysicalConnection physicalConnection, bool reusable)
    {
        ArgumentNullException.ThrowIfNull(physicalConnection);

        try
        {
            // The decision to keep or discard, and the disposed-state check, must be made under
            // the gate together with the enqueue so a concurrent Dispose() cannot drain the idle
            // queue between the check and the enqueue (which would leak the connection).
            bool enqueued = false;
            if (reusable && physicalConnection.IsReusable)
            {
                lock (_gate)
                {
                    if (!_isDisposed)
                    {
                        _idleConnections.Enqueue(
                            new PooledPhysicalConnection(physicalConnection, DateTimeOffset.UtcNow)
                        );
                        enqueued = true;
                    }
                }
            }

            if (!enqueued)
            {
                physicalConnection.Dispose();
                DotRocksTelemetry.PoolConnectionsDiscarded.Add(1);
            }
        }
        finally
        {
            // Always return the permit taken by the matching LeaseAsync. A disposed pool's
            // permit accounting no longer matters, so tolerate a disposed semaphore.
            ReleaseLease();
        }
    }

    private void ReleaseLease()
    {
        lock (_gate)
        {
            _activeLeases--;
        }

        try
        {
            _leaseGate.Release();
        }
        catch (ObjectDisposedException)
        {
            // The pool was disposed while a lease was outstanding; the permit count is moot.
        }
    }

    internal static void ClearAll()
    {
        // Remove and dispose each pool atomically. Disposing a snapshot and then calling Clear()
        // would let a pool added by a concurrent GetPool() between the two steps be dropped from
        // the registry without disposal, stranding its leased/idle sockets. A pool created after
        // this enumeration stays registered for the next caller and is never removed undisposed.
        foreach (DotRocksConnectionPoolKey key in Pools.Keys)
        {
            if (Pools.TryRemove(key, out DotRocksConnectionPool? pool))
            {
                pool.Dispose();
            }
        }
    }

    // Releases idle connections for a single connection configuration. Outstanding leases are
    // unaffected and the next lease for these options transparently creates a fresh pool.
    internal static void Clear(DotRocksConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Pools.TryRemove(options.CreatePoolKey(), out DotRocksConnectionPool? pool))
        {
            pool.Dispose();
        }
    }

    internal int IdleCount
    {
        get
        {
            lock (_gate)
            {
                return _idleConnections.Count;
            }
        }
    }

    // Outstanding leases (in-use connections). Read under _gate by the reap decision; the metric
    // gauge reads it without the gate, which is an acceptable point-in-time value.
    internal int ActiveLeaseCount => _activeLeases;

    private static int ObserveIdleConnections()
    {
        int total = 0;
        foreach (DotRocksConnectionPool pool in Pools.Values)
        {
            total += pool.IdleCount;
        }

        return total;
    }

    private static int ObserveActiveLeases()
    {
        int total = 0;
        foreach (DotRocksConnectionPool pool in Pools.Values)
        {
            total += pool.ActiveLeaseCount;
        }

        return total;
    }

    // Test seam: runs one eviction/reap cycle synchronously. In production the eviction timer is
    // the only trigger, so tests cannot otherwise exercise dormant-pool reaping deterministically.
    internal void RunEvictionCycleForTests() => EvictExpiredIdleConnections();

    private void EvictExpiredIdleConnections()
    {
        bool reap;
        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            PruneExpiredIdleConnections();

            // A pool with no idle connections and no outstanding leases is dormant. Without
            // reaping, an application whose connection strings vary per request (per-tenant or
            // per-credential keys) accumulates a pool object and its recurring eviction timer for
            // every distinct key seen over the process lifetime — an unbounded resource leak.
            //
            // Flip _isDisposed inside the same locked region that observed zero active leases so the
            // reap is atomic with lease admission: a lease that acquired its permit before this is
            // reflected in ActiveLeaseCount (so we would not be here), and a lease that acquires one
            // afterward observes _isDisposed under the gate and retries on a fresh pool. The idle
            // queue is already empty, so there is nothing to drain.
            reap = _idleConnections.Count == 0 && ActiveLeaseCount == 0;
            if (reap)
            {
                _isDisposed = true;
            }
        }

        if (reap)
        {
            // Remove only this exact instance, so a pool a concurrent GetPool() already replaced is
            // left alone, and release the eviction timer. GetPool()/LeaseFromPoolAsync transparently
            // recreate a fresh pool for the key on the next use.
            (
                (ICollection<KeyValuePair<DotRocksConnectionPoolKey, DotRocksConnectionPool>>)Pools
            ).Remove(
                new KeyValuePair<DotRocksConnectionPoolKey, DotRocksConnectionPool>(
                    _options.CreatePoolKey(),
                    this
                )
            );
            _evictionTimer?.Dispose();
        }
    }

    private DotRocksPhysicalConnection? TryTakeIdleConnection()
    {
        while (true)
        {
            PooledPhysicalConnection pooled;
            bool expired;
            lock (_gate)
            {
                if (!_idleConnections.TryDequeue(out pooled))
                {
                    return null;
                }

                expired = IsIdleExpired(pooled, _idleConnections.Count, DateTimeOffset.UtcNow);
            }

            // Dequeue gives this lease exclusive ownership. Poll only its socket, outside
            // the gate. The eviction timer handles idle entries that nobody leases.
            if (!expired && pooled.Connection.IsReusable)
            {
                return pooled.Connection;
            }

            pooled.Connection.Dispose();
        }
    }

    private bool IsIdleExpired(
        PooledPhysicalConnection pooled,
        int remaining,
        DateTimeOffset now
    ) =>
        remaining >= _options.MinimumPoolSize
        && now - pooled.ReturnedAt >= _options.ConnectionIdleTimeout;

    private void PruneExpiredIdleConnections()
    {
        if (_idleConnections.Count <= _options.MinimumPoolSize)
        {
            return;
        }

        // Examine each currently-idle connection exactly once: dequeue from the front and re-enqueue
        // survivors to the back of the same queue (bounded by the starting count so survivors are not
        // re-examined). This preserves FIFO/age order without allocating a second queue per prune.
        int retained = _idleConnections.Count;
        int toExamine = _idleConnections.Count;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int i = 0; i < toExamine; i++)
        {
            PooledPhysicalConnection pooled = _idleConnections.Dequeue();
            if (IsIdleExpired(pooled, retained - 1, now) || !pooled.Connection.IsReusable)
            {
                pooled.Connection.Dispose();
                retained--;
                continue;
            }

            _idleConnections.Enqueue(pooled);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            while (_idleConnections.TryDequeue(out PooledPhysicalConnection pooled))
            {
                pooled.Connection.Dispose();
            }
        }

        _evictionTimer?.Dispose();

        // Deliberately do NOT dispose _leaseGate. Disposing a SemaphoreSlim does not cancel
        // pending WaitAsync waiters — it strands them forever, which deadlocks any lease that is
        // in flight when ClearAllPools()/Dispose() runs. The semaphore holds no unmanaged handle
        // (AvailableWaitHandle is never used), so leaving it undisposed is safe; stranded waiters
        // instead complete normally as outstanding leases are returned.
    }

    private readonly record struct PooledPhysicalConnection(
        DotRocksPhysicalConnection Connection,
        DateTimeOffset ReturnedAt
    );
}
