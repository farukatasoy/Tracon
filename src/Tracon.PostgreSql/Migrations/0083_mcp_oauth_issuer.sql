-- The authorization server an OAuth-protected MCP server's registration belongs to.
--
-- The MCP server names its authorization server, and a client secret was given to one of them. The first authorization
-- that succeeds records the address here, so the check that the server is still the same one does not depend on a
-- stored token (which the default in-memory token store loses at a restart). NULL means nothing is recorded yet:
-- every existing row starts so, and its next successful authorization fills it. The value is an address, not a secret.
--
-- The column is added AT THE END, and the MCP server reader (SqlQueriesBase.McpServerColumns) reads it at the last
-- ordinal.

ALTER TABLE {schema}.mcp_servers
    ADD COLUMN IF NOT EXISTS oauth_issuer text NULL;
