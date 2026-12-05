namespace Tracon;

// SqliteQueries initializers: CatalogAndSessions.
internal sealed partial class SqliteQueries
{
    private void InitCatalogAndSessionsQueries()
    {
        // SQLite has no schema-creation concept; MigrationRunner still calls
        // this step, so a harmless no-op is given.
        CreateSchema = "SELECT 1;";

        // set_name: each migration SET numbers its own files from
        // 0001, so id alone is no longer unique — the primary key is
        // (set_name, id). A fresh database gets this shape directly; an
        // existing one (created) is upgraded by
        // SqliteDialect.UpgradeMigrationsTableAsync — NOT a numbered migration
        // file. SQLite cannot ALTER a primary key in place,
        // so that override rebuilds the table in code.
        CreateMigrationsTable = $"""
            CREATE TABLE IF NOT EXISTS {Schema}__migrations (
                set_name   TEXT    NOT NULL DEFAULT 'core',
                id         INTEGER NOT NULL,
                name       TEXT    NOT NULL,
                checksum   TEXT    NOT NULL,
                applied_at TEXT    NOT NULL,
                PRIMARY KEY (set_name, id)
            );
            """;

        UpsertTenant = $"""
            INSERT INTO {Schema}tenants (id, slug, display_name, created_at)
            VALUES (@id, @slug, @display_name, @created_at)
            ON CONFLICT (slug) DO NOTHING;
            """;

        // --- Agent definitions ---

        // The next number is one more than the larger of the counter and the agent row's own version: a
        // process of the older release (rolling upgrade) writes the row without touching the counter, and a
        // number taken from the counter alone would then collide with its history entry for good.
        UpsertAgentDefinitionVersionCounter = $"""
            INSERT INTO {Schema}agent_definition_version_counters (tenant_id, name, last_version, updated_at)
            VALUES (@tenant_id, @name,
                    COALESCE((SELECT version FROM {Schema}agent_definitions
                               WHERE tenant_id = @tenant_id AND name = @name), 0) + 1,
                    @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET last_version = MAX(
                        {Schema}agent_definition_version_counters.last_version,
                        COALESCE((SELECT version FROM {Schema}agent_definitions
                                   WHERE tenant_id = @tenant_id AND name = @name), 0)) + 1,
                    updated_at   = excluded.updated_at
            RETURNING last_version;
            """;

        UpsertAgentDefinition = $"""
            INSERT INTO {Schema}agent_definitions (id, tenant_id, name, version, definition, created_at, updated_at)
            VALUES (@id, @tenant_id, @name, @version, @definition, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET version    = excluded.version,
                    definition = excluded.definition,
                    updated_at = excluded.updated_at
            RETURNING id, version;
            """;

        // --- Skills ---

        const string skillColumns = """
            id, tenant_id, name, description, instructions, compatibility, license,
            allowed_tools, metadata, enabled, version, created_at, updated_at
            """;

        SelectAgentSkills = $"""
            SELECT {skillColumns}
            FROM {Schema}agent_skills
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectAgentSkill = $"""
            SELECT {skillColumns}
            FROM {Schema}agent_skills
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        UpsertAgentSkill = $"""
            INSERT INTO {Schema}agent_skills ({skillColumns})
            VALUES
                (@id, @tenant_id, @name, @description, @instructions, @compatibility, @license,
                 @allowed_tools, @metadata, @enabled, 1, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET description   = excluded.description,
                    instructions  = excluded.instructions,
                    compatibility = excluded.compatibility,
                    license       = excluded.license,
                    allowed_tools = excluded.allowed_tools,
                    metadata      = excluded.metadata,
                    enabled       = excluded.enabled,
                    version       = {Schema}agent_skills.version + 1,
                    updated_at    = excluded.updated_at
            RETURNING {skillColumns};
            """;

        // --- Skill scripts ---

        // --- Script execution grants ---

        const string grantColumns = """
            id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash
            """;

        SelectSkillScriptGrants = $"""
            SELECT {grantColumns}
            FROM {Schema}skill_script_grants
            WHERE tenant_id = @tenant_id
            ORDER BY skill_name, COALESCE(script_name, '');
            """;

        SelectActiveSkillScriptGrant = $"""
            SELECT {grantColumns}
            FROM {Schema}skill_script_grants
            WHERE tenant_id = @tenant_id
              AND skill_name = @skill_name
              AND (script_name IS NULL OR script_name = @script_name)
              AND revoked_at IS NULL
              AND (expires_at IS NULL OR expires_at > @instant)
            ORDER BY (script_name IS NULL)
            LIMIT 1;
            """;

        // 🚨 The update branch writes content_hash too: granting the same key again
        // must pin the content of THIS grant, not keep the previous one's hash.
        UpsertSkillScriptGrant = $"""
            INSERT INTO {Schema}skill_script_grants
                (id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash)
            VALUES
                (@id, @tenant_id, @skill_name, @script_name, @granted_by, @granted_at, @expires_at, NULL, @content_hash)
            ON CONFLICT (tenant_id, skill_name, COALESCE(script_name, '')) DO UPDATE
                SET granted_by = excluded.granted_by,
                    granted_at = excluded.granted_at,
                    expires_at = excluded.expires_at,
                    revoked_at = NULL,
                    content_hash = excluded.content_hash
            RETURNING {grantColumns};
            """;

        RevokeSkillScriptGrant = $"""
            UPDATE {Schema}skill_script_grants
            SET revoked_at = @revoked_at
            WHERE tenant_id = @tenant_id
              AND skill_name = @skill_name
              AND COALESCE(script_name, '') = COALESCE(@script_name, '')
              AND revoked_at IS NULL;
            """;

        // --- Sessions ---

        // See PostgresQueries: `version` advances, it is never taken from
        // the incoming row.
        // See PostgresQueries: owner_id is COALESCEd, never taken straight
        // from the incoming row.
        UpsertSession = $"""
            INSERT INTO {Schema}sessions (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at, version, state_maf_version, owner_id)
            VALUES (@id, @tenant_id, @agent_name, @state, @state_schema_version, @created_at, @updated_at, 1, @state_maf_version, @owner_id)
            ON CONFLICT (tenant_id, id) DO UPDATE
                SET agent_name           = excluded.agent_name,
                    state                = excluded.state,
                    state_schema_version = excluded.state_schema_version,
                    state_maf_version    = excluded.state_maf_version,
                    updated_at           = excluded.updated_at,
                    owner_id             = COALESCE(owner_id, excluded.owner_id),
                    version              = version + 1;
            """;

        // See PostgresQueries: the owner predicate is in the WHERE clause,
        // ahead of LIMIT/OFFSET, so paging runs over the narrowed set.
        SelectSessions = $"""
            SELECT id, agent_name, state, state_schema_version, created_at, updated_at, tenant_id, version, state_maf_version, owner_id
            FROM {Schema}sessions
            WHERE tenant_id = @tenant_id
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@owner_id IS NULL OR owner_id = @owner_id)
            ORDER BY updated_at DESC, id DESC
            LIMIT @take OFFSET @skip;
            """;

    }
}
