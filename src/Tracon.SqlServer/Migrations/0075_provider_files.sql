-- The copies of attachments that model providers hold.
--
-- For the rationale and column meanings see PostgreSQL 0080_provider_files.sql.
-- provider and endpoint are compared byte for byte: a different casing is a different address.

IF OBJECT_ID(N'{schema}.provider_files', N'U') IS NULL
CREATE TABLE {schema}.provider_files (
    id                  uniqueidentifier  NOT NULL,
    tenant_id           nvarchar(200)     NOT NULL,
    attachment_id       uniqueidentifier  NOT NULL,
    provider            nvarchar(100)     COLLATE Latin1_General_BIN2 NOT NULL,
    credential_scope    smallint          NOT NULL,
    credential_revision datetimeoffset(7) NULL,
    endpoint            nvarchar(500)     COLLATE Latin1_General_BIN2 NOT NULL,
    provider_file_id    nvarchar(400)     NULL,
    state               smallint          NOT NULL,
    created_at          datetimeoffset(7) NOT NULL,
    expires_at          datetimeoffset(7) NULL,
    claimed_until       datetimeoffset(7) NULL,
    retired_at          datetimeoffset(7) NULL,
    delete_attempts     int               NOT NULL,
    last_error          nvarchar(400)     NULL,
    CONSTRAINT provider_files_pk PRIMARY KEY (id)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'provider_files_current_idx' AND object_id = OBJECT_ID(N'{schema}.provider_files'))
CREATE UNIQUE INDEX provider_files_current_idx
    ON {schema}.provider_files (tenant_id, attachment_id, provider, credential_scope, endpoint)
    WHERE retired_at IS NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'provider_files_claim_idx' AND object_id = OBJECT_ID(N'{schema}.provider_files'))
CREATE INDEX provider_files_claim_idx
    ON {schema}.provider_files (claimed_until, created_at);
