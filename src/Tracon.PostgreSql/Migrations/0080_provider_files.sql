-- The copies of attachments that model providers hold (Tracon:Attachments:ProviderFiles).
--
-- A row is the only record of a copy at a provider: it is removed only once the copy is gone. No foreign key to
-- attachments, on purpose: the row outlives the attachment until the collector has deleted the copy.
--
-- The row names the credential by its scope (0 = the key set up at start, 1 = a tenant's own key) and, for a tenant key,
-- by the time the tenant's binding was last written. No key and nothing derived from a key is stored. endpoint is the
-- scheme, host, port and path only.
--
-- state: 0 uploading, 1 ready, 2 abandoned, 3 refused by the provider. A retired row (retired_at set) is never reused and waits for its copy to be
-- deleted; only one current row exists for a tenant, attachment, provider, credential scope and address.

CREATE TABLE IF NOT EXISTS {schema}.provider_files (
    id                  uuid        NOT NULL PRIMARY KEY,
    tenant_id           text        NOT NULL,
    attachment_id       uuid        NOT NULL,
    provider            text        NOT NULL,
    credential_scope    smallint    NOT NULL,
    credential_revision timestamptz NULL,
    endpoint            text        NOT NULL,
    provider_file_id    text        NULL,
    state               smallint    NOT NULL,
    created_at          timestamptz NOT NULL,
    expires_at          timestamptz NULL,
    claimed_until       timestamptz NULL,
    retired_at          timestamptz NULL,
    delete_attempts     integer     NOT NULL,
    last_error          text        NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS provider_files_current_idx
    ON {schema}.provider_files (tenant_id, attachment_id, provider, credential_scope, endpoint)
    WHERE retired_at IS NULL;

-- The collector's pass, oldest claim first.
CREATE INDEX IF NOT EXISTS provider_files_claim_idx
    ON {schema}.provider_files ((COALESCE(claimed_until, created_at)));
