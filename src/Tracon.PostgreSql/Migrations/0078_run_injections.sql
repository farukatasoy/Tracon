-- Persistent queue of user messages injected into running agent runs.
--
-- The endpoint writes a pending row (delivered_at IS NULL) and the executing
-- instance atomically claims pending rows right before its next model call, so
-- an injection accepted on any replica reaches the run with no extra signal.
--
-- ON DELETE CASCADE: injections do not outlive their run.
-- The text column holds user content and is written through content protection
-- (ProtectedColumn.RunInjectionText).

CREATE TABLE IF NOT EXISTS {schema}.run_injections (
    id           uuid        NOT NULL PRIMARY KEY,
    run_id       uuid        NOT NULL
                 REFERENCES {schema}.runs (id) ON DELETE CASCADE,
    tenant_id    text        NOT NULL,
    text         text        NOT NULL,
    user_id      text        NULL,
    created_at   timestamptz NOT NULL,
    delivered_at timestamptz NULL
);

-- Hot path: claim pending rows and list rows for a run in acceptance order.
CREATE INDEX IF NOT EXISTS run_injections_run_pending_idx
    ON {schema}.run_injections (run_id, delivered_at, created_at, id);

-- Retention scans by tenant and creation time.
CREATE INDEX IF NOT EXISTS run_injections_tenant_created_idx
    ON {schema}.run_injections (tenant_id, created_at DESC);
