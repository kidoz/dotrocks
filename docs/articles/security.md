# Security

DotRocks handles network transport, credentials, and untrusted server-provided bytes, so
security is a first-class concern. This article covers the security-relevant settings and
behaviors you should know to configure DotRocks safely.

> For the maintainer-facing threat model and full policy, see
> [`SECURITY.md`](https://github.com/kidoz/dotrocks/blob/main/SECURITY.md). This article is
> the user-facing companion.

## Three transports, three security stories

DotRocks uses separate network paths, each with its own security controls:

| Transport | Port | Purpose | TLS control |
|---|---|---|---|
| SQL query protocol (MySQL wire) | 9030 | Queries, transactions, parameterized commands | `Ssl Mode`, `Trust Server Certificate`, `Ssl Revocation Check` |
| Stream Load (HTTP) | 8030 | Bulk ingestion | HTTPS endpoint URL, `Allow Insecure Stream Load`, redirect vetting |
| Arrow Flight SQL (gRPC, optional `DotRocks.FlightSql` package) | 9408 (FE) / 9419 (BE) | Columnar analytical reads | `grpc+tls`/`https` schemes, `AllowInsecureTransport` opt-in for plaintext, endpoint allowlisting (`AllowedEndpointAddresses`) before tickets/credentials are forwarded |

Secure each one independently. A `Required` SQL TLS mode does **not** protect Stream Load
or Flight SQL unless those endpoints are also TLS. See
[Arrow Flight SQL](arrow-flight-sql.md) for the Flight transport's full security model.

## SQL protocol TLS

See [Connection strings](connection-strings.md#tls-modes) for the full `DotRocksSslMode`
reference. The essentials:

- **Default is `Preferred`** — use TLS when the server advertises support, otherwise
  continue in plaintext. This preserves compatibility with plaintext-only servers but
  permits active downgrade. Set `Ssl Mode=Required` to require TLS and certificate validation:

  ```ini
  Server=starrocks.example.com;User ID=app;Ssl Mode=Required
  ```

- **Certificate validation is on by default.** The server certificate is validated against
  the system trust store and the hostname is checked. Leave `Trust Server Certificate=false`
  in production.
- **`Trust Server Certificate=true`** disables chain and hostname validation. It is only
  valid with `Ssl Mode=Required` (the combination is rejected otherwise). Use it only for
  private/self-signed CAs in trusted environments, and **never** across an untrusted
  network — any certificate an on-path attacker presents would be trusted.
- **`Ssl Revocation Check`** defaults to `Offline` (cached CRLs, no blocking fetch). Set it
  to `Online` for a high-security deployment that must fail on a revoked certificate.

### Private CA / self-signed certificate

The recommended path is to install the private CA in the OS trust store so normal
validation works. If that is not possible:

```csharp
var builder = new DotRocksConnectionStringBuilder(connectionString)
{
    SslMode = DotRocksSslMode.Required,
    TrustServerCertificate = true, // last resort; disables chain + hostname validation
};
```

See the [`SecureConnection` sample](https://github.com/kidoz/dotrocks/blob/main/samples/DotRocks.Samples.SecureConnection/Program.cs).

### Fail-closed enum validation

An unrecognized `Ssl Mode` value — including an out-of-range numeric string such as
`Ssl Mode=3` or an undefined typed-enum value — is **rejected**. It never silently falls
back to plaintext. The same applies to `Ssl Revocation Check`. A security setting cannot
reach negotiation as an unknown value.

## Stream Load transport security

Stream Load sends **Basic authentication** (user + password) over HTTP. To keep
credentials off the wire in cleartext, DotRocks enforces HTTPS by default.

- The Stream Load endpoint must use `https://`, **or** you must explicitly set
  `Allow Insecure Stream Load=true` for a trusted local test server. An HTTP endpoint
  without that opt-in is rejected at construction.
- **Basic credentials are only forwarded over HTTPS** (or when insecure load is opted in).
  An HTTPS→HTTP redirect is refused even when insecure load is allowed, since it would
  forward credentials in cleartext.
- Redirects can receive credentials only at the configured endpoint origin or an exact origin
  listed in `Stream Load Redirect Origins`. List trusted BE origins explicitly, including
  their scheme and port; a public HTTPS host alone does not establish trust.

```csharp
using var client = new DotRocksStreamLoadClient(
    "Server=starrocks.example.com;User ID=loader;Password=secret;"
    + "Stream Load Endpoint=https://starrocks.example.com:8030"
);
```

See [Stream Load](stream-load.md) for the loading API.

## Stream Load redirect vetting (SSRF defense)

StarRocks may redirect a Stream Load from the FE to a BE node. Because the redirect target
is server-chosen, DotRocks treats it as untrusted and vets it to prevent
**Server-Side Request Forgery** and credential forwarding.

Every outbound connection — the initial request and each redirect hop — is routed through
a connect-time gate that:

- **Resolves the host once and connects the socket to exactly that vetted address.** This
  closes the DNS-rebinding gap: a host cannot resolve to a benign address for validation
  and an internal address for the actual connect.
- **Refuses** loopback, link-local (including the `169.254.169.254` cloud-metadata
  endpoint), multicast, unspecified, and IPv6 unique-local targets (which covers the IPv6
  `fd00:ec2::254` cloud-metadata endpoint) — unless the configured endpoint is itself
  loopback (single-node / local development).
- **Normalizes IPv4-mapped IPv6** literals (e.g. `::ffff:169.254.169.254`) so the IPv4
  range checks still apply.
- **Fails closed** on DNS resolution failure: the load fails rather than connecting to an
  unvetted target.
- **Rejects** unsupported redirect schemes, embedded user info, and TLS downgrades.
- **Rejects** origins outside the configured endpoint and `Stream Load Redirect Origins`
  before sending another request, even when their addresses are publicly routable.

The **configured endpoint host is operator-supplied and trusted**, so it is exempt from
vetting — only server-chosen redirect hosts are checked.

## Credential redaction and secret hygiene

Passwords and connection strings are kept out of every observable surface by design:

| Surface | Behavior |
|---|---|
| `DotRocksConnection.ConnectionString` getter | Password omitted entirely |
| `DotRocksConnectionStringBuilder.ToString()` | Password redacted as `***` |
| Connection-pool key `ToString()` | Password redacted |
| Exception messages and `ToString()` | No password, connection string, SQL text, or parameter values |
| Telemetry spans and metrics | No SQL text, parameters, credentials, or usernames (see below) |

SQL server errors have a generic `DotRocksException.Message`. Error codes and SQLSTATE remain
available as structured fields. `ServerMessage` is explicit diagnostic access to untrusted server
text: it may contain SQL and parameter values even after control characters, line separators,
and format characters are removed. Do not log it or destructure it into ordinary exception
logs. Stream Load similarly exposes response
details only through its diagnostic properties. Endpoint queries and fragments are omitted from
redacted connection strings because they can carry tokens.

Load credentials from configuration, environment variables, or a secret store — never
inline them in source. The [DTR0012 analyzer](analyzers.md) flags a literal password
embedded in a connection string.

## What telemetry never emits

DotRocks emits OpenTelemetry tracing and metrics, but the instrumentation is deliberately
hardened against leaking secrets or inflating cardinality. It **never** emits:

- Raw SQL text, query literals, or parameter values
- Connection strings, passwords, or usernames
- Table identifiers or database-object names beyond the connection's `Database`
- Server hostnames (a configured host may be tenant-bearing)
- Unbounded server-controlled strings (SQLSTATE values are validated to a 5-character ANSI
  form before use as a tag)

See [Observability](observability.md) for the full metric and span reference.

## Reporting a vulnerability

Report security issues **privately** via GitHub's
[private vulnerability reporting](https://github.com/kidoz/dotrocks/security/advisories/new),
not a public issue. Include the affected version, a description, and reproduction steps.

## See also

- [Connection strings](connection-strings.md)
- [Stream Load](stream-load.md)
- [Observability](observability.md)
- [`SECURITY.md`](https://github.com/kidoz/dotrocks/blob/main/SECURITY.md)

## SQL session isolation and parameter quoting

Pooled SQL connections are retired after detected session mutations, including impersonation,
SQL prepared-statement controls, and temporary-table DDL. Shared Flight data sources reject
these mutations before dispatch; use a dedicated Flight connection for session changes.

Each command runs exactly one statement. StarRocks executes every `;`-separated statement of a
query even though DotRocks never negotiates `CLIENT_MULTI_STATEMENTS`, and the driver reads back
a single result. Command text that carries a second statement therefore fails with a
`NotSupportedException` before anything is sent; a single terminating `;` followed only by
whitespace or comments is accepted. If a response still reports further results, the command
fails and the connection is retired rather than returned to the pool with unread responses.

The same scan, and the session-isolation check, follow the StarRocks lexer rather than MySQL's:
`--` and `/* */` are comments, but `#` is not. StarRocks discards `#`, a backslash outside
string literals, ASCII control characters, and characters outside the Basic Multilingual Plane,
then parses what follows as SQL, so `#USE db` changes the current database and
`SELECT 1 #; USE other` is two statements.

The client parameter lexer follows the tested default StarRocks string-literal syntax: single
and double quotes support backslash escapes and doubled delimiters; backtick identifiers use
doubled backticks. Alternative SQL modes that change quoting semantics are not modeled.

Protocol metadata packets (handshake, authentication, and column definitions) are limited to
64 KiB before allocating their bodies; each column/parameter definition block is limited to
4 MiB in total. Result rows retain the 64 MiB logical-packet bound.
Wire decimal values are limited to 128 bytes before arbitrary-precision parsing; the public
`DotRocksDecimal` parser remains available for application-managed values.

Arrow Flight SQL has no smaller client-side limit. StarRocks sizes record batches by row count,
so DotRocks accepts Flight messages up to the largest buffer the .NET runtime can allocate
(2 GiB), like Arrow's own Flight client. Results stream one batch at a time, but a malicious or
broken endpoint can make a single batch cost that much memory, which is one more reason to
connect only to trusted Flight endpoints.

Stream Load destination checks reject every IPv4 and IPv6 special-purpose block that is not
globally reachable: shared-address space, link-local, discard-only, documentation, benchmarking,
the IETF protocol assignments, and the deprecated site-local block, among others. The RFC 1918
private ranges stay allowed because real backend nodes commonly use them; the IPv6 unique-local
range does not, because cloud metadata endpoints live there. An address embedded in a NAT64
(well-known or local-use) or 6to4 address is classified by that embedded address. These checks
follow the [IANA IPv4 special-purpose registry](https://www.iana.org/assignments/iana-ipv4-special-registry/),
the [IANA IPv6 special-purpose registry](https://www.iana.org/assignments/iana-ipv6-special-registry/),
and the address formats in [RFC 6052](https://www.rfc-editor.org/rfc/rfc6052),
[RFC 8215](https://www.rfc-editor.org/rfc/rfc8215), and [RFC 3056](https://www.rfc-editor.org/rfc/rfc3056).
