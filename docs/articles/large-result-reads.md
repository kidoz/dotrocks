# Reading large results

StarRocks is an analytical engine, so queries that return millions of rows are normal. This
article covers how DotRocks streams them, what bounds memory and time, which transport to use,
and the things DotRocks deliberately does **not** offer — with the StarRocks behavior behind
each decision.

> The authoritative behavior lives in
> [`DotRocksDataReader`](https://github.com/kidoz/dotrocks/blob/main/src/DotRocks.Data/DotRocksDataReader.cs)
> and the protocol result types. This article mirrors them; when the two disagree, the source
> wins.

## Default row streaming

`ExecuteReaderAsync` returns as soon as the column metadata arrives. By default, each `ReadAsync` then
decodes one row. The connection can read several small packets into a reusable 16 KiB
buffer in one operation. Memory use depends on the **widest single row** and the fixed
buffer size. It stays bounded as the number of rows grows.

```csharp
await using var command = connection.CreateCommand();
command.CommandText = "SELECT event_time, event_name FROM events WHERE tenant_id = @tenant";
command.Parameters.Add(new DotRocksParameter { ParameterName = "tenant", Value = tenantId });

await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
while (await reader.ReadAsync(cancellationToken))
{
    // The previous row is released here; nothing accumulates.
    Process(reader.GetDateTime(0), reader.GetString(1));
}
```

This is enforced, not just intended: a live test scans 100,000 rows and asserts both that
opening the reader allocates almost nothing and that the whole drain stays under a per-row
allocation ceiling while retaining nothing afterwards.

## Stream a large field

For a single command using the native SQL transport, pass `CommandBehavior.SequentialAccess`
to read wide rows through a buffer that grows to at most 16 KiB and is reused across rows.
After small rows the reader can also use the connection’s 16 KiB read-ahead buffer.
This works for text and server-prepared queries.
Use `GetStream` or `GetBytes` for binary columns and `GetTextReader` or `GetChars` for text.

```csharp
await using var reader = await command.ExecuteReaderAsync(
    CommandBehavior.SequentialAccess, cancellationToken);
while (await reader.ReadAsync(cancellationToken))
{
    if (await reader.IsDBNullAsync(0, cancellationToken))
        continue;

    await using var field = reader.GetStream(0);
    await field.CopyToAsync(destination, 8192, cancellationToken);
}
```

Read columns in increasing ordinal order and move forward through each field. Dispose the
field stream before advancing. The reader skips unread bytes when you move to the next
column or row. Going backwards on a streamed row throws `InvalidOperationException`.
Rows that fit in the buffer may be decoded immediately. Use the default mode for random access.

If you never use a wide column, leave it out of the `SELECT` list. Skipping a streamed
field saves decoding and allocations, but the server still sends the bytes and the reader
must drain them. For example, a list view that shows only IDs can request `SELECT id`
and fetch the text separately when someone opens a record.

`GetValue`, `GetString`, `GetFieldValue<T>` and requesting the character count with a null
`GetChars` buffer materialize the value. Read into a non-null buffer for bounded memory.
A null `GetBytes` buffer can report binary length directly. The logical packet size limit still
applies to the entire row. Batches retain their buffered behavior.

## Time is bounded per fetch, not per query

`CommandTimeout` applies to **each row fetch**, re-armed as the reader advances. A stalled
server fails the read. A long scan that keeps producing rows can continue. Sequential
field reads re-arm the timeout when fetching more data. A contiguous read that fits
in the current field buffer copies the bytes directly without restarting the timer.
Command and batch timeout values range from 0 to 4,294,967 seconds. Zero disables the timer.

`DbCommand.Cancel()` works while rows are being read, and the token passed to `ReadAsync`
cancels an in-flight fetch. A timed-out or cancelled read leaves the connection mid-stream, so
it is retired rather than returned to the pool.

Abandoning a reader early (leaving the `await using` block before the last row) drains the
remaining rows so the connection stays poolable, but that drain is bounded by the same command
timeout — it will retire the connection rather than block for the rest of a huge result set.

## Choosing a transport

| | MySQL protocol (`DotRocks.Data`) | Arrow Flight SQL (`DotRocks.FlightSql`) |
|---|---|---|
| StarRocks requirement | Any supported version | 3.5.1+, with `arrow_flight_port` set on **both** FE and BE |
| Wire format | Row-oriented text (or binary when prepared) | Columnar Arrow record batches |
| Surface | Full ADO.NET, EF Core, Dapper | Async ADO.NET, raw `RecordBatch`, EF Core via its `DbConnection` |
| Best for | General queries, writes, anything portable | Wide analytical scans where decode cost dominates |

Start with the native SQL driver. For a large numeric scan, try consuming Arrow record
batches directly. A batch exposes typed columns, so an application can read integers
without parsing text or requesting a separate object for each value. The Flight ADO.NET
adapter still visits individual rows, and calling `GetString` on either transport still
creates .NET strings. For wide text that you can process in chunks, also measure native
`SequentialAccess`.

Compare all three paths on your deployment with the
[transport benchmark](arrow-flight-sql.md#compare-transport-throughput). Row count,
column types, server execution time and network conditions all affect the result.

## What DotRocks deliberately does not offer

These are not gaps waiting to be filled; StarRocks does not provide the underlying capability,
and offering an API that implied otherwise would be misleading.

- **No fetch size / server-side cursor.** StarRocks does not implement the MySQL
  `COM_STMT_FETCH` command, so there is no server-side cursor to page through. Results are
  pushed as a continuous row stream, backpressured only by TCP. A `FetchSize` property would
  have nothing to bind to.
- **No parallel endpoint fan-out for Flight SQL.** StarRocks returns exactly one endpoint per
  query, so there is nothing to parallelize across. The Flight win is columnar transport, not
  distributed reads.
- **`net_buffer_length` and related MySQL tuning knobs do nothing.** StarRocks documents them
  as accepted for client compatibility only.

To bound a result set, use `LIMIT` (with keyset pagination if you need to resume), or set the
server-side `sql_select_limit` session variable as a safety valve against an accidental full
scan.

## Extracting very large data sets

When the goal is to move a large table somewhere else rather than process rows in .NET, the
server-side unload path is usually better than reading through a client:
`INSERT INTO FILES(...)` writes Parquet or CSV directly to object storage, and StarRocks has
recommended it since 3.2. DotRocks can issue that statement like any other, but reading the
resulting files is the caller's job — this is an extraction pipeline, not a `DbDataReader`
acceleration.

## Performance notes

To measure the cost of a wide column, run the following against a local StarRocks instance
from the repository root.

```bash
just bench-server '*WideTextStreamingBenchmarks*'
```

The benchmark runs on an open connection. `SkipText` and `ReadText` request the same
64 rows with 64 KiB of ASCII text each. `SkipText` checks the IDs and drains the text.
`ReadText` also decodes and verifies every character. `SelectIdsOnly` asks the server
for the same IDs without generating or transferring the 4 MiB of text. The difference
includes server execution time. For a separate in-memory measurement of the driver,
run `just bench '*StreamTextFieldAsync*'`.

- Each row costs roughly 425 bytes of allocation for a narrow three-column row: the decoded
  value array, one box per primitive, and copies of strings and byte arrays. The row's wire
  buffer is pooled and recycled, so it does not add to that.
- Prefer the typed accessors (`GetInt64`, `GetString`, …) over `GetValue` and the indexers,
  which return `object`.
- Reading by column name is a dictionary lookup built once per result set, so it is no longer
  proportional to column count — but reading by ordinal still avoids the lookup entirely.
- The `MaterializeRows` benchmark guards this path's per-row allocation in CI; see the
  [build and test section](https://github.com/kidoz/dotrocks#build-and-test) of the README for
  how the performance budgets are enforced.

## See also

- [Arrow Flight SQL](arrow-flight-sql.md) — the columnar transport and its security model
- [Stream Load](stream-load.md) — the ingestion counterpart to this article
- [Observability](observability.md) — the metrics and spans emitted while reading

## Closing an unfinished reader

Closing or disposing a streaming reader allows at most one second to drain remaining rows,
even with an infinite command timeout. A shorter command deadline still applies. If draining
fails or exceeds that bound, DotRocks closes the socket instead of returning it to the pool.
Consume all rows when connection reuse matters.

`DotRocksBatch` buffers all result sets before returning its reader. Its memory use grows with
the total rows in the batch; use separate streaming commands for large results. Batch execution
does not currently emit the individual-command activity and metrics. `SingleResult` exposes
the first result set and `SingleRow` exposes at most its first row. Both flags still execute
all commands in the batch.

## Date and parameter boundaries

StarRocks can return year-zero dates, outside `System.DateTime`'s range. Reading such a value
raises `DotRocksUnsupportedFeatureException` from the value accessor, without treating the row
as a malformed packet or discarding the connection. Select `CAST(column AS STRING)` to preserve
the server value. On the tested StarRocks 4.1.6 binary protocol, a year-zero `DATE` is sent as
SQL NULL; use the text protocol or a string cast when this distinction matters.

SQL `DateTime` parameters preserve their calendar fields and do not convert `Kind` to UTC;
StarRocks DATE/DATETIME values have no timezone. `DateTimeOffset`, `TimeSpan`, `char`, and enums
are not accepted implicitly. Convert them explicitly to a supported representation with the
semantics your schema requires.
