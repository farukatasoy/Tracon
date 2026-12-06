-- ---------------------------------------------------------------------------
-- 0068 -- the size of an agent file, kept with the file
--
-- For the rationale see PostgreSQL 0075_agent_files_content_bytes.sql. Here
-- the old measure was DATALENGTH(content): UTF-16, two bytes for an ASCII
-- character, so a limit held half as much ASCII text as on another store.
-- NULL stays on every existing row and means "not sized yet"; the store sizes
-- those rows when it first measures their directory.
--
-- The index is built again with the size as an included column. Included
-- columns do not count against the 1 700 byte key limit of a non-clustered
-- index; the key stays tenant_id + path, 1 200 bytes.
-- ---------------------------------------------------------------------------

IF COL_LENGTH(N'{schema}.agent_files', N'content_bytes') IS NULL
ALTER TABLE {schema}.agent_files ADD content_bytes bigint NULL;

-- 🚨 Wrapped in EXEC: content_bytes is added above in the SAME batch; SQL
-- Server compiles the whole batch before running it and without EXEC it gives
-- "Invalid column name 'content_bytes'" (see 0013_run_heartbeat.sql).
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'agent_files_tenant_path_idx' AND object_id = OBJECT_ID(N'{schema}.agent_files'))
EXEC(N'CREATE INDEX agent_files_tenant_path_idx
    ON {schema}.agent_files (tenant_id, path)
    INCLUDE (content_bytes)
    WITH (DROP_EXISTING = ON);');
ELSE
EXEC(N'CREATE INDEX agent_files_tenant_path_idx
    ON {schema}.agent_files (tenant_id, path)
    INCLUDE (content_bytes);');
