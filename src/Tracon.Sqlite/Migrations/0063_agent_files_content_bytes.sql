-- ---------------------------------------------------------------------------
-- 0063 -- the size of an agent file, kept with the file
--
-- For the rationale see PostgreSQL 0075_agent_files_content_bytes.sql. NULL
-- stays on every existing row and means "not sized yet"; the store sizes those
-- rows when it first measures their directory.
--
-- SQLite has no INCLUDE: the size goes at the end of the key of the index of
-- 0051, so the measure of a directory reads the index alone (a covering index).
-- The prefix search still uses the first two columns. The name keeps the
-- {schema} prefix, so two table prefixes in one file keep an index each.
-- SQLite has no `IF NOT EXISTS` for `ALTER TABLE ... ADD COLUMN`; the
-- migration runner runs the file once.
-- ---------------------------------------------------------------------------

ALTER TABLE {schema}agent_files ADD COLUMN content_bytes INTEGER NULL;

DROP INDEX IF EXISTS {schema}agent_files_tenant_path_idx;

CREATE INDEX IF NOT EXISTS {schema}agent_files_tenant_path_idx
    ON {schema}agent_files (tenant_id, path, content_bytes);
