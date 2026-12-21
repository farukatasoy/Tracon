-- Persistent queue of user messages injected into running agent runs.
--
-- For the rationale and column meanings see PostgreSQL 0078_run_injections.sql.
-- Table and index names carry the prefix: SQLite has no schema namespace.

CREATE TABLE IF NOT EXISTS {schema}run_injections (
    id           TEXT NOT NULL PRIMARY KEY,
    run_id       TEXT NOT NULL
                 REFERENCES {schema}runs (id) ON DELETE CASCADE,
    tenant_id    TEXT NOT NULL,
    text         TEXT NOT NULL,
    user_id      TEXT NULL,
    created_at   TEXT NOT NULL,
    delivered_at TEXT NULL
);

CREATE INDEX IF NOT EXISTS {schema}run_injections_run_pending_idx
    ON {schema}run_injections (run_id, delivered_at, created_at, id);

CREATE INDEX IF NOT EXISTS {schema}run_injections_tenant_created_idx
    ON {schema}run_injections (tenant_id, created_at DESC);
