namespace Tracon;

// PostgresQueries initializers: CatalogAndSessions.
internal sealed partial class PostgresQueries
{
    private void InitCatalogAndSessionsQueries()
    {
        CreateSchema = $"CREATE SCHEMA IF NOT EXISTS {Schema};";

        // set_name: each migration SET numbers its own files from
        // 0001, so id alone is no longer unique — the primary key is
        // (set_name, id). A fresh database gets this shape directly; an
        // existing one (created) is upgraded by
        // UpgradeMigrationsTable below — NOT a numbered migration file
        // (it would collide with InsertMigration's fixed text, see
        // SqlDialect.UpgradeMigrationsTableAsync).
        CreateMigrationsTable = $"""
            CREATE TABLE IF NOT EXISTS {Schema}.__migrations (
                set_name   text        NOT NULL DEFAULT 'core',
                id         integer     NOT NULL,
                name       text        NOT NULL,
                checksum   text        NOT NULL,
                applied_at timestamptz NOT NULL,
                PRIMARY KEY (set_name, id)
            );
            """;

        // Idempotent: a fresh database's __migrations already has this shape
        // (both statements no-op there). An existing table of the older shape gets
        // the column backfilled to 'core' and its single-column primary key
        // widened. Runs as its own command — see SqlDialect.UpgradeMigrationsTableAsync.
        UpgradeMigrationsTable = $"""
            ALTER TABLE {Schema}.__migrations ADD COLUMN IF NOT EXISTS set_name text NOT NULL DEFAULT 'core';

            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1 FROM pg_constraint
                    WHERE conname = '__migrations_pkey'
                      AND conrelid = '{Schema}.__migrations'::regclass
                      AND cardinality(conkey) = 1
                ) THEN
                    ALTER TABLE {Schema}.__migrations DROP CONSTRAINT __migrations_pkey;
                    ALTER TABLE {Schema}.__migrations ADD CONSTRAINT __migrations_pkey PRIMARY KEY (set_name, id);
                END IF;
            END $$;
            """;

        UpsertTenant = $"""
            INSERT INTO {Schema}.tenants (id, slug, display_name, created_at)
            VALUES (@id, @slug, @display_name, @created_at)
            ON CONFLICT (slug) DO NOTHING;
            """;

        // --- Agent definitions ---

        // The next number is one more than the larger of the counter and the agent row's own version: a
        // process of the older release (rolling upgrade) writes the row without touching the counter, and a
        // number taken from the counter alone would then collide with its history entry for good.
        UpsertAgentDefinitionVersionCounter = $"""
            INSERT INTO {Schema}.agent_definition_version_counters (tenant_id, name, last_version, updated_at)
            VALUES (@tenant_id, @name,
                    COALESCE((SELECT version FROM {Schema}.agent_definitions
                               WHERE tenant_id = @tenant_id AND name = @name), 0) + 1,
                    @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET last_version = GREATEST(
                        {Schema}.agent_definition_version_counters.last_version,
                        COALESCE((SELECT version FROM {Schema}.agent_definitions
                                   WHERE tenant_id = @tenant_id AND name = @name), 0)) + 1,
                    updated_at   = EXCLUDED.updated_at
            RETURNING last_version;
            """;

        UpsertAgentDefinition = $"""
            INSERT INTO {Schema}.agent_definitions (id, tenant_id, name, version, definition, created_at, updated_at)
            VALUES (@id, @tenant_id, @name, @version, @definition, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET version    = EXCLUDED.version,
                    definition = EXCLUDED.definition,
                    updated_at = EXCLUDED.updated_at
            RETURNING id, version;
            """;

        // --- Skills ---

        SelectAgentSkills = $"""
            SELECT id, tenant_id, name, description, instructions, compatibility, license,
                   allowed_tools, metadata, enabled, version, created_at, updated_at
            FROM {Schema}.agent_skills
            WHERE tenant_id = @tenant_id
            ORDER BY name;
            """;

        SelectAgentSkill = $"""
            SELECT id, tenant_id, name, description, instructions, compatibility, license,
                   allowed_tools, metadata, enabled, version, created_at, updated_at
            FROM {Schema}.agent_skills
            WHERE tenant_id = @tenant_id AND name = @name;
            """;

        UpsertAgentSkill = $"""
            INSERT INTO {Schema}.agent_skills
                (id, tenant_id, name, description, instructions, compatibility, license,
                 allowed_tools, metadata, enabled, version, created_at, updated_at)
            VALUES
                (@id, @tenant_id, @name, @description, @instructions, @compatibility, @license,
                 @allowed_tools, @metadata, @enabled, 1, @now, @now)
            ON CONFLICT (tenant_id, name) DO UPDATE
                SET description   = EXCLUDED.description,
                    instructions  = EXCLUDED.instructions,
                    compatibility = EXCLUDED.compatibility,
                    license       = EXCLUDED.license,
                    allowed_tools = EXCLUDED.allowed_tools,
                    metadata      = EXCLUDED.metadata,
                    enabled       = EXCLUDED.enabled,
                    version       = {Schema}.agent_skills.version + 1,
                    updated_at    = EXCLUDED.updated_at
            RETURNING id, tenant_id, name, description, instructions, compatibility, license,
                      allowed_tools, metadata, enabled, version, created_at, updated_at;
            """;

        // --- Skill scripts ---

        // --- Script execution grants ---

        SelectSkillScriptGrants = $"""
            SELECT id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash
            FROM {Schema}.skill_script_grants
            WHERE tenant_id = @tenant_id
            ORDER BY skill_name, COALESCE(script_name, '');
            """;

        // A narrow grant wins over a broad one: rows with script_name IS NOT NULL
        // sort first so the script-specific row comes first, and one row is taken.
        SelectActiveSkillScriptGrant = $"""
            SELECT id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash
            FROM {Schema}.skill_script_grants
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
            INSERT INTO {Schema}.skill_script_grants
                (id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash)
            VALUES
                (@id, @tenant_id, @skill_name, @script_name, @granted_by, @granted_at, @expires_at, NULL, @content_hash)
            ON CONFLICT (tenant_id, skill_name, COALESCE(script_name, '')) DO UPDATE
                SET granted_by = EXCLUDED.granted_by,
                    granted_at = EXCLUDED.granted_at,
                    expires_at = EXCLUDED.expires_at,
                    revoked_at = NULL,
                    content_hash = EXCLUDED.content_hash
            RETURNING id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash;
            """;

        // A grant is NOT DELETED, it is revoked: the question "who granted access
        // when, and when was it withdrawn" must stay answerable outside the audit log.
        RevokeSkillScriptGrant = $"""
            UPDATE {Schema}.skill_script_grants
            SET revoked_at = @revoked_at
            WHERE tenant_id = @tenant_id
              AND skill_name = @skill_name
              AND COALESCE(script_name, '') = COALESCE(@script_name, '')
              AND revoked_at IS NULL;
            """;

        // --- Sessions ---

        // 🚨 `version` ADVANCES here; it is never taken from the incoming
        // row. This statement does not check the caller's generation, so
        // letting the caller's (possibly stale) value land would let a later
        // conditional update match a generation that no longer describes the
        // stored state.
        // 🚨 owner_id is COALESCEd, never assigned from EXCLUDED (the
        // rule): a session's owner is claimed once, and "set -> unset" is
        // never a legitimate transition for it. An unconditional save that
        // carries no owner - a background continuation, a worker with no
        // request behind it - would otherwise clear the column and drop the
        // session out of its owner's listing forever. The in-memory store
        // holds the same rule a second time.
        UpsertSession = $"""
            INSERT INTO {Schema}.sessions (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at, version, state_maf_version, owner_id)
            VALUES (@id, @tenant_id, @agent_name, @state, @state_schema_version, @created_at, @updated_at, 1, @state_maf_version, @owner_id)
            ON CONFLICT (tenant_id, id) DO UPDATE
                SET agent_name           = EXCLUDED.agent_name,
                    state                = EXCLUDED.state,
                    state_schema_version = EXCLUDED.state_schema_version,
                    state_maf_version    = EXCLUDED.state_maf_version,
                    updated_at           = EXCLUDED.updated_at,
                    owner_id             = COALESCE({Schema}.sessions.owner_id, EXCLUDED.owner_id),
                    version              = {Schema}.sessions.version + 1;
            """;

        // 🚨 The owner predicate sits in the WHERE clause, ahead of OFFSET and
        // LIMIT, so paging runs over the ALREADY narrowed set. Filtering after
        // the page was cut would return short pages and let a caller count
        // other users' sessions from the gaps. `owner_id = @owner_id` also
        // matches no unowned row on its own - NULL = anything is unknown in
        // SQL - which is exactly the wanted semantics: an unowned session is
        // nobody's, not everybody's.
        SelectSessions = $"""
            SELECT id, agent_name, state, state_schema_version, created_at, updated_at, tenant_id, version, state_maf_version, owner_id
            FROM {Schema}.sessions
            WHERE tenant_id = @tenant_id
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@owner_id IS NULL OR owner_id = @owner_id)
            ORDER BY updated_at DESC, id DESC
            OFFSET @skip LIMIT @take;
            """;

    }
}
