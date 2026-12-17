# Arrow Flight SQL

`DotRocks.FlightSql` is an experimental alternative transport for StarRocks. It preserves Arrow
record batches for bulk analytics, and it also exposes an asynchronous ADO.NET surface that can be
passed to the existing DotRocks EF Core provider. `DotRocks.Data` remains the default, mature
MySQL-protocol provider.

StarRocks supports Arrow Flight SQL from 3.5.1, but its public guidance centers on data unloading.
Treat this package primarily as a read transport. Write and transaction support varies more by
server/client version than reads, so validate those operations against every StarRocks version in
your deployment before using them in production.

## Server configuration

Set a different `arrow_flight_port` in both `fe.conf` and `be.conf`, then restart the services. For
example, use port `9408` on the FE and `9419` on each BE/CN. FE proxy mode can route result batches
through the FE; without it, the BE/CN hosts and ports returned in `FlightInfo` must be reachable.

StarRocks commonly documents a plaintext `grpc://` endpoint. Plaintext exposes the Basic
authorization header, SQL, and results to network observers. Use it only for local development or
on a trusted private network. DotRocks rejects plaintext unless `AllowInsecureTransport` is set.
TLS endpoints use platform certificate validation with offline certificate-revocation checks,
matching the default posture of `DotRocks.Data`.

## Direct Arrow record batches

```csharp
var options = new DotRocksFlightSqlOptions(
    new Uri("grpc://127.0.0.1:9408"),
    "root",
    Environment.GetEnvironmentVariable("STARROCKS_PASSWORD") ?? string.Empty)
{
    AllowInsecureTransport = true,
    // Required only when FlightInfo points at different BE/CN addresses.
    AllowedEndpointAddresses =
    [
        new Uri("grpc+tls://starrocks-be-1.internal:9419"),
        new Uri("grpc+tls://starrocks-be-2.internal:9419"),
    ],
};

using var dataSource = new DotRocksFlightSqlDataSource(options);
DotRocksFlightSqlResult result = await dataSource.ExecuteQueryAsync(
    "SELECT event_name, event_count FROM analytics.events");

await foreach (Apache.Arrow.RecordBatch batch in result.ReadRecordBatchesAsync())
{
    using (batch)
    {
        Console.WriteLine($"{batch.Length} rows");
    }
}
```

The data source reuses gRPC channels per validated endpoint. A result is single-use and processes
Flight endpoints sequentially, preserving endpoint order without buffering the complete result.
When an endpoint advertises several locations, the trusted alternatives are tried in the order the
server supplied them; a location DotRocks cannot use (an untrusted address, an unsupported scheme
such as a Unix socket, a path, or a missing host) is skipped rather than failing the read, and the
read fails only when no trusted location remains. Dispose each record batch after consuming it.

StarRocks sizes each record batch by row count, not by bytes, so a batch of wide rows can be
tens of megabytes. DotRocks accepts Flight messages up to the largest buffer the .NET runtime
can allocate (2 GiB) instead of gRPC's 4 MiB default, as Arrow's own Flight client does; a lower
limit would fail such a result with `ResourceExhausted`. Batches arrive one at a time, so memory
follows the width of one batch rather than the size of the result. Select fewer or narrower
columns to reduce it.

## Sessions and disposal

Shared `DotRocksFlightSqlDataSource` instances reject session-mutating SQL before sending an RPC.
This applies to direct `ExecuteQueryAsync`/`ExecuteUpdateAsync` calls and connections created with
`CreateConnection()`. Examples include `SET`, `USE`, `EXECUTE AS`, SQL prepared-statement controls,
temporary-table DDL, and raw transaction-control statements. Use a dedicated
`DotRocksFlightSqlDbConnection(options)` for session changes, and the transaction APIs for
transaction control. Dedicated sessions remain subject to the server's supported Flight operations.

StarRocks creates a frontend session for every authenticated call. DotRocks therefore exchanges the
credentials once, during the Flight handshake, for a session bearer token that all later calls on
that channel reuse, and releases the session with the Flight SQL `CloseSession` action on disposal.
Servers that do not implement the handshake fall back to per-call Basic authentication, and
servers without the `CloseSession` action — StarRocks 3.5 — keep that one session until it
expires. Either way the cost is one session per data source, not one per call.

Two consequences matter in application code:

- Share a `DotRocksFlightSqlDataSource`. One data source holds one session per endpoint;
  `CreateConnection()` hands out ADO.NET connections that reuse it, whereas constructing
  `DotRocksFlightSqlDbConnection` from options gives each connection a private channel and session.
- Prefer `await using` (`IAsyncDisposable`) over `using`. Releasing the server session is a network
  call; the synchronous `Dispose` blocks on it with a five-second bound, and a session that is
  never released stays on the server until it expires.

```csharp
await using var dataSource = new DotRocksFlightSqlDataSource(options);

await using DotRocksFlightSqlDbConnection connection = dataSource.CreateConnection();
await connection.OpenAsync(cancellationToken);
```

`ExecuteUpdateAsync` sends the standard Flight SQL `CommandStatementUpdate` through `DoPut` and
returns the `DoPutUpdateResult` row count. Low-level Flight transactions are available through
`BeginTransactionAsync`; servers may reject them when their Flight endpoint does not advertise or
implement transaction actions. In live validation, the StarRocks 4.0.7 Flight endpoint returns
`UNIMPLEMENTED` for statement `DoPut`, so use the explicit MySQL write fallback described below for
that server line.

## Asynchronous ADO.NET

Opening a Flight connection defers authentication until first use. EF Core's `CanConnect` and
`CanConnectAsync` execute `SELECT 1` through the configured read path. A successful MySQL
read fallback counts as healthy when enabled. Disable read fallback to check Flight alone.

```csharp
await using var connection = new DotRocksFlightSqlDbConnection(options);
await connection.OpenAsync(cancellationToken);

await using DotRocksFlightSqlCommand command = connection.CreateCommand();
command.CommandText =
    "SELECT event_name, event_count FROM analytics.events WHERE tenant_id = @tenant";
command.Parameters.Add(new DotRocks.Data.DotRocksParameter
{
    ParameterName = "tenant",
    Value = tenantId,
});

await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
while (await reader.ReadAsync(cancellationToken))
{
    Console.WriteLine($"{reader.GetString(0)}: {reader.GetInt64(1)}");
}
```

For numeric scans, use the accessor that matches the column's CLR type. For example,
`GetInt64` and `GetFieldValue<long>` read an Arrow `Int64` directly. Matching integer,
floating-point and Boolean reads avoid boxing each value. `GetValue` returns an object,
and requesting a different numeric type can require a conversion. Check `IsDBNull`
before reading a nullable column with a typed accessor.

The ADO.NET surface intentionally supports asynchronous execution only. `ExecuteReader`,
`ExecuteScalar`, `ExecuteNonQuery`, synchronous transaction creation, and synchronous transaction
completion throw `NotSupportedException`; use their async counterparts. `Open()` only changes the
logical connection state and performs no network I/O: the session is authenticated on first
execution, so a configured MySQL-protocol fallback can still take over when the Flight endpoint is
unreachable.

`ExecuteReaderAsync` fetches the first record batch before returning, so `HasRows` reflects the
real result even though StarRocks does not declare a record count. With
`CommandBehavior.SchemaOnly`, the native Flight reader uses the discovery schema and skips
the batch fetch. `HasRows` and `ReadAsync` then return false. `SingleRow` exposes at most one row.

Calling `Close()` or `CloseAsync()` on the reader releases the stream and command on both
Flight and fallback paths. With `CommandBehavior.CloseConnection` it also closes the
connection. Prefer `await using` to release the reader even if a read throws.

Closing the connection also stops a reader it left open: the reader's Flight stream, and with it the
query the server is still running, is cancelled, and a read that was waiting for rows fails with
`OperationCanceledException`. Dispose readers all the same; until the connection closes, an
undisposed reader keeps its stream open.

`CommandTimeout`, the token passed to `ExecuteReaderAsync`, and `Cancel()` remain active through
result streaming until the reader is exhausted or disposed. A token passed to any later
`ReadAsync` call can cancel the remaining stream. Cancellation surfaces as
`OperationCanceledException`, not as a gRPC `RpcException`. `CloseAsync` rolls back an active
Flight transaction asynchronously before closing the logical connection.

A Flight transaction is completed only after the server confirms it. If a completion request was
dispatched and then failed, `IsInDoubt` is true: the server may have committed even though the
response was lost. The handle rejects subsequent queries, updates, commits, and rollbacks;
disposal sends no further completion request. Reconcile the outcome with the server before
retrying the work. A cancellation or failure before dispatch leaves the transaction active.

StarRocks decimal columns declared with more precision than `System.Decimal` can represent (up to
`DECIMAL(38, s)`) are reported and materialized as `DotRocks.Data.DotRocksDecimal`. `GetDecimal`
still converts such a value when it fits, and throws `DotRocksPrecisionLossException` when it does
not. The MySQL-protocol reader applies the same precision rule, so both transports materialize
the same CLR type for a given column.

Named `@parameter` values are validated and escaped with the same binder used by `DotRocks.Data`.
They are sent as SQL literals because the current transport does not expose server-prepared bind
batches. Output parameters and positional `?` placeholders are not supported.

## EF Core queries and optional writes

The existing provider accepts any `DbConnection`, so no second EF provider is required:

```csharp
await using var connection = new DotRocksFlightSqlDbConnection(options);
var builder = new DbContextOptionsBuilder<AnalyticsContext>();
builder.UseStarRocks(connection);

await using var context = new AnalyticsContext(builder.Options);
List<Event> events = await context.Events
    .Where(item => item.TenantId == tenantId)
    .ToListAsync(cancellationToken);
```

Async LINQ queries use Flight through the supplied connection. `SaveChangesAsync` uses the standard
Flight SQL update path when the server implements it, or the MySQL protocol when `WriteCommands`
fallback is explicitly configured. Keep `DotRocks.EntityFrameworkCore` referenced by the
application. Synchronous EF execution is rejected, and metadata/migration workflows that require
synchronous ADO.NET should continue to use `DotRocks.Data`.

## Explicit MySQL-protocol fallback

Fallback is disabled by default and requires both a MySQL-protocol connection string and an
explicit mode:

```csharp
await using var connection = new DotRocksFlightSqlDbConnection(
    options,
    "Server=127.0.0.1;Port=9030;User ID=root;Ssl Mode=Disabled;Password=...",
    DotRocksFlightSqlFallbackMode.ReadQueries |
        DotRocksFlightSqlFallbackMode.WriteCommands);
```

- `ReadQueries` retries only conservatively recognized `SELECT`, `SHOW`, `DESCRIBE`, and `DESC`
  statements when Flight query discovery fails with `Unavailable`, `Unimplemented`, or an HTTP
  transport failure. Multi-statement text, `INTO`, variable assignments, executable comments,
  and ambiguous forms such as CTEs are excluded. The conservative check may also exclude a read
  whose literals or comments contain these forms; such queries still execute over Flight.
  Multi-statement command text is itself rejected before dispatch on this transport, exactly as
  on the MySQL-protocol one; execute one statement per command.
  SQL errors, timeouts, cancellation, and result fetching (`DoGet`) failures are not replayed.
- `WriteCommands` routes non-read commands to `DotRocks.Data` before contacting Flight,
  including writes submitted through `ExecuteReaderAsync` or `ExecuteScalarAsync`. Ambiguous
  SQL forms are also routed before Flight when this option is enabled. A discovery failure can
  arrive after a write has committed, so a write is never retried after a Flight failure.
- Fallback never participates in a Flight transaction and does not attempt to copy session state.

These constraints avoid duplicate writes and cross-transport transaction illusions.

Flight RPC errors preserve `RpcException.StatusCode`, but replace server details with a generic
message and omit trailers and inner exceptions. This also applies to authentication, updates,
transactions, and streamed results, since server diagnostics can include SQL or private values.

## Endpoint trust and validation

The exact FE scheme, host, and port are trusted automatically. Any different BE/CN address must be
listed in `AllowedEndpointAddresses` before DotRocks opens a channel and forwards authorization.
Matching uses the normalized scheme, host, and port; wildcards and host-only entries are not
supported.

> **StarRocks 3.5 note.** The 3.5 all-in-one deployment registers its BE with the FE as
> `127.0.0.1`, so query endpoints are advertised at loopback (for example
> `grpc://127.0.0.1:9419`). If you see *"The Flight SQL server returned an endpoint address
> that is not trusted"*, add the advertised BE address to `AllowedEndpointAddresses` —
> for a local or port-forwarded single-node setup that is typically
> `grpc://127.0.0.1:9419`. StarRocks 4.0.7 reuses the FE connection for query results, so
> no extra entry is needed there.

The package has in-process protocol tests for reads, standard update `DoPut`, authorization,
parameter binding, transactions, ADO.NET materialization, and EF Core queries. The live CI matrix
enables FE and BE Flight endpoints and runs Flight reads, EF Core queries, and explicitly routed
MySQL writes against StarRocks 3.5.21 and 4.1.4. Comparative server-backed benchmarks cover MySQL
rows, Flight rows, and direct Arrow batches.

## Compare transport throughput

Run the following from the repository root with the local StarRocks fixture running.
The benchmark uses .NET 10 and the same generated, ordered SQL results for all three
paths. It creates no tables.

```bash
DOTROCKS_BENCH_FLIGHT_ALLOWED_ENDPOINTS=grpc://127.0.0.1:9419 \
  just bench-server '*FlightSqlTransportBenchmarks*'
```

For another deployment, set `DOTROCKS_BENCH_CONNECTION_STRING` for native SQL and
`DOTROCKS_BENCH_FLIGHT_ENDPOINT`, `DOTROCKS_BENCH_USER` and `DOTROCKS_BENCH_PASSWORD`
for Flight. Allow only the specific trusted endpoints your server advertises.

Compare methods within the same workload. `MySqlProtocolRows` and `FlightSqlRows`
read typed values through ADO.NET. `FlightSqlRecordBatches` accesses Arrow arrays
directly. Each method reads and checks every value, including the complete text.

| Workload | Result |
|---|---|
| `Numeric10K`, `Numeric100K`, `Numeric1M` | 10,000, 100,000 or 1,000,000 rows of four `BIGINT` columns |
| `Text10K`, `Text100K` | 10,000 or 100,000 IDs with 16 ASCII characters each |
| `WideText4MiB` | 64 IDs with 65,536 ASCII characters each |

The timed operation includes server execution, transfer, decoding and validation on
open connections. Divide the row count by the mean duration in seconds to estimate
rows per second. Compare managed allocations separately. The wide case materializes
strings. To measure chunked reads, use the
[sequential text benchmark](large-result-reads.md#performance-notes).

## Authentication expiry and error details

If query discovery or an update returns `Unauthenticated`, a shared stateless source invalidates
the rejected bearer token. The operation still fails; DotRocks does not replay it. The next
independent call authenticates again. A source that has begun a transaction, or a dedicated
connection that permits session mutation, never silently replaces its session: recreate it after
session loss. Existing result tickets and streams are not restarted. `NotFound` is not treated
as authentication expiry, because it can describe other missing server resources.

RPC errors retain their status code. For deliberate troubleshooting, inspect
`exception.Data["DotRocks.ServerMessage"]`: it contains up to 4096 characters of server detail
with control characters, line separators, and format characters removed. It can contain
sensitive data; it is excluded from the normal exception message and `ToString()`, as are remote
trailers and inner exceptions.

Flight timeouts bound query discovery and result streaming separately; the streaming budget
covers the entire enumeration, including consumer delays. This differs from the SQL protocol's
per-row-fetch timeout. Choose a sufficient Flight timeout for the whole scan.
