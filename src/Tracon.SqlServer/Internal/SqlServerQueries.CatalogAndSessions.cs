namespace Tracon;

// SqlServerQueries initializers: CatalogAndSessions.
internal sealed partial class SqlServerQueries
{
    private void InitCatalogAndSessionsQueries()
    {
        // CREATE SCHEMA must be the FIRST statement of a batch; conditional
        // execution is therefore wrapped in EXEC.
        CreateSchema = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = N'{Schema}')
                EXEC(N'CREATE SCHEMA {Schema};');
            """;

        // set_name: each migration SET numbers its own files from
        // 0001, so id alone is no longer unique — the primary key is
        // (set_name, id). A fresh database gets this shape directly; an
        // existing one (created) is upgraded by
        // UpgradeMigrationsTable below — NOT a numbered migration file
        // (it would collide with InsertMigration's fixed text, see
        // SqlDialect.UpgradeMigrationsTableAsync).
        CreateMigrationsTable = $"""
            IF OBJECT_ID(N'{Schema}.__migrations', N'U') IS NULL
            CREATE TABLE {Schema}.__migrations (
                set_name   nvarchar(64)      NOT NULL CONSTRAINT __migrations_set_name_df DEFAULT (N'core'),
                id         int               NOT NULL,
                name       nvarchar(200)     NOT NULL,
                checksum   nvarchar(64)      NOT NULL,
                applied_at datetimeoffset(7) NOT NULL,
                CONSTRAINT __migrations_pk PRIMARY KEY (set_name, id)
            );
            """;

        // Idempotent: a fresh database's __migrations already has this shape
        // (both statements no-op there). An existing table of the older shape gets
        // the column backfilled to 'core' and its single-column primary key
        // widened. Runs as its own command — see SqlDialect.UpgradeMigrationsTableAsync.
        // 🚨 The constraint swap is wrapped in EXEC: it references set_name,
        // which the ADD COLUMN statement above added in the SAME batch —
        // without EXEC this gives "Invalid column name" (0018_audit_chain.sql).
        UpgradeMigrationsTable = $"""
            IF COL_LENGTH(N'{Schema}.__migrations', N'set_name') IS NULL
                ALTER TABLE {Schema}.__migrations
                    ADD set_name nvarchar(64) NOT NULL CONSTRAINT __migrations_set_name_df DEFAULT (N'core');

            IF (
                SELECT COUNT(*)
                FROM sys.index_columns ic
                JOIN sys.key_constraints kc
                  ON kc.parent_object_id = ic.object_id AND kc.unique_index_id = ic.index_id
                WHERE kc.name = N'__migrations_pk'
            ) = 1
            EXEC(N'ALTER TABLE {Schema}.__migrations DROP CONSTRAINT __migrations_pk;
            ALTER TABLE {Schema}.__migrations ADD CONSTRAINT __migrations_pk PRIMARY KEY (set_name, id);');
            """;

        UpsertTenant = $"""
            IF NOT EXISTS (SELECT 1 FROM {Schema}.tenants WITH (UPDLOCK, SERIALIZABLE) WHERE slug = @slug)
            INSERT INTO {Schema}.tenants (id, slug, display_name, created_at)
            VALUES (@id, @slug, @display_name, @created_at);
            """;

        // --- Agent definitions ---

        // The next number is one more than the larger of the counter and the agent row's own version: a
        // process of the older release (rolling upgrade) writes the row without touching the counter, and a
        // number taken from the counter alone would then collide with its history entry for good. The row is
        // read without a lock: the counter row's UPDLOCK already orders every writer of this name.
        UpsertAgentDefinitionVersionCounter = $"""
            DECLARE @agent_version int = ISNULL(
                (SELECT version FROM {Schema}.agent_definitions WHERE {TenantPredicate("tenant_id")} AND name = @name), 0);

            UPDATE {Schema}.agent_definition_version_counters WITH (UPDLOCK, SERIALIZABLE)
               SET last_version = IIF(last_version > @agent_version, last_version, @agent_version) + 1,
                   updated_at   = @now
             OUTPUT inserted.last_version
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.agent_definition_version_counters (tenant_id, name, last_version, updated_at)
            OUTPUT inserted.last_version
            VALUES (@tenant_id, @name, @agent_version + 1, @now);
            """;

        UpsertAgentDefinition = $"""
            UPDATE {Schema}.agent_definitions WITH (UPDLOCK, SERIALIZABLE)
               SET version    = @version,
                   definition = @definition,
                   updated_at = @now
             OUTPUT inserted.id, inserted.version
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.agent_definitions (id, tenant_id, name, version, definition, created_at, updated_at)
            OUTPUT inserted.id, inserted.version
            VALUES (@id, @tenant_id, @name, @version, @definition, @now, @now);
            """;

        // --- Skills ---

        const string skillColumns = """
            id, tenant_id, name, description, instructions, compatibility, license,
            allowed_tools, metadata, enabled, version, created_at, updated_at
            """;

        SelectAgentSkills = $"""
            SELECT {skillColumns}
            FROM {Schema}.agent_skills
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        SelectAgentSkill = $"""
            SELECT {skillColumns}
            FROM {Schema}.agent_skills
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        UpsertAgentSkill = $"""
            UPDATE {Schema}.agent_skills WITH (UPDLOCK, SERIALIZABLE)
               SET description   = @description,
                   instructions  = @instructions,
                   compatibility = @compatibility,
                   license       = @license,
                   allowed_tools = @allowed_tools,
                   metadata      = @metadata,
                   enabled       = @enabled,
                   version       = version + 1,
                   updated_at    = @now
             OUTPUT inserted.id, inserted.tenant_id, inserted.name, inserted.description,
                    inserted.instructions, inserted.compatibility, inserted.license,
                    inserted.allowed_tools, inserted.metadata, inserted.enabled,
                    inserted.version, inserted.created_at, inserted.updated_at
             WHERE {TenantPredicate("tenant_id")} AND name = @name;

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.agent_skills ({skillColumns})
            OUTPUT inserted.id, inserted.tenant_id, inserted.name, inserted.description,
                   inserted.instructions, inserted.compatibility, inserted.license,
                   inserted.allowed_tools, inserted.metadata, inserted.enabled,
                   inserted.version, inserted.created_at, inserted.updated_at
            VALUES (@id, @tenant_id, @name, @description, @instructions, @compatibility, @license,
                    @allowed_tools, @metadata, @enabled, 1, @now, @now);
            """;

        // --- Skill scripts ---

        // --- Script execution grants ---

        const string grantColumns = """
            id, tenant_id, skill_name, script_name, granted_by, granted_at, expires_at, revoked_at, content_hash
            """;

        SelectSkillScriptGrants = $"""
            SELECT {grantColumns}
            FROM {Schema}.skill_script_grants
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY skill_name, ISNULL(script_name, N'');
            """;

        // A narrow grant wins over a broad one: rows with script_name IS NOT
        // NULL are sorted first so the script-specific record comes first,
        // and only one row is taken.
        SelectActiveSkillScriptGrant = $"""
            SELECT TOP (1) {grantColumns}
            FROM {Schema}.skill_script_grants
            WHERE {TenantPredicate("tenant_id")}
              AND skill_name = @skill_name
              AND (script_name IS NULL OR script_name = @script_name)
              AND revoked_at IS NULL
              AND (expires_at IS NULL OR expires_at > @instant)
            ORDER BY CASE WHEN script_name IS NULL THEN 1 ELSE 0 END;
            """;

        // SQL Server treats NULLs as EQUAL in a unique index; PostgreSQL's
        // COALESCE-based expression index is not needed here. A plain
        // `=` would return UNKNOWN when @script_name is NULL, and ISNULL on the
        // column cannot seek (deadlock under concurrent first grants):
        // the INTERSECT form is the NULL-safe equality that seeks.
        // 🚨 The update branch writes content_hash too: granting the same key again
        // must pin the content of THIS grant, not keep the previous one's hash.
        UpsertSkillScriptGrant = $"""
            UPDATE {Schema}.skill_script_grants WITH (UPDLOCK, SERIALIZABLE)
               SET granted_by = @granted_by,
                   granted_at = @granted_at,
                   expires_at = @expires_at,
                   revoked_at = NULL,
                   content_hash = @content_hash
             OUTPUT inserted.id, inserted.tenant_id, inserted.skill_name, inserted.script_name,
                    inserted.granted_by, inserted.granted_at, inserted.expires_at, inserted.revoked_at,
                    inserted.content_hash
             WHERE {TenantPredicate("tenant_id")}
               AND skill_name = @skill_name
               AND EXISTS (SELECT script_name INTERSECT SELECT @script_name);

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.skill_script_grants ({grantColumns})
            OUTPUT inserted.id, inserted.tenant_id, inserted.skill_name, inserted.script_name,
                   inserted.granted_by, inserted.granted_at, inserted.expires_at, inserted.revoked_at,
                   inserted.content_hash
            VALUES (@id, @tenant_id, @skill_name, @script_name, @granted_by, @granted_at, @expires_at, NULL, @content_hash);
            """;

        // A grant is NOT DELETED, it is revoked. The same seekable NULL-safe match
        // as the upsert: a revoke that scans the neighbouring keys races a grant
        // in flight for the locks it reads.
        RevokeSkillScriptGrant = $"""
            UPDATE {Schema}.skill_script_grants
               SET revoked_at = @revoked_at
             WHERE {TenantPredicate("tenant_id")}
               AND skill_name = @skill_name
               AND EXISTS (SELECT script_name INTERSECT SELECT @script_name)
               AND revoked_at IS NULL;
            """;

        // --- Sessions ---

        // See PostgresQueries: `version` advances, it is never taken from
        // the incoming row.
        // See PostgresQueries: owner_id is COALESCEd, never assigned straight
        // 🚨 BOTH branches of the two-branch upsert carry the column,
        // the UPDATE with its COALESCE and the INSERT with the raw parameter -
        // adding it to only one is the silent provider difference the two
        // providers guard against.
        UpsertSession = $"""
            UPDATE {Schema}.sessions WITH (UPDLOCK, SERIALIZABLE)
               SET agent_name           = @agent_name,
                   state                = @state,
                   state_schema_version = @state_schema_version,
                   state_maf_version    = @state_maf_version,
                   updated_at           = @updated_at,
                   owner_id             = COALESCE(owner_id, @owner_id),
                   version              = version + 1
             WHERE id = @id AND {TenantPredicate("tenant_id")};

            IF @@ROWCOUNT = 0
            INSERT INTO {Schema}.sessions (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at, version, state_maf_version, owner_id)
            VALUES (@id, @tenant_id, @agent_name, @state, @state_schema_version, @created_at, @updated_at, 1, @state_maf_version, @owner_id);
            """;

        // See PostgresQueries: the owner predicate is in the WHERE clause,
        // ahead of the OFFSET/FETCH paging, so paging runs over the narrowed
        // set.
        SelectSessions = $"""
            SELECT id, agent_name, state, state_schema_version, created_at, updated_at, tenant_id, version, state_maf_version, owner_id
            FROM {Schema}.sessions
            WHERE {TenantPredicate("tenant_id")}
              AND (@agent_name IS NULL OR agent_name = @agent_name)
              AND (@owner_id IS NULL OR owner_id = @owner_id)
              {TakeGuard}
            ORDER BY updated_at DESC, id DESC
            {Paging}
            """;

    }
}
