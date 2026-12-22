-- How Tracon identifies itself to the authorization server of an OAuth-protected MCP server.
--
-- For the rationale and the column meaning see PostgreSQL 0081_mcp_oauth_client_registration.sql.
-- 0 = a pre-registered client, which every existing row is; 1 = a client ID metadata document.
-- Added at the END: the MCP server reader reads by ordinal. NOT NULL with a constant default.

IF COL_LENGTH(N'{schema}.mcp_servers', N'oauth_client_registration') IS NULL
ALTER TABLE {schema}.mcp_servers ADD oauth_client_registration smallint NOT NULL
    CONSTRAINT mcp_servers_oauth_client_registration_default DEFAULT 0;
