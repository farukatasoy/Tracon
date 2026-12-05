-- Read contract views, third definition. Opt-in via
-- TraconSqlServerOptions.EnableReadViews.
--
-- `cost_includes_other_models` is a column of `runs` (0067_run_cost_other_models.sql): true when
-- the run's usage includes tokens another model spent, each share priced at its own model.
-- Such a run carries no unit prices, and without the marker a reader could not tell it from a
-- run whose model has no price. It is APPENDED at the end of the list -- adding a column is
-- free, and the existing ones keep their name, order and type. It is a marker, not an amount:
-- `total_cost` does not sum it. The earlier definitions are applied migrations and stay as
-- they were; this one is the whole definition of the view.
--
-- Rules:
--   * A published view never loses a column, renames a column, or narrows a
--     column's type. Adding a column is free. A breaking change ships as a
--     NEW view (runs_v2), the old one keeps working for at least one major
--     version.
--   * Metadata and derived values only. No ProtectedColumn ever enters a view.
--   * NOT a tenant boundary: tenant_id travels unfiltered. Filtering is the
--     consumer's own query's job (see docs-site/.../reference/read-views.md).
--   * Read-only. Writing goes through the store interfaces, never the view.
--
-- 🚨 CREATE (OR ALTER) VIEW must be the ONLY statement in its batch. This
-- migration is sent together with the __migrations ledger INSERT in a single
-- round trip (MigrationRunner.ApplyOneAsync), which would violate that
-- rule directly -- so the view definition is wrapped in EXEC(N'...'), which
-- opens its own batch. Every single quote inside the dynamic SQL is doubled.
--
-- ReadViewColumnSetTests and ReadViewCostTermTests (Tracon.Sql.Shared.UnitTests)
-- read this file's TEXT (no database) and enforce the markers below; the
-- markers stay valid whether or not the text sits inside EXEC(N'...').
EXEC(N'
CREATE OR ALTER VIEW {schema}.runs_v1 AS
SELECT
    -- runs_v1: columns BEGIN
    id                    AS run_id,
    tenant_id,
    agent_name,
    session_id,
    status,
    -- status_name: BEGIN (mirrors RunStatus, Tracon.Abstractions/Runs/RunStatus.cs.
    -- The numeric values are stable -- 0001_initial.sql header comment -- so this
    -- hand-written mapping is safe; a new status is APPENDED there and must be
    -- appended here too. ReadViewStatusNameTests checks every RunStatus name
    -- appears in this block, at build time, without a database.)
    CASE status
        WHEN 0 THEN ''Running''
        WHEN 1 THEN ''Completed''
        WHEN 2 THEN ''Failed''
        WHEN 3 THEN ''Canceled''
        WHEN 4 THEN ''AwaitingInput''
        WHEN 5 THEN ''Queued''
        WHEN 6 THEN ''AwaitingApproval''
    END                   AS status_name,
    -- status_name: END
    started_at,
    completed_at,
    is_streaming,
    input_tokens,
    output_tokens,
    cached_input_tokens,
    reasoning_tokens,
    total_tokens,
    input_cost,
    output_cost,
    cached_input_cost,
    -- total_cost: BEGIN (kept in sync with SqlQueriesBase.CostAddends:
    -- NULL only when ALL addends are NULL, otherwise the non-null ones sum).
    -- A fifth *_cost column added to `runs` without being added HERE is
    -- caught by ReadViewCostTermTests at build time, not in production.
    CASE
        WHEN input_cost IS NULL AND output_cost IS NULL AND cached_input_cost IS NULL AND cache_write_cost IS NULL THEN NULL
        ELSE COALESCE(input_cost, 0) + COALESCE(output_cost, 0) + COALESCE(cached_input_cost, 0) + COALESCE(cache_write_cost, 0)
    END                   AS total_cost,
    -- total_cost: END
    cost_currency,
    error_type,
    model_provider,
    input_price_per_mtok,
    output_price_per_mtok,
    cached_input_price_per_mtok,
    cache_write_input_tokens,
    cache_write_long_input_tokens,
    cache_write_cost,
    cache_write_price_per_mtok,
    cache_write_long_price_per_mtok,
    cost_includes_other_models
    -- runs_v1: columns END
FROM {schema}.runs;
');
