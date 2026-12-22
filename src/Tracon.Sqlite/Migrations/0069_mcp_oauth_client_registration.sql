-- How Tracon identifies itself to the authorization server of an OAuth-protected MCP server.
--
-- For the rationale and the column meaning see PostgreSQL 0081_mcp_oauth_client_registration.sql.
-- 0 = a pre-registered client, which every existing row is; 1 = a client ID metadata document.
-- Added at the END: the MCP server reader reads by ordinal. SQLite has no `IF NOT EXISTS` for
-- `ALTER TABLE ... ADD COLUMN`; safety comes from the migration runner (the same file runs once).

ALTER TABLE {schema}mcp_servers ADD COLUMN oauth_client_registration INTEGER NOT NULL DEFAULT 0;
