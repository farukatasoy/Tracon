-- Widens the columns that hold an identifier handed back to Microsoft Agent Framework from nvarchar(200) to nvarchar(400).
--
-- 🚨 Until now SQL Server held these ids in nvarchar(200), while PostgreSQL and SQLite hold them at any length. The ids
-- are not a client's choice: the id of a tool approval request is "ficc_" and the call id a model provider gave the
-- call; the id of a workflow request carries the name of its port, and the port of an agent host is the agent's name
-- and 43 more characters. A longer id failed the write here ("String or binary data would be truncated") and nowhere
-- else: the approval was lost, and the workflow request was missing from the inbox and never expired. The framework
-- finds the waiting call, request or checkpoint by the same id when the answer comes back, so shortening the id is no
-- remedy; the column is widened, and the store refuses an id over the new width by name before it writes.
--
-- Why 400. Every index over one of the columns must hold its widest key: a clustered key holds 900 bytes and a
-- nonclustered one 1700, and nvarchar(n) takes up to 2n bytes. The narrowest is workflow_requests_logical_idx:
-- tenant_id 400 + session_id 400 + request_id 800 + requested_at 10 + the clustered key it carries (run_id 16 +
-- request_id 800, the shared column counted once) = 1626 bytes. The primary key of workflow_requests is 16 + 800 = 816.
-- All six columns take one width: a parent_id names a checkpoint_id, the request id of an answer is the id of the
-- request it answers, and a port id is part of a request id.
--
-- 🚨 ALTER COLUMN restates the collation and the nullability: a column written without COLLATE takes the collation of
-- the database, and the ordinal comparison of the five id columns would be lost without a sign. port_id is compared with
-- nothing and keeps the collation it has. No row is changed: a column is only widened.
--
-- Every index or constraint that holds one of the columns is dropped, the column changes, and the index or constraint
-- comes back with the definition it had. The nonclustered indexes of workflow_requests are dropped before its clustered
-- primary key, so they are not rebuilt twice (once when the table loses its clustered key, once when it gets it back).
-- The runner applies a migration in one transaction, so a failure leaves the old shape. While it runs, the four tables
-- are locked against reads and writes, and the indexes are rebuilt: plan the upgrade of large workflow tables for a
-- quiet hour.

-- ---------------------------------------------------------------------------
-- pending_approvals: no index holds request_id
-- ---------------------------------------------------------------------------

ALTER TABLE {schema}.pending_approvals ALTER COLUMN request_id nvarchar(400) COLLATE Latin1_General_BIN2 NOT NULL;

-- ---------------------------------------------------------------------------
-- workflow_checkpoints
-- ---------------------------------------------------------------------------

IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'workflow_checkpoints_uq' AND parent_object_id = OBJECT_ID(N'{schema}.workflow_checkpoints'))
ALTER TABLE {schema}.workflow_checkpoints DROP CONSTRAINT workflow_checkpoints_uq;

ALTER TABLE {schema}.workflow_checkpoints ALTER COLUMN checkpoint_id nvarchar(400) COLLATE Latin1_General_BIN2 NOT NULL;

ALTER TABLE {schema}.workflow_checkpoints ALTER COLUMN parent_id nvarchar(400) COLLATE Latin1_General_BIN2 NULL;

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'workflow_checkpoints_uq' AND parent_object_id = OBJECT_ID(N'{schema}.workflow_checkpoints'))
ALTER TABLE {schema}.workflow_checkpoints ADD CONSTRAINT workflow_checkpoints_uq UNIQUE (tenant_id, session_id, checkpoint_id);

-- ---------------------------------------------------------------------------
-- workflow_requests
-- ---------------------------------------------------------------------------

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_requests_logical_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_requests'))
DROP INDEX workflow_requests_logical_idx ON {schema}.workflow_requests;

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_requests_inbox_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_requests'))
DROP INDEX workflow_requests_inbox_idx ON {schema}.workflow_requests;

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_requests_expiry_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_requests'))
DROP INDEX workflow_requests_expiry_idx ON {schema}.workflow_requests;

IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'workflow_requests_pk' AND parent_object_id = OBJECT_ID(N'{schema}.workflow_requests'))
ALTER TABLE {schema}.workflow_requests DROP CONSTRAINT workflow_requests_pk;

ALTER TABLE {schema}.workflow_requests ALTER COLUMN request_id nvarchar(400) COLLATE Latin1_General_BIN2 NOT NULL;

ALTER TABLE {schema}.workflow_requests ALTER COLUMN port_id nvarchar(400) NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = N'workflow_requests_pk' AND parent_object_id = OBJECT_ID(N'{schema}.workflow_requests'))
ALTER TABLE {schema}.workflow_requests ADD CONSTRAINT workflow_requests_pk PRIMARY KEY (run_id, request_id);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_requests_inbox_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_requests'))
CREATE INDEX workflow_requests_inbox_idx ON {schema}.workflow_requests (tenant_id, status, requested_at);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_requests_logical_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_requests'))
CREATE INDEX workflow_requests_logical_idx ON {schema}.workflow_requests (tenant_id, session_id, request_id, requested_at);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_requests_expiry_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_requests'))
CREATE INDEX workflow_requests_expiry_idx ON {schema}.workflow_requests (expires_at)
    WHERE status = 0 AND expires_at IS NOT NULL;

-- ---------------------------------------------------------------------------
-- workflow_responses
-- ---------------------------------------------------------------------------

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_responses_claim_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_responses'))
DROP INDEX workflow_responses_claim_idx ON {schema}.workflow_responses;

ALTER TABLE {schema}.workflow_responses ALTER COLUMN request_id nvarchar(400) COLLATE Latin1_General_BIN2 NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'workflow_responses_claim_idx' AND object_id = OBJECT_ID(N'{schema}.workflow_responses'))
CREATE UNIQUE INDEX workflow_responses_claim_idx ON {schema}.workflow_responses (tenant_id, claim_scope, request_id)
    WHERE claim_scope IS NOT NULL AND status <> 2;
