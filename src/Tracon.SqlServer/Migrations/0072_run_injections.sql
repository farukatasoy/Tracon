-- Persistent queue of user messages injected into running agent runs.
--
-- For the rationale and column meanings see PostgreSQL 0078_run_injections.sql.

IF OBJECT_ID(N'{schema}.run_injections', N'U') IS NULL
CREATE TABLE {schema}.run_injections (
    id           uniqueidentifier NOT NULL,
    run_id       uniqueidentifier NOT NULL,
    tenant_id    nvarchar(200)    NOT NULL,
    text         nvarchar(max)    NOT NULL,
    user_id      nvarchar(200)    NULL,
    created_at   datetimeoffset   NOT NULL,
    delivered_at datetimeoffset   NULL,
    CONSTRAINT run_injections_pk PRIMARY KEY (id),
    CONSTRAINT run_injections_run_fk FOREIGN KEY (run_id)
        REFERENCES {schema}.runs (id) ON DELETE CASCADE
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'run_injections_run_pending_idx' AND object_id = OBJECT_ID(N'{schema}.run_injections'))
CREATE INDEX run_injections_run_pending_idx
    ON {schema}.run_injections (run_id, delivered_at, created_at, id);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'run_injections_tenant_created_idx' AND object_id = OBJECT_ID(N'{schema}.run_injections'))
CREATE INDEX run_injections_tenant_created_idx
    ON {schema}.run_injections (tenant_id, created_at DESC);
