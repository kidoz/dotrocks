# EF Core entity mapping

A reference for mapping entities to StarRocks tables with the DotRocks EF Core provider. It
covers mapped entity categories, model validation rules, migration table-shape APIs, and
fixes for validation errors.

> Authoritative API surface lives in the
> [README EF Core section](https://github.com/kidoz/dotrocks#entity-framework-core). This
> article expands it with mapping rules and examples. When the two disagree, the README and
> source win.

For what the provider translates once the model is mapped, see
[EF Core query translation](ef-core-queries.md).

`starRocks.ServerVersion(...)` records version metadata and service-provider cache identity
only. It does not change SQL generation or transport capability policy. For the native
transport's explicit capability override, configure `Server Compatibility Level` in the
connection string; it is separate from EF's version metadata.

## Model Validation Timing

**DotRocks validates the entire mapped model the first time the model is built — not at
`SaveChanges`.** The model is built lazily on first use: your first query, your first
`context.Model` access, even DI resolving `DbContextDependencies`. If any mapped entity
violates the write-safety rules, the whole `DbContext` fails to initialize and *every*
operation throws, including read-only `Where(...)` queries that never touch the offending
table.

The validator that enforces this is
[`DotRocksModelValidator`](https://github.com/kidoz/dotrocks/blob/main/src/DotRocks.EntityFrameworkCore/Infrastructure/DotRocksModelValidator.cs).

```text
System.NotSupportedException: DotRocks EF Core requires explicit non-generated values;
configure property 'MonthlyMetricSummary.Id' with ValueGeneratedNever().
   at DotRocks.EntityFrameworkCore.Infrastructure.DotRocksModelValidator.ValidateProperty(...)
   ...
   at MetricsService.GetMonthlySummaryAsync(...)   // a read-only query!
```

The model is the problem, not the query. Fix the mapping.

## Two kinds of mapped entity

Every mapped entity falls into one of these categories.

| | Writable entity | Read-only / query entity |
|---|---|---|
| EF key | Primary key — single-column or composite | **No key** (`HasNoKey()`) |
| Use for | Tables you `INSERT`/`UPDATE`/`DELETE` via `SaveChanges` | Aggregates, reports, anything you only read |
| StarRocks model | PRIMARY KEY table | DUPLICATE / AGGREGATE / UNIQUE / external catalog |
| Validation applied | Full write-safety rule set | Skipped entirely (see below) |
| `SaveChanges` | Supported (one row per call) | Not supported — query only |

The validator's first check is decisive: if `FindPrimaryKey()` returns `null`, the entity is
treated as read-only and **all** write-safety checks are skipped. `HasNoKey()` is therefore
the escape hatch for any table that does not fit the writable shape.

### Decision rule (use this first)

```
Do you call SaveChanges for this entity?
├─ No  → map it HasNoKey().  Done. No other restriction applies.
└─ Yes → it must be a StarRocks PRIMARY KEY table whose EF key matches the table's
         PRIMARY KEY columns (single-column or composite), scalar properties only,
         ValueGeneratedNever() on every property, no navigations, no
         complex/binary/concurrency/generated columns.
```

## Read-only / query entities

Use this mapping for reports, aggregates, and any StarRocks table you never write.

```csharp
public sealed class MonthlyMetricSummary
{
    public long EntityId { get; set; }
    public int Year { get; set; }
    public int Month { get; set; }
    public decimal TotalAmount { get; set; }
    public string UnitCode { get; set; } = string.Empty;
}

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<MonthlyMetricSummary>(entity =>
    {
        entity.HasNoKey();                              // <- opts out of write-model validation
        entity.ToTable("monthly_metric_summary");
        // Optional: entity.ToView("...") for a StarRocks view, or no table at all for
        // FromSqlRaw-only projection types.
    });
}
```

Now queries work and the context initializes:

```csharp
var summary = await context.Set<MonthlyMetricSummary>()
    .Where(row => row.EntityId == entityId && row.UnitCode == unitCode)
    .ToListAsync(cancellationToken);
```

Keyless entities do not support change tracking, identity resolution, or `SaveChanges`. If
you later need to write the table, it must satisfy the writable rules below.

> **Mapping a result that has no table** (e.g. a `FromSqlRaw` DTO): map it
> `HasNoKey()` and either `ToView(...)`/`ToTable(...)` to name the source, or leave it
> table-less and only materialize it through `FromSqlRaw`/`SqlQuery`.

## Writable entities

A writable entity maps to a StarRocks **PRIMARY KEY** table and must satisfy every rule the
validator enforces. Violating any one throws at model-build time.

| Requirement | Why | Enforced by |
|---|---|---|
| Explicit primary key — single-column or composite | The key columns drive `UPDATE`/`DELETE` conditions (one condition per key column) and must match the StarRocks `PRIMARY KEY` columns | `FindPrimaryKey()` (keyed = writable) |
| Explicit table-shape annotations, when supplied, declare `PRIMARY KEY` with the same ordered store column names as the EF key | Rejects explicitly conflicting table models or physical keys | Key-model and ordered store-key validation |
| Inheritance shares one table (`TPH`) | Writable `TPT` and `TPC` hierarchies are unsupported and fail at model build; a derived table must never inherit another table's write-safety metadata | Mapping-strategy validation |
| `ValueGeneratedNever()` on every property | DotRocks does not materialize server-generated values; keys are client-generated | `ValueGenerated != Never` |
| Scalar properties only — no navigations | No FK/JOIN/cascade semantics are modeled | `GetNavigations()/GetSkipNavigations()` |
| No alternate keys, foreign keys, or check constraints | StarRocks enforces none of them, so a migration could only drop them silently | `GetKeys()`, `GetForeignKeys()`, `GetCheckConstraints()` |
| No complex/owned types | Not supported by the write pipeline | `GetComplexProperties()`, `IsOwned()` |
| No concurrency tokens / row versions | OLTP-style concurrency is not emulated | `IsConcurrencyToken` |
| No default/computed SQL | DotRocks does not emit generated DDL/values | `GetDefaultValueSql()/GetComputedColumnSql()` |
| No `byte[]` / `UInt128` / `binary` / `varbinary` | EF binary mapping is not verified end to end | property CLR/store-type check |

`HasStarRocksPrimaryKey(...)` is optional when mapping an existing table. `HasKey(...)`
and explicit non-generated values remain sufficient; the application must ensure the actual
table uses the matching StarRocks `PRIMARY KEY`. Model validation does not inspect the
database. An explicit `DUPLICATE KEY` or `UNIQUE KEY` annotation on a keyed entity, or a
`PRIMARY KEY` annotation with mismatched columns or order, is still rejected.

For a `TPH` hierarchy, put any `HasStarRocksPrimaryKey(...)` annotation on the root entity; every
derived entity uses the same table and ordered store key. Conflicting table-shape annotations
on a derived entity are rejected. Writable `TPT` and `TPC` mappings are rejected even when
each table declares `PRIMARY KEY`; use independent entities when separate tables are needed.

### Complete writable example

```csharp
public sealed class Widget
{
    public long Id { get; set; }          // single-column key
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public decimal Price { get; set; }
}

protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.Entity<Widget>(entity =>
    {
        entity.HasKey(w => w.Id);                       // single column
        entity.Property(w => w.Id).ValueGeneratedNever();   // client-generated
        entity.Property(w => w.Name).ValueGeneratedNever();
        entity.Property(w => w.IsActive).ValueGeneratedNever();
        entity.Property(w => w.Price).HasPrecision(20, 4).ValueGeneratedNever();

        entity.ToTable("widget");

        // Migration table shape (see next section). Writable tables must be PRIMARY KEY.
        entity.HasStarRocksPrimaryKey("Id")
              .HasStarRocksHashDistribution(buckets: 8, "Id")
              .HasStarRocksReplicationNum(3);
    });
}
```

### Runtime migration serialization

StarRocks has no verified database-wide migration lock. `Database.Migrate()` and
`MigrateAsync()` therefore fail explicitly by default when EF requests the migration lock.
Generate a migration script for a serialized deployment, or hold an external lock across
all processes and instances for the entire migration, and declare that policy:

```csharp
optionsBuilder.UseStarRocks(connectionString,
    starRocks => starRocks.ExternallySerializedMigrations());

// The deployment coordinator must already hold its external lock before this call.
await context.Database.MigrateAsync(cancellationToken);
```

`ExternallySerializedMigrations()` does not acquire or release that external lock. A
process-local semaphore alone cannot coordinate multiple application instances. History
reads use independent, credential-preserving clones of the configured connection, including
Flight SQL connections; custom connections must implement `ICloneable` with equivalent
credentials and transport configuration and return a new closed connection.

### Composite primary keys

A writable entity may declare a multi-column key. If configuring `HasStarRocksPrimaryKey`,
pass the same store columns in the same order; `UPDATE` and `DELETE` emit one `WHERE` condition per key
column, and `Find`/`FindAsync` takes the key values in the declared order.

```csharp
modelBuilder.Entity<TenantWidget>(entity =>
{
    entity.HasKey(w => new { w.TenantId, w.Id });        // composite key
    entity.Property(w => w.TenantId).HasColumnName("tenant_id").ValueGeneratedNever();
    entity.Property(w => w.Id).ValueGeneratedNever();
    entity.ToTable("tenant_widget");
    entity.HasStarRocksPrimaryKey("tenant_id", "Id")
          .HasStarRocksHashDistribution(buckets: 8, "tenant_id", "Id");
});

var widget = await context.TenantWidgets.FindAsync(tenantId, id);   // key order: TenantId, Id
```

### Writing: one row per `SaveChanges`

StarRocks rejects a second DML against a table already written in the same transaction
(error `5303`). Save one row per `SaveChanges` call, or use Stream Load for bulk.

```csharp
context.Widgets.Add(new Widget { Id = 101, Name = "prod-a", IsActive = true, Price = 9.99m });
await context.SaveChangesAsync();   // INSERT one row

var widget = await context.Widgets.FirstAsync(w => w.Id == 101);
widget.IsActive = false;
await context.SaveChangesAsync();   // UPDATE ... WHERE Id = @p — separate call
```

`SaveChanges` inside a user transaction works. StarRocks has no `SAVEPOINT`, so EF savepoints
are disabled, and DotRocks does not perform OLTP-style affected-row concurrency checks. For
set-based changes use `ExecuteUpdate` / `ExecuteDelete` — see
[Bulk updates and deletes](ef-core-queries.md#bulk-updates-and-deletes). For bulk ingestion use
Stream Load — see the README and the `DotRocks.Samples.StreamLoad` sample.

## Table-shape configuration for migrations

These fluent extensions live in `Microsoft.EntityFrameworkCore` (namespace import is the EF
one) and annotate the entity for the **migrations** SQL generator. Writable model validation
checks explicit key-model annotations against the EF store keys but permits existing-table
mappings without them. The DDL defaults remain `DUPLICATE KEY`, hash distribution by the key
columns, **one** bucket, and `replication_num = 1`. To create a writable `PRIMARY KEY` table
through migrations, configure `HasStarRocksPrimaryKey(...)` explicitly; omitting it does not
change the migration default or infer a table-shape annotation from `HasKey(...)`.

| API | Emits | Notes |
|---|---|---|
| `HasStarRocksDuplicateKey(params cols)` | `DUPLICATE KEY (...)` | Read-only model; pair with `HasNoKey()` entities |
| `HasStarRocksPrimaryKey(params cols)` | `PRIMARY KEY (...)` | Optional for existing tables; required to generate `PRIMARY KEY` DDL |
| `HasStarRocksUniqueKey(params cols)` | `UNIQUE KEY (...)` | |
| `HasStarRocksHashDistribution(int buckets, params cols)` | `DISTRIBUTED BY HASH (...) BUCKETS n` | `buckets` must be `> 0` |
| `HasStarRocksRandomDistribution(int buckets = 1)` | `DISTRIBUTED BY RANDOM BUCKETS n` | Clears hash-distribution columns; `buckets` must be `> 0`; `DistributedRandomly(int buckets)` is a shorthand alias |
| `HasStarRocksSortKey(params cols)` | `ORDER BY (...)` | Uses store column names; `HasSortKey(params cols)` is a shorthand alias |
| `HasStarRocksProperty(string name, string value)` | Adds a `PROPERTIES` entry | Property names and values are validated against quote injection |
| `HasStarRocksReplicationNum(int n)` | `PROPERTIES("replication_num" = "n")` | `n` must be `> 0`; overrides a custom `replication_num` property |

Migration scaffolding emits the canonical `HasStarRocks*` names, not the short aliases.
The column names passed here are **store column names** (the actual table columns), and they
must exist on the entity's table — the validator rejects unknown columns. When several
entities map to the same table, their table-shape annotations must not conflict.

```csharp
// A read-only DUPLICATE KEY table created by migrations and queried via a keyless entity.
modelBuilder.Entity<EventRow>(entity =>
{
    entity.HasNoKey();
    entity.ToTable("event_log");
    entity.HasStarRocksDuplicateKey("EventTime", "SourceId")
          .HasStarRocksHashDistribution(buckets: 16, "SourceId")
          .HasStarRocksReplicationNum(3);
});
```

Migrations are conservative: create database (`IF NOT EXISTS`), create/drop table, and the
EF history table. Column add/drop/alter/rename, rename table, indexes, FK, defaults,
computed columns, `DROP DATABASE`, and idempotent scripts are **not** generated.

Two more things travel with a created table:

- `HasData` seed rows. The migration's `InsertData`, `UpdateData`, and `DeleteData`
  operations carry literal values rather than parameters, and each row is its own
  single-statement command. StarRocks refuses a second write to a table inside one
  transaction, so the commands run transaction-suppressed like every other migration
  command.
- Table and column comments (`HasComment`). They are emitted as `COMMENT` in
  `CREATE TABLE`: a column comment after the nullability, the table comment after the key
  clause, which is where StarRocks accepts it. A comment changed after the table exists is
  an `AlterTable` operation and is refused.

```csharp
modelBuilder.Entity<Region>(entity =>
{
    entity.ToTable("regions", table => table.HasComment("Sales regions"));
    entity.Property(region => region.Name).HasComment("Display name");
    entity.HasData(
        new Region { Id = 1, Name = "EMEA" },
        new Region { Id = 2, Name = "APAC" });
});
```

## Validation error catalog (fix by symptom)

Every message below is thrown by `DotRocksModelValidator` at model-build time. The fix is in
`OnModelCreating`.

| Message contains | Cause | Fix |
|---|---|---|
| `does not support owned entity type` | `OwnsOne/OwnsMany` mapping | Flatten owned data into scalar columns, or don't map it |
| `must contain scalar properties only; navigations are not supported` | A reference/collection navigation on a keyed entity | Remove the navigation; model relationships by querying with explicit keys |
| `must contain scalar properties only; complex properties are not supported` | `ComplexProperty(...)` | Flatten into scalar columns |
| `does not support alternate keys` / `foreign keys` / `check constraints` | `HasAlternateKey`, a relationship without navigations (`HasOne<T>().WithMany()`), or `HasCheckConstraint` | Remove it; StarRocks cannot enforce it, so enforce the rule in application code |
| `does not support index ...` | `HasIndex`, or an index EF creates for a foreign key | Remove it; StarRocks has no equivalent of an EF index. A bloom filter is a table property (`HasStarRocksProperty`), not an EF index |
| `does not support sequence ...` | `HasSequence` | Remove it; generate the values in the application |
| `does not support stored procedure ...` | `InsertUsingStoredProcedure`, `UpdateUsingStoredProcedure`, or `DeleteUsingStoredProcedure` | Remove the mapping; `SaveChanges` writes with `INSERT` / `UPDATE` / `DELETE` |
| `does not support concurrency token property` | `IsConcurrencyToken()` / `IsRowVersion()` | Remove it; DotRocks does not emulate OLTP concurrency |
| `requires explicit non-generated values; configure ... ValueGeneratedNever()` | A property left as DB-generated (default for keys) | Call `.ValueGeneratedNever()` on the property |
| `does not support generated/default SQL` | `HasDefaultValueSql()` / `HasComputedColumnSql()` | Remove it; set values in code |
| `does not support property type ...` (binary) | `byte[]`, `UInt128`, or `binary`/`varbinary` store type | Avoid EF binary mapping; use ADO.NET `GetBytes` if you must read bytes |
| `migrations do not support StarRocks table key model` | Invalid value on the `KeyModel` annotation | Use `HasStarRocksDuplicateKey/PrimaryKey/UniqueKey` |
| `cannot use unknown store column ... in the StarRocks ... clause` | Key/distribution column name not on the table | Use the actual store column name |
| `require at least one non-empty ... column` | Empty/blank column list | Pass real column names |
| `require ... bucket count / replication number ... greater than zero` | Non-positive `buckets`/`replicationNum` | Pass a value `> 0` |
| `do not support conflicting ... annotations on shared table` | Two entities on one table disagree on table shape | Make the annotations identical, or split the tables |

## Related analyzer diagnostics

`DotRocks.Analyzers` flags several of these mapping mistakes at **build time**, before the
runtime throw — treat them as the early-warning version of the catalog above:

| Code | Severity | Flags |
|---|---|---|
| `DTR0002` | Warning | EF writable key without `ValueGeneratedNever()` |
| `DTR0003` | Warning | Unsupported `binary` / `varbinary` mapping |

All EF analyzers default to **Warning** so they surface early without breaking multi-provider
builds. To turn a rule into a hard build error for a project, add to `.editorconfig`:

```ini
dotnet_diagnostic.DTR0002.severity = error
```

The runtime `DotRocksModelValidator` always rejects these configurations regardless of analyzer
severity. (`DTR0008`, which flagged composite primary keys, was retired when composite keys
became supported.)

## Mapping checklist

When mapping or debugging an entity for DotRocks, verify in order:

1. **Is it ever written via `SaveChanges`?** If not → `HasNoKey()` and stop. This resolves
   most `NotSupportedException` model-build failures.
2. If written: `HasKey` (single-column or composite) matching the StarRocks `PRIMARY KEY`
   columns, `ValueGeneratedNever()` on **every** property, no
   navigations/complex/owned/concurrency/generated/binary members, and no index, sequence,
   or stored-procedure mapping.
3. Existing writable tables may omit `HasStarRocksPrimaryKey(...)`; use it to generate
   `PRIMARY KEY` migration DDL. Explicit table keys must match the EF key. Read-only
   tables may use `HasStarRocksDuplicateKey/UniqueKey(...)` with `HasNoKey()`.
4. Distribution/key columns are real **store column names** and exist on the table.
5. Writes are one row per `SaveChanges`; set-based changes go through
   `ExecuteUpdate` / `ExecuteDelete`, and bulk ingestion through Stream Load.
6. Remember validation is whole-model and up-front: a single bad entity breaks read-only
   queries on unrelated tables. Fix the mapping, not the query.
