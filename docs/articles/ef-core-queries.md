# EF Core query translation

A reference for what the DotRocks EF Core provider translates to StarRocks SQL: the LINQ
operators and BCL members it recognizes, the NULL semantics that differ from other providers,
the raw-SQL entry points, and the query shapes it deliberately refuses.

> Authoritative behavior lives in the translators under
> [`src/DotRocks.EntityFrameworkCore/Query`](https://github.com/kidoz/dotrocks/tree/main/src/DotRocks.EntityFrameworkCore/Query)
> and is pinned by `DotRocksTranslatorTests`, `DotRocksJoinAndAggregateQueryTests`,
> `DotRocksRawSqlQueryTests`, and `DotRocksExecuteUpdateDeleteTests`. This article mirrors that
> source. When the two disagree, the source wins.

For mapping entities to tables, see [EF Core entity mapping](ef-core-entity-mapping.md).

## Translated LINQ surface

| Area | Translates | Notes |
|---|---|---|
| Filtering | `Where`, comparison operators, `&&` / `\|\|`, nullable comparisons | Captured scalars render as `@`-prefixed placeholders named after the variable, with values carried in `DbParameter`s |
| Sets | `Contains` over a constant or parameter collection | Emits `IN (...)` |
| Ordering / paging | `OrderBy`, `ThenBy`, `OrderByDescending`, `Skip`, `Take`, `Distinct` | See the `LIMIT`/`OFFSET` note below |
| Execution | `FirstOrDefaultAsync`, `SingleAsync`, `ToListAsync`, `CountAsync`, `AnyAsync` | |
| Strings | `StartsWith`, `EndsWith`, `Contains`; `+` and `string.Concat` | `LIKE` with backslash-escaped wildcards; StarRocks rejects an `ESCAPE` clause, so none is emitted. Concatenation becomes `CONCAT()`; see [String concatenation](#string-concatenation) |
| Aggregates | `Min`, `Max`, `Sum`, `Average`, plus conditional aggregation | See [Conditional aggregation](#conditional-aggregation) |
| Grouping | `GroupBy` with key projection, `HAVING` predicates | |
| Joins | `Join`, `GroupJoin`/`SelectMany` + `DefaultIfEmpty`, cross joins | `INNER JOIN` / `LEFT JOIN` / `CROSS JOIN` |
| Math | `Abs`, `Ceiling`, `Floor`, `Sqrt`, `Exp`, `Log`, `Sign`, `Pow` | → `abs`, `ceil`, `floor`, `sqrt`, `exp`, `ln`, `sign`, `power` |
| Date/time members | `Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`, `DayOfYear`, `.Date` | → `year()` … `dayofyear()`, `date()`; `DateOnly` supports the date components |
| Date/time arithmetic | `AddYears` … `AddSeconds` | → `years_add` … `seconds_add` (plain-argument form, no `INTERVAL` syntax); `DateOnly` supports years/months/days |
| Extrema | `EF.Functions.Greatest`/`Least`, `Math.Max`/`Math.Min`, inline-collection `Max()`/`Min()` | → `greatest()` / `least()`; see [NULL semantics](#greatest--least-and-mysql-null-semantics) |
| Projection | Anonymous objects and simple DTOs | |
| Set-based writes | `ExecuteUpdate`, `ExecuteDelete` | Single-table `UPDATE` / `DELETE` without a table alias; see [Bulk updates and deletes](#bulk-updates-and-deletes) |

Two translation families fall back to EF's normal "could not be translated" failure:
all `Math.Round` overloads and the
`AddX(double)` overloads with a fractional constant (the StarRocks `*_add` functions take a
whole-number count). A count that is only known at execution time — a parameter, including an
`int` variable, which EF passes as a `double` parameter, or a column — is guarded with
`assert_true`, so a fractional value or one outside StarRocks's `INT` count range fails the query
on the server with a clear message instead of being truncated or producing `NULL`. Whole-number
`AddMinutes` and `AddSeconds` constants outside that range are decomposed into a `days_add` plus
an in-range remainder, preserving valid large operations such as `AddSeconds(3_000_000_000d)`.

`Math.Round` is evaluated on the client only where EF permits client projection; it is
unsupported inside server predicates. [.NET defaults to midpoint-to-even rounding](https://learn.microsoft.com/dotnet/api/system.math.round),
whereas the [StarRocks 4.1.6 implementation](https://github.com/StarRocks/starrocks/blob/4.1.6/be/src/exprs/math_functions.cpp)
rounds halfway values away from zero. StarRocks also accepts [negative digit counts](https://docs.starrocks.io/docs/sql-reference/sql-functions/math-functions/round/)
that .NET rejects. A live check on StarRocks 4.1.6 returned `3`, `-3`, `130`, and `140` for
`ROUND(CAST(2.5 AS DOUBLE))`, `ROUND(CAST(-2.5 AS DOUBLE))`,
`ROUND(CAST(125 AS DOUBLE), -1)`, and `ROUND(CAST(135 AS DOUBLE), -1)`.
Use explicit SQL when StarRocks rounding semantics are desired.

### Temporal precision

Constants that EF inlines into SQL (`EF.Constant(...)`, or an inline array in `Contains`) use the
StarRocks literal forms: `DATE '…'`, `DATETIME '…'` with microsecond precision, and a plain
quoted string for `TimeOnly`. EF's default `TIMESTAMP '…'` and `TIME '…'` forms are not StarRocks
syntax. DotRocks rounds both literals and bound parameters to the nearest microsecond, with
ties going forward. This matches the default six-digit behavior of StarRocks Connector/J 1.1.1.
DotRocks applies the same rule regardless of session SQL mode. Rounding can advance the date
or wrap a `TimeOnly` to midnight. Rounding past year 9999 throws `DotRocksPrecisionLossException`.

When the exact boundary matters, align it before building the query. For example, a row stored
at `.123456` falls outside a range starting at `.1234561`. Rounding the start down and using
`>=` would include that row. For an inclusive range, use a strict lower comparison when the
start falls between microseconds. The upper bound can always be truncated.

```csharp
var start = fromTime.AddTicks(-(fromTime.Ticks % TimeSpan.TicksPerMicrosecond));
var end = toTime.AddTicks(-(toTime.Ticks % TimeSpan.TicksPerMicrosecond));
var query = context.Events.Where(e => e.OccurredAt <= end);
query = fromTime == start
    ? query.Where(e => e.OccurredAt >= start)
    : query.Where(e => e.OccurredAt > start);
```

### `LIMIT` before `OFFSET`

StarRocks rejects a bare `OFFSET`. A `Skip` without a `Take` therefore emits a synthetic
unbounded limit:

```sql
SELECT `m`.`id`
FROM `measurements` AS `m`
ORDER BY `m`.`id`
LIMIT 9223372036854775807
OFFSET @p
```

### Null-valued parameters

When a captured parameter is `null`, an `==` / `!=` comparison against it is rewritten to
`IS NULL` / `IS NOT NULL` instead of a `= NULL` comparison that would never match.

### String concatenation

`+` and `string.Concat` between strings translate to `CONCAT()`. StarRocks, like MySQL,
evaluates `+` between strings as numeric addition: a live check on StarRocks 4.1.6 returned
`NULL` for `'John' + ' ' + 'Doe'` and `3` for `'1' + '2'`. A nullable operand is wrapped in
`COALESCE(x, '')`, so it concatenates as the empty string as it does in C# rather than making
the whole result `NULL`:

```sql
// context.Widgets.Where(w => w.Name + w.Description == "ab")
SELECT `w`.`id`
FROM `widgets` AS `w`
WHERE CONCAT(`w`.`name`, COALESCE(`w`.`description`, '')) = 'ab'
```

## `Greatest` / `Least` and MySQL NULL semantics

Both the EF-standard relational overloads (params array, any argument count) and the DotRocks
2–4 argument overloads translate to the native functions, as do `Math.Max`/`Math.Min` and
inline-collection `Max()`/`Min()`:

```csharp
using Microsoft.EntityFrameworkCore;

var rows = await context.Measurements
    .Where(m => EF.Functions.Greatest(m.LastSeenAt, m.LastReportedAt) >= since)
    .ToListAsync(cancellationToken);
// WHERE greatest(`m`.`last_seen_at`, `m`.`last_reported_at`) >= @since

var largest = await context.Measurements
    .Select(m => new[] { m.SensorA, m.SensorB, m.SensorC }.Max())
    .ToListAsync(cancellationToken);
// SELECT greatest(`m`.`sensor_a`, `m`.`sensor_b`, `m`.`sensor_c`)
```

> **NULL semantics differ from PostgreSQL and SQL Server.** StarRocks follows MySQL:
> `greatest()`/`least()` return `NULL` when **any** argument is `NULL`. PostgreSQL and SQL
> Server ignore NULL arguments. A query migrated verbatim from Npgsql will silently drop rows
> whose comparison columns are nullable.

DotRocks does not offer a NULL-ignoring variant — the translation encodes MySQL semantics in
its nullability annotations, and hiding the difference behind a helper would make the emitted
SQL harder to reason about. Where you need PostgreSQL-style behavior, write it explicitly:

```csharp
EF.Functions.Greatest(
    m.LastSeenAt ?? DateTime.MinValue,
    m.LastReportedAt ?? DateTime.MinValue)
// greatest(COALESCE(`m`.`last_seen_at`,     TIMESTAMP '0001-01-01 00:00:00.0000000'),
//          COALESCE(`m`.`last_reported_at`, TIMESTAMP '0001-01-01 00:00:00.0000000'))
```

`EF.Functions.Greatest`/`Least` throw `InvalidOperationException` when invoked on the client —
they exist only to be translated.

## Conditional aggregation

`Sum` over a conditional expression translates to `SUM(CASE WHEN ... END)`, `??` over an
aggregate result to `COALESCE(...)`, and `Math.Abs` to `abs(...)`. Several measures therefore
compute in one grouped query over one scan, instead of one round trip per measure:

```csharp
var totals = await context.Measurements
    .Where(m => m.DeviceId == deviceId)
    .GroupBy(m => 1)
    .Select(group => new
    {
        Inbound = Math.Abs(
            group.Sum(m => m.Kind == "input" ? (decimal?)m.Value : null) ?? 0),
        Outbound = group.Sum(m => m.Kind == "output" ? (decimal?)m.Value : null) ?? 0,
    })
    .SingleAsync(cancellationToken);
```

```sql
-- @deviceId='7'
SELECT abs(COALESCE(SUM(CASE
    WHEN `m0`.`kind` = 'input' THEN `m0`.`value`
END), 0.0)) AS `Inbound`, COALESCE(SUM(CASE
    WHEN `m0`.`kind` = 'output' THEN `m0`.`value`
END), 0.0) AS `Outbound`
FROM (
    SELECT `m`.`kind`, `m`.`value`, 1 AS `Key`
    FROM `measurements` AS `m`
    WHERE `m`.`device_id` = @deviceId
) AS `m0`
GROUP BY `m0`.`Key`
```

One scan, both measures. The constant discriminators (`'input'`, `'output'`) are inlined as
literals because they are constants in the expression tree; the captured `deviceId` becomes a
parameter named after the variable.

Project the conditional to a **nullable** value type (`(decimal?)m.Value : null`). That is the
shape EF recognizes as `SUM(CASE WHEN ...)`; a non-nullable `: 0` branch sums zeros instead of
skipping rows, which changes `AVG` and `COUNT`-style measures.

## Raw SQL

Every EF-standard raw-SQL entry point works and parameterizes captured values automatically —
no hand-built `DotRocksParameter` objects are needed.

| Form | Use for |
|---|---|
| `DbSet<T>.FromSql($"... {value} ...")` | Entity materialization, interpolated |
| `DbSet<T>.FromSqlRaw("... {0} ...", value)` | Entity materialization, positional placeholders |
| `Database.SqlQuery<T>($"... {value} ...")` | Scalar or DTO results outside the model |
| `Database.ExecuteSqlRawAsync(...)` | Commands that return no rows |

```csharp
var rows = await context.Measurements
    .FromSql($"SELECT * FROM measurements WHERE device_id = {deviceId} AND kind = {kind}")
    .ToListAsync(cancellationToken);
// SELECT * FROM measurements WHERE device_id = @p0 AND kind = @p1
```

Interpolated values become parameters, not inlined literals — the interpolation is captured as
a `FormattableString`, so this is safe against injection. That safety applies to the EF raw-SQL
APIs only: string interpolation assigned to `DotRocksCommand.CommandText` is flagged by
analyzer `DTR0009`, since ADO.NET has no equivalent capture. See [Analyzers](analyzers.md).

A result type materialized only through raw SQL is mapped `HasNoKey()` — see
[Mapping a result that has no table](ef-core-entity-mapping.md#read-only--query-entities).

## Bulk updates and deletes

`ExecuteUpdate` / `ExecuteDelete` translate to StarRocks `UPDATE ... SET ... WHERE ...` and
`DELETE FROM ... WHERE ...`. StarRocks allows no alias on the target table and takes bare column
names in `SET`, so DotRocks emits the statement without the alias EF Core's default generator
uses, and the target table's columns unqualified:

```csharp
string label = "archived";
int updated = await context.Measurements
    .Where(m => m.DeviceId == deviceId && m.Kind == "input")
    .ExecuteUpdateAsync(setters => setters
        .SetProperty(m => m.Label, label)
        .SetProperty(m => m.Value, m => m.Value + 1), cancellationToken);
// UPDATE `metrics`.`measurements`
// SET `label` = @p, `value` = `value` + 1
// WHERE `device_id` = @deviceId AND `kind` = 'input'

int deleted = await context.Measurements
    .Where(m => m.Value > threshold)
    .ExecuteDeleteAsync(cancellationToken);
// DELETE FROM `metrics`.`measurements`
// WHERE `value` > @threshold
```

Setter values are parameterized (`@p`) even when they are constants. An unfiltered
`ExecuteUpdate`/`ExecuteDelete` emits `WHERE TRUE`, which is how StarRocks spells "every row";
the `WHERE` clause is never omitted. The returned count is the server's affected-row count.

What StarRocks accepts depends on the table's key model. DotRocks does not check the table type
on the client; a statement the server refuses fails with a `DotRocksException` and no rows change.

| Table model | `ExecuteUpdate` | `ExecuteDelete` |
|---|---|---|
| `PRIMARY KEY` | Any predicate over the table's columns | Any predicate; returns the affected-row count |
| `DUPLICATE KEY`, `AGGREGATE KEY`, `UNIQUE KEY` | Rejected by StarRocks | Only `column op value` conditions joined by `AND` (`=`, `!=`, `<`, `<=`, `>`, `>=`, `IN`, `NOT IN`); key columns only on aggregate and unique tables; the count is reported as `0` |

DotRocks refuses these shapes with a `NotSupportedException` before any SQL is sent: joins,
subqueries (including a correlated `Any`/`Contains` over another entity), `Distinct`, `GroupBy`,
`OrderBy`, `Skip`, and `Take`. EF Core rewrites `OrderBy`/`Take` into `WHERE key IN (SELECT ...)`,
and the unqualified column names StarRocks DML requires could bind to the wrong table inside such
a subquery, so it is refused rather than guessed at. Use `Database.ExecuteSql` for those
statements. The server-side rule that a table may be written once per transaction (error 5303)
applies to these statements exactly as it does to `SaveChanges`.

## Not translated

These fail explicitly rather than degrading to client evaluation or approximate SQL:

- `ExecuteUpdate` / `ExecuteDelete` over joins, subqueries, `Distinct`, `GroupBy`, `OrderBy`,
  `Skip`, or `Take` — see [Bulk updates and deletes](#bulk-updates-and-deletes).
- `EnsureCreated` / `EnsureDeleted` (`DTR0005`) — use migrations.
- Navigations on keyed entities — the model validator rejects them outright, so there is
  nothing to `Include`. Model relationships by joining explicitly on key columns.
- Owned entity types (`OwnsOne`/`OwnsMany`), for keyed and keyless entities alike.

## See also

- [EF Core entity mapping](ef-core-entity-mapping.md)
- [Getting started](getting-started.md)
- [Connection strings](connection-strings.md)
- [Analyzers](analyzers.md)
