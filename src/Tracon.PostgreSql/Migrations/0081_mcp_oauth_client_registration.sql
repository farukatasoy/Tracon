-- How Tracon identifies itself to the authorization server of an OAuth-protected MCP server.
--
-- 0 = a pre-registered client (McpOAuthClientRegistration.PreRegistered): `oauth_client_id` names it, which is what
-- every existing row means, so the default reads old rows as before. 1 = a client ID metadata document
-- (McpOAuthClientRegistration.ClientMetadataDocument): the client id is the address of the document Tracon publishes,
-- and `oauth_client_id` stays NULL. No secret is stored by either kind.
--
-- The column is added AT THE END, and the MCP server reader (SqlQueriesBase.McpServerColumns) reads it at the last
-- ordinal. A constant default makes this a metadata-only change.

ALTER TABLE {schema}.mcp_servers
    ADD COLUMN IF NOT EXISTS oauth_client_registration smallint NOT NULL DEFAULT 0;
