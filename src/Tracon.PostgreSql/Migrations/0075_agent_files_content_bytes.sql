-- ---------------------------------------------------------------------------
-- 0075 -- the size of an agent file, kept with the file
--
-- The workspace limits (TraconWorkspaceOptions) count the UTF-8 bytes of the
-- text of the files. They used to be measured from the content column:
-- octet_length here and in SQLite, DATALENGTH (UTF-16) in SQL Server, and the
-- length of the CIPHERTEXT wherever content protection is on. The same setting
-- held different amounts of text on different stores, and a write added UTF-8
-- bytes to a total kept in the store's own unit.
--
-- `content_bytes` is the UTF-8 byte count of the text, written by the store
-- with the content (before encryption). A measure sums the column and never
-- reads the content.
--
-- 🚨 NULL means "not sized yet" and is left on every existing row: SQL cannot
-- compute the size, because protected content is ciphertext that only the
-- application can decrypt. The store sizes such rows itself the first time it
-- measures a directory that holds them (only the rows under that directory),
-- and a new write never leaves NULL.
--
-- The index of 0064 is built again with the size in it, so the measure of a
-- directory is an index-only scan instead of a read of every row's content.
-- The name stays. The build holds a write lock on agent_files for its length.
-- ---------------------------------------------------------------------------

ALTER TABLE {schema}.agent_files ADD COLUMN IF NOT EXISTS content_bytes bigint NULL;

DROP INDEX IF EXISTS {schema}.agent_files_tenant_path_idx;

CREATE INDEX IF NOT EXISTS agent_files_tenant_path_idx
    ON {schema}.agent_files (tenant_id, path text_pattern_ops)
    INCLUDE (content_bytes);
