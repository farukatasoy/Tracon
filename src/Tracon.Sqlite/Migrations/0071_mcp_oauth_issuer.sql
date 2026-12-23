-- The authorization server an OAuth-protected MCP server's registration belongs to.
--
-- For the rationale and the column meaning see PostgreSQL 0083_mcp_oauth_issuer.sql. NULL = nothing recorded yet.
-- Added at the END: the MCP server reader reads by ordinal. SQLite has no `IF NOT EXISTS` for
-- `ALTER TABLE ... ADD COLUMN`; safety comes from the migration runner (the same file runs once).

ALTER TABLE {schema}mcp_servers ADD COLUMN oauth_issuer TEXT NULL;
