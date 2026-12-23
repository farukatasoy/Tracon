-- The authorization server an OAuth-protected MCP server's registration belongs to.
--
-- For the rationale and the column meaning see PostgreSQL 0083_mcp_oauth_issuer.sql. NULL = nothing recorded yet.
-- Added at the END: the MCP server reader reads by ordinal. A binary collation: an address is compared exactly.

IF COL_LENGTH(N'{schema}.mcp_servers', N'oauth_issuer') IS NULL
ALTER TABLE {schema}.mcp_servers ADD oauth_issuer nvarchar(2048) COLLATE Latin1_General_BIN2 NULL;
