---
title: Read contract views
description: Query Tracon's run data directly with your own SQL or an EF Core keyless entity, through a versioned, read-only view instead of the internal tables.
slug: reference/read-views
---

Use `runs_v1` to join run status and cost with your application's SQL data. It is
an opt-in, versioned, read-only view. Use `GET /api/runs` for HTTP access; avoid
coupling reports to Tracon's internal table structure.

```mermaid
flowchart LR
    accTitle: Where runs_v1 sits
    accDescr: Tracon's store layer writes the runs table; the runs_v1 view reads it and is queried either by your own raw SQL or by an EF Core keyless entity, alongside the existing HTTP API path for writes and paged reads.
    S["Tracon's store layer<br/>(writes)"] --> T["runs table"]
    T --> V["runs_v1 view<br/>(read-only, versioned)"]
    V --> Q["Your own SQL"]
    V --> E["EF Core keyless entity"]
    T --> A["GET /api/runs<br/>(paged, HTTP)"]
```

## What the view is

`runs_v1` is a plain SQL view over the `runs` table, published as an **opt-in**
migration set on all three SQL providers: PostgreSQL, SQL Server, and SQLite.

```csharp
builder.AddTracon()
       .UsePostgreSql(o =>
       {
           o.ConnectionString = connectionString;
           o.EnableReadViews = true;
       });
```

`UsePostgreSql` comes from the `Tracon.PostgreSql` package, which the `Tracon` meta package does not include: `dotnet add package Tracon.PostgreSql --prerelease`.

The equivalent setting exists on `TraconSqlServerOptions.EnableReadViews` and
`TraconSqliteOptions.EnableReadViews`. It defaults to `false`<!-- claim:option TraconSqliteOptions.EnableReadViews=false -->: a deployment
that never turns it on pays nothing for it, and never sees a `runs_v1` object in
its database.

When the deployment applies the schema in its own step, name the set there too:
`tracon migrate --provider <provider> --connection <connection-string> --read-views`,
with `--schema` or `--table-prefix` when the application changes the default (see the
[CLI guide](/guides/cli/#storage-options-give-the-tool-what-your-application-has)).

| Provider | Object name |
|---|---|
| PostgreSQL | `{schema}.runs_v1` (default schema `tracon`) |
| SQL Server | `{schema}.runs_v1` (default schema `tracon`) |
| SQLite | `{prefix}runs_v1` (default prefix `tracon_`, no separating dot) |

## Columns

| Column | Type | Notes |
|---|---|---|
| `run_id` | uuid / uniqueidentifier / text | |
| `tenant_id` | text | Not filtered — see [It is not a tenant boundary](#it-is-not-a-tenant-boundary) |
| `agent_name` | text | |
| `session_id` | text | `NULL` for a run with no session. On SQL Server it compares by code point (`Latin1_General_BIN2`), so a join to a column of another collation, such as one with your database's case-insensitive default, needs an explicit `COLLATE` on one side: `ON v.session_id = t.session_id COLLATE Latin1_General_BIN2` keeps the match exact, `ON v.session_id COLLATE DATABASE_DEFAULT = t.session_id` ignores case again |
| `status` | smallint | The numeric `RunStatus` value; stable, never renumbered |
| `status_name` | text | The `RunStatus` name (`"Completed"`, `"Failed"`, …) so you never hand-write the mapping |
| `started_at`, `completed_at` | timestamp | UTC; `completed_at` is `NULL` while a run is in progress |
| `is_streaming` | boolean | |
| `input_tokens`, `output_tokens`, `cached_input_tokens`, `reasoning_tokens`, `total_tokens` | bigint | `cached_input_tokens` is counted **inside** `input_tokens`, not in addition to it |
| `cache_write_input_tokens`, `cache_write_long_input_tokens` | bigint | Input tokens the provider wrote into its prompt cache, by the entry's time to live (short, long). Counted **inside** `input_tokens`; `NULL` when no write was reported, and on every row written before these columns existed |
| `input_cost`, `output_cost`, `cached_input_cost`, `cache_write_cost` | decimal | The raw priced terms; `NULL` when pricing is undefined |
| `total_cost` | decimal | See [Reading `total_cost`](#reading-total_cost) below |
| `cost_currency` | text | Populated whenever `total_cost` is |
| `error_type` | text | The raw error type string; `NULL` for a run that has not failed |
| `model_provider` | text | The provider that actually answered; `NULL` for a row written before this column existed |
| `input_price_per_mtok`, `output_price_per_mtok`, `cached_input_price_per_mtok`, `cache_write_price_per_mtok`, `cache_write_long_price_per_mtok` | decimal | The unit price (per million tokens) applied when the run completed — a price snapshot, `NULL` when the price was unknown or when the run's tokens were priced at more than one model. Rates, not amounts: they are never part of `total_cost` |
| `cost_includes_other_models` | boolean | `true` when another model (a summarizer, a loop judge, an embedding) spent part of the run's usage, each share priced at its own model — the unit prices are then `NULL`; `false` for a one-model run; `NULL` when not known, and on every row written before this column existed |
| `culture` | text | The [culture](/concepts/agents/#culture-keyed-instructions) the run was requested with, such as `tr-TR`; `NULL` when none was requested, and on every row written before this column existed |

Everything here is metadata or a value derived from metadata. No conversation
content, tool argument, tool result, or file content is ever in scope for this or
any future view — those columns are protected at rest and stay reachable only
through the HTTP API and `IRunStore`.

## Reading `total_cost`

`total_cost` sums every priced term (`input_cost`, `output_cost`,
`cached_input_cost`, `cache_write_cost`) with one rule that matters: **`NULL` is not zero.**

- If pricing was never resolved for the run (an unpriced code agent, for example),
  all four terms are `NULL` and `total_cost` is `NULL` — the run has no known cost,
  which is a different fact than "this run cost nothing."
- If at least one term is populated, `total_cost` sums the populated terms.
- `cached_input_cost` and `cache_write_cost` are terms of their own, not parts of
  `input_cost`: the charge for cached and for written tokens is taken out of the input
  charge and billed there. Add all four, never only the first two.

This is the value `IRunStore.GetStatisticsAsync` reports for the same run —
querying the view and reading the API give you the same number, because both read
the same underlying columns with the same null-preserving rule.

On SQLite the view is a convenience for a query tool, not the exact amount. The
cost and price columns of `runs` are text there, and the view casts `cached_input_cost`
and the five unit prices to `REAL` so that they stay numbers, as they were when the view
was first published. Its `total_cost` is a `REAL` sum of the four terms, and a sum of
`REAL` values can differ from the API's in the last digits. Read the exact amount from
`IRunStore` or from the table's own columns. The SQLite migration that made these columns text
replaces `runs_v1`, and SQLite refuses to drop a view that another view reads from: drop a view of your own
that is built on `runs_v1` before that upgrade and create it again after
([Persistence](/getting-started/persistence/)).

`total_cost` is the **token** cost. What a run reported beyond tokens (a workflow function
node's or a tool's speech characters, render seconds) is a separate total, `nonTokenCost` on
`GET /api/runs/{runId}`, and the view does not carry it. Read it from the API when you need
the whole spend.

## It is not a tenant boundary

`runs_v1` carries `tenant_id` as a plain column. It does **not** filter by tenant.
A query against the view with no `WHERE tenant_id = ...` clause returns every
tenant's rows, in a single multi-tenant deployment. Add your own tenant filter —
the same way you would against any other multi-tenant table you own.

## EF Core: a keyless entity

Map the view as a keyless entity — it has no primary key you should rely on for
change tracking, and you are not writing through it:

```csharp
public sealed class TraconRun
{
    public Guid RunId { get; set; }
    public string TenantId { get; set; } = default!;
    public string AgentName { get; set; } = default!;
    public string? SessionId { get; set; }
    public short Status { get; set; }
    public string StatusName { get; set; } = default!;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public bool IsStreaming { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedInputTokens { get; set; }
    public long? CacheWriteInputTokens { get; set; }
    public long? CacheWriteLongInputTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public long? TotalTokens { get; set; }
    public decimal? InputCost { get; set; }
    public decimal? OutputCost { get; set; }
    public decimal? CachedInputCost { get; set; }
    public decimal? CacheWriteCost { get; set; }
    public decimal? TotalCost { get; set; }
    public string? CostCurrency { get; set; }
    public string? ErrorType { get; set; }
}

modelBuilder.Entity<TraconRun>()
    .HasNoKey()
    .ToView("runs_v1", "tracon");
```

Three things to keep in mind:

- **`.ToView(...)` never appears in your own `dotnet ef migrations add` output.**
  Tracon's migration creates the view; your own migration history stays
  untouched. This is why the two migration steps never conflict — see
  [Two migration steps, one order that matters less than you think](/guides/ef-core/#two-migration-steps-one-order-that-matters-less-than-you-think).
- **Your own query still needs the tenant filter** — the view does not apply one
  (above).
- **Retention deletes rows out from under the view.** If a retention policy
  deletes an old run, it disappears from `runs_v1` too — the view reflects the
  table's current contents, not a separate archive.

## The compatibility rule

`runs_v1` is a **published contract**: once shipped, it never loses a column,
renames a column, or narrows a column's type. Adding a column is always safe and
does not require a new version. A change that would break an existing consumer
ships as `runs_v2` instead, and `runs_v1` keeps working for at least one major
version afterward.

## Read next

- [Two connection planes — EF Core and Tracon](/guides/ef-core/) — sharing a connection pool, and what an EF `DbContext` does not get
- [Observability](/guides/observability/) — run statistics through the HTTP API, the same numbers this view reads
- [Choose a migration strategy](/guides/production/#choose-a-migration-strategy) — `AutoApplyMigrations` and running `tracon migrate` as its own deploy step
