# Stream Load

StarRocks Stream Load ingests data over HTTP into a table. DotRocks exposes it through
`DotRocksStreamLoadClient` for single-request loads (CSV and JSON) and through
`DotRocksStreamLoadTransaction` for two-phase transactional loads.

> The authoritative API surface lives in
> [`src/DotRocks.Data/Loading/`](https://github.com/kidoz/dotrocks/blob/main/src/DotRocks.Data/Loading/).
> This article mirrors the public type shapes. When the two disagree, the source wins.

## The client

`DotRocksStreamLoadClient` is `IDisposable` and takes a DotRocks connection string. It
separates the SQL query transport (port 9030) from the Stream Load HTTP transport (the FE
web port, default 8030), configured via `Stream Load Endpoint`:

```csharp
using DotRocks.Data.Loading;

using var client = new DotRocksStreamLoadClient(
    "Server=starrocks.example.com;Port=9030;User ID=loader;Password=secret;"
    + "Stream Load Endpoint=https://starrocks.example.com:8030;"
    + "Stream Load Redirect Origins=https://be1.example.com:8040,https://be2.example.com:8040"
);
```

HTTPS is enforced by default. See [Security](security.md#stream-load-transport-security)
for the credential-forwarding rules.

Only the configured endpoint origin is trusted by default. FE-to-BE redirects require
`Stream Load Redirect Origins` to list each trusted BE origin (scheme, host, and port).
No wildcard hosts are accepted. An origin allowlist entry does not permit TLS downgrades
or bypass the address checks described in the security article.

The endpoint may be a host name or an IP literal, including an IPv6 literal with an optional
zone id (`http://[fd00:ec2::254]:8030`, `http://[fe80::1%25eth0]:8030`). Because you supplied
it, its own address is never refused by those address checks; they apply to the hosts that a
redirect leads to.

## Loading CSV

```csharp
await using Stream csv = File.OpenRead("events.csv");
DotRocksStreamLoadResult result = await client.LoadCsvAsync(
    "warehouse",
    "events",
    csv,
    new DotRocksStreamLoadOptions
    {
        Label = "events_20260626", // idempotency label
        Columns = "id,name,created_at",
        RowDelimiter = "\\n",
    }
);
```

A non-success status throws `DotRocksStreamLoadException`, so a returned `result` always
has `IsSuccess == true` — see [Interpreting the result](#interpreting-the-result).

The payload stream is uploaded with **no in-memory buffering** — it is streamed directly
to the server. A non-seekable stream can follow an early redirect before its body has been
read. After any body read starts, replay requires a seekable stream; otherwise the redirect
fails explicitly. A seekable stream is rewound to its original position.

## Loading JSON

```csharp
await using Stream json = File.OpenRead("events.json");
DotRocksStreamLoadResult result = await client.LoadJsonAsync(
    "warehouse",
    "events",
    json,
    new DotRocksStreamLoadOptions { StripOuterArray = true, JsonPaths = "[\"$.id\",\"$.name\"]" }
);
```

## Gzip compression

CSV payloads can be gzip-compressed on the fly to reduce upload bandwidth. DotRocks
streams the payload through a `GZipStream` (never buffering it whole), so the request uses
chunked transfer encoding. Gzip is **CSV-only** — setting `Compression = Gzip` for a JSON
load throws `NotSupportedException`.

```csharp
new DotRocksStreamLoadOptions { Compression = DotRocksStreamLoadCompression.Gzip }
```

## Load options

`DotRocksStreamLoadOptions` is a mutable POCO; all properties are optional.

| Property | Type | Default | Notes |
|---|---|---|---|
| `Label` | `string?` | auto `dotrocks_<guid>` | Idempotency label — StarRocks rejects a duplicate, so a resend cannot double-load. |
| `Columns` | `string?` | null | Column mapping expression. |
| `Where` | `string?` | null | Row filter expression. |
| `ColumnSeparator` | `string?` | null | CSV separator (escaped, e.g. `\t`, `\x01`). |
| `RowDelimiter` | `string?` | null | CSV row delimiter (escaped, e.g. `\n`). |
| `StrictMode` | `bool?` | null | StarRocks strict mode. |
| `MaxFilterRatio` | `double?` | null | 0.0–1.0; `NaN` rejected. |
| `Timeout` | `TimeSpan?` | null | Server load timeout; must be > `Zero`. Not a client request deadline. |
| `StripOuterArray` | `bool?` | null | JSON only. |
| `JsonPaths` | `string?` | null | JSON only. |
| `Partitions` | `IReadOnlyList<string>?` | null | Each non-empty, no `,`. |
| `Compression` | `DotRocksStreamLoadCompression` | `None` | `Gzip` is CSV-only. |

Header values are validated to contain no CR/LF (header injection prevention), and
partition names must not be empty or contain `,`.

## Interpreting the result

`DotRocksStreamLoadResult` carries the parsed StarRocks response:

| Property | Type | Notes |
|---|---|---|
| `Status` | `string` | StarRocks status string. |
| `Message` | `string?` | Server message. |
| `Label` | `string?` | Load label. |
| `NumberTotalRows` | `long` | Rows observed. |
| `NumberLoadedRows` | `long` | Rows loaded. |
| `NumberFilteredRows` | `long` | Rows filtered/rejected. |
| `NumberUnselectedRows` | `long` | Rows excluded. |
| `LoadBytes` | `long` | Bytes processed. |
| `LoadTimeMilliseconds` | `long` | Server-reported load duration. |
| `ErrorUrl` | `Uri?` | Absolute URL for rejected-row details. |
| `TransactionId` | `long?` | StarRocks transaction id, when present. |
| `Sequence` | `int?` | Transaction load sequence. |
| `IsSuccess` | `bool` | `Success`, `OK`, or publish-timeout. |
| `IsPublishTimeout` | `bool` | Data was written but visibility publish timed out (rows become queryable slightly later). |

A non-success server status never reaches the caller as a result: `LoadCsvAsync` and
`LoadJsonAsync` throw a `DotRocksStreamLoadException` carrying the status and the HTTP
status code, plus either the parsed result (when the server returned a parseable
non-success status) or the raw response body (`ResponseBody`, when the HTTP status indicates
failure or a 2xx response cannot be parsed) — whichever the failure produced. A returned result always has
`IsSuccess == true`; the one outcome worth checking explicitly is `IsPublishTimeout` —
the data was written, visibility just lags.

Read parsed server diagnostic details from `exception.Result`, or inspect `exception.ResponseBody`
when no result could be parsed. The exception message does not include server-supplied status,
message text, or response bodies. Malformed JSON, duplicate property names
(including different casing), invalid field types, and overflowing numeric fields raise a
sanitized `DotRocksStreamLoadException`. Numeric strings and unknown fields remain supported.

For a 2xx parse failure, `HttpStatusCode` and `ResponseBody` are preserved and `Result` is null.
The load may already have committed: reconcile its label and outcome before retrying. The client
does not retry the request or classify this failure as transient.

Response bodies are limited to 1 MiB, including error responses and chunked responses.
An oversized body raises a sanitized exception and is discarded. The load outcome remains
unknown, so reconcile by label before retrying.

## Timeouts and cancellation

The default HTTP transport has no overall request timeout. `Connection Timeout` bounds each
HTTP connection attempt; pass a `CancellationToken` with your own deadline to bound upload,
redirects, and response reading. This also applies to ordinary CSV/JSON loads. The load and
transaction timeout options are sent to StarRocks and do not impose client-side deadlines.
Cancellation still raises `OperationCanceledException`; a dispatched transaction commit can
instead be reported as in doubt, as described below. Cancellation does not prove the load failed.
The effective label, including an automatically generated one, is available on
`DotRocksStreamLoadException.Label`. On cancellation it is available through
`exception.Data["DotRocks.StreamLoad.Label"]`; the cancellation exception type and token are
preserved. Transport errors have sanitized messages and no raw inner exception. These failures
are never automatically retried. An explicit stable label is still useful across process restarts.

Server timeout headers round positive fractional seconds up, so a sub-second timeout is sent
as one second. Values above `Int32.MaxValue` seconds are rejected. User-supplied HTTP header
values must be printable ASCII; invalid values fail before dispatch with the option name.
Encode separators using the StarRocks header escape syntax. Database and table path segments
reject controls, slashes, backslashes, and standalone `.` or `..`.

## Transactional Stream Load (two-phase)

For exactly-once ingestion across multiple loads, use a Stream Load transaction:
`begin → load(s) → prepare → commit`. The transaction is a state machine
(`Active → Prepared → Committed`, with `RolledBack` / `Failed` / `CompletionInDoubt`
states). Await each operation before starting the next one on the same transaction. An
overlapping call throws `InvalidOperationException` before sending an HTTP request.
A failed load or prepare still allows rollback; an in-doubt completion cannot be
retried or rolled back. Other operations on the wrong state throw `InvalidOperationException`.

```csharp
using var client = new DotRocksStreamLoadClient(connectionString);
DotRocksStreamLoadTransaction txn = await client.BeginTransactionAsync(
    "warehouse",
    "events",
    new DotRocksStreamLoadTransactionOptions { Label = "events_txn_001" }
);

try
{
    await using Stream batch1 = File.OpenRead("events-1.csv");
    await txn.LoadCsvAsync(batch1);

    await using Stream batch2 = File.OpenRead("events-2.csv");
    await txn.LoadCsvAsync(batch2);

    await txn.PrepareAsync();
}
catch
{
    await txn.RollbackAsync();
    throw;
}

// A dispatched commit failure can be in doubt; reconcile it by label instead of rolling back.
await txn.CommitAsync();
```

`BeginTransactionAsync` copies the label, table mode and timeouts before its first await.
Changing the options later leaves the active transaction and its request headers unchanged.

The transaction is not disposable, and nothing rolls it back implicitly. Call
`RollbackAsync()` on failure (as above) so the label's loads are discarded immediately
instead of lingering until the server's idle timeout expires.

StarRocks carries the database and table names of a transaction in HTTP headers, so both
must be printable ASCII, like every other header value; DotRocks rejects any other name
before sending anything. A single load puts the names in the request path and accepts names
outside ASCII.

### Transaction options

`DotRocksStreamLoadTransactionOptions` — `Label` is **required**:

| Property | Type | Default | Notes |
|---|---|---|---|
| `Label` | `string?` | — | **Required.** Throws if blank. |
| `IsMultiTable` | `bool` | `false` | Loads multiple tables. Requires StarRocks 4.0+; rejected on earlier versions. |
| `Timeout` | `TimeSpan?` | null | PREPARE → PREPARED. |
| `IdleTimeout` | `TimeSpan?` | null | Idle-rollback timeout. |
| `PreparedTimeout` | `TimeSpan?` | null | PREPARED → COMMITTED. |

### Multi-table transactions

Set `IsMultiTable = true` to load into more than one table within one transaction. This is
a StarRocks 4.0+ capability — DotRocks probes the server version once (lazily) and rejects
the begin on earlier lines. Each `LoadCsvAsync`/`LoadJsonAsync` overload takes an explicit
table name for multi-table use.

If version detection fails or returns an unrecognized version, the server enforces support.
That unknown outcome is cached for the client lifetime, and concurrent multi-table begins share
one probe. Recreate the client to probe again after changing the server or connectivity. A probe
interrupted by cancellation is retried on a later begin.

### In-doubt transactions

If the commit request is dispatched but the transport fails (or the server returns a
non-success), the transaction's outcome is **unknown**: the data may or may not be
committed. DotRocks throws `DotRocksStreamLoadTransactionInDoubtException` in that case,
carrying the label so you can reconcile with the server. This is deliberately not
silently retried.

## See also

- [Security](security.md) — Stream Load transport security and SSRF defense
- [Connection strings](connection-strings.md) — `Stream Load Endpoint` and related keywords
- [Observability](observability.md) — Stream Load metrics
- [`StreamLoad` sample](https://github.com/kidoz/dotrocks/blob/main/samples/DotRocks.Samples.StreamLoad/Program.cs)
- [`StreamLoadTransaction` sample](https://github.com/kidoz/dotrocks/blob/main/samples/DotRocks.Samples.StreamLoadTransaction/Program.cs)
