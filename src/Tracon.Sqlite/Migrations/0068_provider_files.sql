-- The copies of attachments that model providers hold.
--
-- For the rationale and column meanings see PostgreSQL 0080_provider_files.sql.
-- Table and index names carry the prefix: SQLite has no schema namespace.

CREATE TABLE IF NOT EXISTS {schema}provider_files (
    id                  TEXT    NOT NULL PRIMARY KEY,
    tenant_id           TEXT    NOT NULL,
    attachment_id       TEXT    NOT NULL,
    provider            TEXT    NOT NULL,
    credential_scope    INTEGER NOT NULL,
    credential_revision TEXT    NULL,
    endpoint            TEXT    NOT NULL,
    provider_file_id    TEXT    NULL,
    state               INTEGER NOT NULL,
    created_at          TEXT    NOT NULL,
    expires_at          TEXT    NULL,
    claimed_until       TEXT    NULL,
    retired_at          TEXT    NULL,
    delete_attempts     INTEGER NOT NULL,
    last_error          TEXT    NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS {schema}provider_files_current_idx
    ON {schema}provider_files (tenant_id, attachment_id, provider, credential_scope, endpoint)
    WHERE retired_at IS NULL;

CREATE INDEX IF NOT EXISTS {schema}provider_files_claim_idx
    ON {schema}provider_files (claimed_until, created_at);
