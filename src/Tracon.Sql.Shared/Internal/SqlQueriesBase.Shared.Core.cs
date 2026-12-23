namespace Tracon;

// Shared query initializers: migrations, state preflight, catalog, and runs.
internal abstract partial class SqlQueriesBase
{
    private void BuildSharedCoreQueries()
    {
        SelectAppliedMigrations = $"SELECT set_name, id, name, checksum FROM {Table("__migrations")} ORDER BY set_name, id;";

        // --- State preflight: read-only, tenant-agnostic ---
        //
        // COUNT(*) is int on SQL Server and bigint on PostgreSQL; the CAST
        // makes all three providers hand back the same CLR type, so the
        // reader needs no per-provider branch.
        //
        // The row-limited samples use ROW_NUMBER(), which every supported
        // provider has (SQLite since 3.25; the bundled build is far newer).
        // That keeps LIMIT/TOP/FETCH out of this text entirely, which is the
        // only reason these two can live here instead of per dialect.
        CountSessionStateGenerations = $"""
            SELECT state_schema_version, CAST(COUNT(*) AS BIGINT)
            FROM {Table("sessions")}
            GROUP BY state_schema_version;
            """;

        CountCheckpointStateGenerations = $"""
            SELECT state_schema_version, CAST(COUNT(*) AS BIGINT)
            FROM {Table("workflow_checkpoints")}
            GROUP BY state_schema_version;
            """;

        SampleSessionStates = $"""
            SELECT id, state_schema_version, state_maf_version, state
            FROM (
                SELECT id, state_schema_version, state_maf_version, state,
                       ROW_NUMBER() OVER (PARTITION BY state_schema_version ORDER BY updated_at DESC, id) AS ap_rn
                FROM {Table("sessions")}
            ) ap_sample
            WHERE ap_rn <= @per_generation
            ORDER BY state_schema_version, id;
            """;

        SampleCheckpointStates = $"""
            SELECT id, state_schema_version, state_maf_version, state
            FROM (
                SELECT id, state_schema_version, state_maf_version, state,
                       ROW_NUMBER() OVER (PARTITION BY state_schema_version ORDER BY created_at DESC, id) AS ap_rn
                FROM {Table("workflow_checkpoints")}
            ) ap_sample
            WHERE ap_rn <= @per_generation
            ORDER BY state_schema_version, id;
            """;

        InsertMigration = $"""
            INSERT INTO {Table("__migrations")} (set_name, id, name, checksum, applied_at)
            VALUES (@set_name, @id, @name, @checksum, @applied_at);
            """;

        // The expected tenant is part of the WHERE, so a row of another tenant
        // is simply not found (zero rows). COALESCE keeps the FIRST request time on
        // a repeated call, and the call still counts as a hit (idempotent).
        // A cancelled row its job continues takes the request too: the request is what closes it for good.
        RequestRunCancellation = $"""
            UPDATE {Table("runs")}
               SET cancel_requested_at = COALESCE(cancel_requested_at, @at)
             WHERE id = @id AND {TenantPredicate("tenant_id")}
               AND (status IN (@status_running, @status_queued, @status_awaiting_input, @status_awaiting_approval)
                    OR {RunLeftToItsJob()});
            """;

        SelectRunStatus = $"""
            SELECT status
            FROM {Table("runs")}
            WHERE id = @id AND (@tenant_id IS NULL OR {TenantPredicate("tenant_id")});
            """;

        InsertAgentDefinitionVersion = $"""
            INSERT INTO {Table("agent_definition_versions")} (id, agent_id, version, definition, created_by, created_at)
            VALUES (@id, @agent_id, @version, @definition, @created_by, @created_at);
            """;

        SelectAgentDefinition = $"""
            SELECT definition, version, updated_at
            FROM {Table("agent_definitions")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        SelectAgentDefinitions = $"""
            SELECT name, definition, version, updated_at
            FROM {Table("agent_definitions")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        DeleteAgentDefinition = $"DELETE FROM {Table("agent_definitions")} WHERE {TenantPredicate("tenant_id")} AND name = @name;";

        SelectAgentDefinitionVersions = $"""
            SELECT v.definition, v.version, v.created_at
            FROM {Table("agent_definition_versions")} v
            JOIN {Table("agent_definitions")} d ON d.id = v.agent_id
            WHERE {TenantPredicate("d.tenant_id")} AND d.name = @name
            ORDER BY v.version DESC;
            """;

        SelectAgentDefinitionVersion = $"""
            SELECT v.definition, v.created_at
            FROM {Table("agent_definition_versions")} v
            JOIN {Table("agent_definitions")} d ON d.id = v.agent_id
            WHERE {TenantPredicate("d.tenant_id")} AND d.name = @name AND v.version = @version;
            """;

        DeleteAgentSkill = $"DELETE FROM {Table("agent_skills")} WHERE {TenantPredicate("tenant_id")} AND name = @name;";

        DeleteAgentSkillResources = $"DELETE FROM {Table("agent_skill_resources")} WHERE skill_id = @skill_id;";

        InsertAgentSkillResource = $"""
            INSERT INTO {Table("agent_skill_resources")}
                (id, skill_id, name, description, media_type, content, created_at)
            VALUES
                (@id, @skill_id, @name, @description, @media_type, @content, @created_at);
            """;

        SelectAgentSkillResources = $"""
            SELECT name, description, media_type, content
            FROM {Table("agent_skill_resources")}
            WHERE skill_id = @skill_id
            ORDER BY name;
            """;

        DeleteAgentSkillScripts = $"DELETE FROM {Table("agent_skill_scripts")} WHERE skill_id = @skill_id;";

        InsertAgentSkillScript = $"""
            INSERT INTO {Table("agent_skill_scripts")}
                (id, skill_id, name, description, extension, content, parameters_schema, created_at)
            VALUES
                (@id, @skill_id, @name, @description, @extension, @content, @parameters_schema, @created_at);
            """;

        SelectAgentSkillScripts = $"""
            SELECT name, description, extension, content, parameters_schema
            FROM {Table("agent_skill_scripts")}
            WHERE skill_id = @skill_id
            ORDER BY name;
            """;

        InsertSession = $"""
            INSERT INTO {Table("sessions")} (id, tenant_id, agent_name, state, state_schema_version, created_at, updated_at, version, state_maf_version, owner_id)
            VALUES (@id, @tenant_id, @agent_name, @state, @state_schema_version, @created_at, @updated_at, 1, @state_maf_version, @owner_id);
            """;

        // `version`, `state_maf_version`, `owner_id` and `id` are appended LAST so
        // every existing ordinal keeps its index (same rule as the `version`
        // column itself). `id` is selected although the caller passed it: the
        // record carries the key as the row holds it (U+0000 is stored as U+FFFD,
        // and SQL Server matches 'a' and 'a ' as one key), like the list query.
        SelectSession = $"""
            SELECT agent_name, state, state_schema_version, created_at, updated_at, tenant_id, version, state_maf_version, owner_id, id
            FROM {Table("sessions")}
            WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        // Optimistic concurrency for every write after the first one. Plain
        // ANSI SQL, so no dialect needs its own copy: the predicate carries
        // the expected generation and the SET advances it in the SAME
        // statement, which is what makes the check and the write one atomic
        // step. Zero affected rows means another writer got there first.
        UpdateSessionIfVersionMatches = $"""
            UPDATE {Table("sessions")}
               SET agent_name           = @agent_name,
                   state                = @state,
                   state_schema_version = @state_schema_version,
                   state_maf_version    = @state_maf_version,
                   updated_at           = @updated_at,
                   owner_id             = COALESCE(owner_id, @owner_id),
                   version              = version + 1
             WHERE id = @id AND {TenantPredicate("tenant_id")} AND version = @expected_version;
            """;

        DeleteSession = $"DELETE FROM {Table("sessions")} WHERE id = @id AND {TenantPredicate("tenant_id")};";

        // RunEventWriter no longer exists in that process; the reconciler
        // writes the event. The sequence number is the current maximum plus
        // one -- there is no race risk because the run was just closed
        // (SingletonGuard already guarantees a single reconciler).
        InsertOrphanRunEvent = $"""
            INSERT INTO {Table("run_events")} (run_id, seq, type, text, created_at)
            VALUES (@run_id,
                    COALESCE((SELECT MAX(seq) FROM {Table("run_events")} WHERE run_id = @run_id), -1) + 1,
                    @type, @text, @created_at);
            """;

        // 🚨 SELECT ... WHERE EXISTS, not VALUES: the write applies only if
        // the target run belongs to the EXPECTED tenant. No check is
        // made when @tenant_id is NULL. The subquery is a primary-key lookup;
        // its added cost on the hot write path is a single index read.
        InsertRunEvent = $"""
            INSERT INTO {Table("run_events")} (run_id, seq, type, text, tool_name, tool_call_id, payload, custom_type, created_at)
            SELECT @run_id, @seq, @type, @text, @tool_name, @tool_call_id, @payload, @custom_type, @created_at
            WHERE EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR {TenantPredicate("r.tenant_id")}));
            """;

        SelectRunEvents = $"""
            SELECT e.run_id, e.seq, e.type, e.text, e.tool_name, e.tool_call_id, e.payload, e.created_at, e.custom_type
            FROM {Table("run_events")} e
            JOIN {Table("runs")} r ON r.id = e.run_id
            WHERE e.run_id = @run_id AND e.seq >= @from_sequence AND {TenantPredicate("r.tenant_id")}
            ORDER BY e.seq;
            """;

        SelectEventsOfRuns = $"""
            SELECT e.run_id, e.seq, e.type, e.text, e.tool_name, e.tool_call_id, e.payload, e.created_at, e.custom_type
            FROM {Table("run_events")} e
            JOIN {Table("runs")} r ON r.id = e.run_id
            WHERE e.run_id IN ({EventRunIdsMarker}) AND {TenantPredicate("r.tenant_id")}
            {EventTypeFiltersMarker}
            ORDER BY e.run_id, e.seq;
            """;

        // No tenant join: the caller is the run's own writer, which is resuming
        // a run it already holds. A tenant filter here would answer "no events"
        // for a legitimate takeover whose ambient tenant differs from the run's
        // (the job queue and workflows both do that) and the writer would
        // restart at zero - the very collision this query exists to avoid.
        SelectLastRunEventSequence = $"""
            SELECT MAX(seq) FROM {Table("run_events")} WHERE run_id = @run_id;
            """;

        SelectNextConversationSequence = $"""
            SELECT COALESCE(MAX(seq), -1) + 1
            FROM {Table("conversation_items")}
            WHERE conversation_id = @conversation_id;
            """;

        InsertConversationItem = $"""
            INSERT INTO {Table("conversation_items")} (id, conversation_id, seq, item, created_at)
            VALUES (@id, @conversation_id, @seq, @item, @created_at);
            """;

        SelectConversationItems = $"""
            SELECT i.item
            FROM {Table("conversation_items")} i
            JOIN {Table("conversations")} c ON c.id = i.conversation_id
            WHERE i.conversation_id = @conversation_id AND {TenantPredicate("c.tenant_id")}
            ORDER BY i.seq;
            """;

        // COUNT(*) is CAST to bigint because SQL Server's COUNT returns int
        // while PostgreSQL's and SQLite's return bigint, and the shared reader
        // takes every dialect through GetInt64.
        SelectConversationBranchPoint = $"""
            SELECT COALESCE(MAX(seq), -1), CAST(COUNT(*) AS bigint)
            FROM {Table("conversation_items")}
            WHERE conversation_id = @conversation_id
              AND (@up_to_sequence IS NULL OR seq <= @up_to_sequence);
            """;

        // Metadata (agent_name, metadata) is COPIED from the source: a branch
        // is a conversation of the same agent. The tenant filter is on the
        // SELECT side; for another tenant's conversation no row is written
        // and the caller sees 0 affected rows.
        InsertBranchConversation = $"""
            INSERT INTO {Table("conversations")}
                (id, tenant_id, agent_name, metadata, created_at, updated_at,
                 parent_conversation_id, branch_from_seq)
            SELECT @id, c.tenant_id, c.agent_name, c.metadata, @now, @now,
                   c.id, @branch_from_seq
            FROM {Table("conversations")} c
            WHERE c.id = @parent_conversation_id AND {TenantPredicate("c.tenant_id")};
            """;

        SelectConversationItemsForBranch = $"""
            SELECT i.seq, i.item, i.created_at
            FROM {Table("conversation_items")} i
            WHERE i.conversation_id = @conversation_id
              AND (@up_to_sequence IS NULL OR i.seq <= @up_to_sequence)
            ORDER BY i.seq;
            """;

        SelectRunInput = $"""
            SELECT messages, created_at, parameters
            FROM {Table("run_inputs")}
            WHERE run_id = @run_id AND {TenantPredicate("tenant_id")};
            """;

        SelectRunInjections = $"""
            SELECT id, run_id, tenant_id, text, user_id, created_at, delivered_at
            FROM {Table("run_injections")}
            WHERE run_id = @run_id AND {TenantPredicate("tenant_id")}
            ORDER BY created_at ASC, id ASC;
            """;

        // Same tenant guard as InsertRunEvent.
        InsertToolInvocation = $"""
            INSERT INTO {Table("tool_invocations")}
                (id, run_id, tool_name, tool_call_id, source, arguments, result, duration_ms, error, created_at,
                 usage_unit, usage_quantity, usage_estimated, cost, cost_currency,
                 authorization_denied, timed_out, usage_provider, usage_model)
            SELECT @id, @run_id, @tool_name, @tool_call_id, @source, @arguments, @result, @duration_ms, @error, @created_at,
                   @usage_unit, @usage_quantity, @usage_estimated, @cost, @cost_currency,
                   @authorization_denied, @timed_out, @usage_provider, @usage_model
            WHERE EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR {TenantPredicate("r.tenant_id")}));
            """;

        // 🚨 New columns are ALWAYS appended at the end; existing fixed-index
        // readers (ReadToolInvocation) are never renumbered. Lesson from
        SelectToolInvocations = $"""
            SELECT t.id, t.run_id, t.tool_name, t.tool_call_id, t.source, t.arguments, t.result,
                   t.duration_ms, t.error, t.created_at,
                   t.usage_unit, t.usage_quantity, t.usage_estimated, t.cost, t.cost_currency,
                   t.authorization_denied, t.timed_out, t.late_completed_at,
                   t.usage_provider, t.usage_model
            FROM {Table("tool_invocations")} t
            JOIN {Table("runs")} r ON r.id = t.run_id
            WHERE t.run_id = @run_id AND {TenantPredicate("r.tenant_id")}
            ORDER BY t.created_at, t.id;
            """;

        // A tool call that outlived its timeout and settled anyway. It fills in
        // what the timeout left empty and REWRITES NOTHING the model was told:
        // `timed_out` and `error` are absent from the SET list on purpose.
        //
        // 🚨 Every value column is COALESCEd, never assigned flat. A tool that
        // reports its usage BEFORE it hangs (GenerateImageTool reports before
        // it writes the attachment) already has that usage on the row: the
        // accumulator was drained when the timeout was recorded, so the late
        // write carries no usage of its own and a flat assignment would erase
        // the very measurement this whole path exists to keep.
        //
        // 🚨 `late_completed_at IS NULL` makes the write idempotent: the
        // continuation that carries a late outcome runs once per call, but a
        // retry must never overwrite a settled outcome with a second one.
        //
        // Same tenant guard as InsertToolInvocation.
        UpdateLateToolInvocation = $"""
            UPDATE {Table("tool_invocations")}
            SET result            = COALESCE(@result, result),
                duration_ms       = COALESCE(@duration_ms, duration_ms),
                usage_unit        = COALESCE(@usage_unit, usage_unit),
                usage_quantity    = COALESCE(@usage_quantity, usage_quantity),
                usage_estimated   = COALESCE(@usage_estimated, usage_estimated),
                cost              = COALESCE(@cost, cost),
                cost_currency     = COALESCE(@cost_currency, cost_currency),
                usage_provider    = COALESCE(@usage_provider, usage_provider),
                usage_model       = COALESCE(@usage_model, usage_model),
                late_completed_at = @late_completed_at
            WHERE run_id = @run_id
              AND tool_call_id = @tool_call_id
              AND late_completed_at IS NULL
              AND EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR {TenantPredicate("r.tenant_id")}));
            """;

        // One row per non-token item a function node reported. Same tenant
        // guard as InsertToolInvocation: the row is written only when the
        // expected tenant owns the run, and the owning run carries the tenant.
        InsertNonTokenUsage = $"""
            INSERT INTO {Table("run_non_token_usage")}
                (id, run_id, node_name, unit, quantity, cost, currency, estimated, provider, model, created_at)
            SELECT @id, @run_id, @node_name, @unit, @quantity, @cost, @currency, @estimated, @provider, @model, @created_at
            WHERE EXISTS (
                SELECT 1 FROM {Table("runs")} r
                WHERE r.id = @run_id AND (@tenant_id IS NULL OR {TenantPredicate("r.tenant_id")}));
            """;

        // The items of the run itself, in the order they were reported. The tenant
        // join is the read-side guard: another tenant's run id reads an empty list.
        SelectNonTokenUsage = $"""
            SELECT n.id, n.run_id, n.node_name, n.unit, n.quantity, n.cost, n.currency, n.estimated,
                   n.provider, n.model, n.created_at
            FROM {Table("run_non_token_usage")} n
            JOIN {Table("runs")} r ON r.id = n.run_id
            WHERE n.run_id = @run_id AND {TenantPredicate("r.tenant_id")}
            ORDER BY n.created_at, n.id;
            """;

        DeleteExperiment = $"""
            DELETE FROM {Table("experiments")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name AND status <> 1;
            """;

        SelectTraceByRun = $"""
            SELECT id, trace_id, run_id, tenant_id, started_at, ended_at
            FROM {Table("traces")}
            WHERE run_id = @run_id AND {TenantPredicate("tenant_id")};
            """;

        SelectSpans = $"""
            SELECT id, parent_span_id, span_id, name, kind, started_at, ended_at, attributes, status
            FROM {Table("spans")}
            WHERE trace_id = @trace_id
            ORDER BY started_at, id;
            """;

        // 🚨 New columns are ALWAYS appended at the end: SqlToolApprovalRuleStore.ReadRule
        // reads argument_conditions by fixed ordinal 7 and source_fingerprint by 8
        SelectToolApprovalRules = $"""
            SELECT id, tenant_id, agent_name, tool_name, arguments_hash, created_by, created_at, argument_conditions, source_fingerprint
            FROM {Table("tool_approval_rules")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY created_at DESC;
            """;

        DeleteToolApprovalRule = $"""
            DELETE FROM {Table("tool_approval_rules")}
            WHERE id = @id AND {TenantPredicate("tenant_id")};
            """;

        SelectMcpServers = $"""
            SELECT {McpServerColumns}
            FROM {Table("mcp_servers")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        SelectMcpServer = $"""
            SELECT {McpServerColumns}
            FROM {Table("mcp_servers")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        UpdateMcpServerOAuthIssuer = $"""
            UPDATE {Table("mcp_servers")}
            SET oauth_issuer = @oauth_issuer
            WHERE {TenantPredicate("tenant_id")}
              AND id = @id
              AND ((@expected IS NULL AND oauth_issuer IS NULL) OR oauth_issuer = @expected);
            """;

        DeleteMcpServer = $"DELETE FROM {Table("mcp_servers")} WHERE {TenantPredicate("tenant_id")} AND name = @name;";

        SelectTenants = $"""
            SELECT id, slug, display_name, created_at
            FROM {Table("tenants")}
            ORDER BY slug;
            """;

        DeleteTenant = $"DELETE FROM {Table("tenants")} WHERE slug = @slug;";

        InsertAttachment = $"""
            INSERT INTO {Table("attachments")}
                (id, tenant_id, session_id, run_id, file_name, media_type, byte_size, sha256,
                 content, external_uri, created_by, created_at)
            VALUES
                (@id, @tenant_id, @session_id, @run_id, @file_name, @media_type, @byte_size, @sha256,
                 @content, @external_uri, @created_by, @created_at);
            """;

        SelectAttachment = $"""
            SELECT id, tenant_id, session_id, run_id, file_name, media_type, byte_size, sha256, created_by, created_at
            FROM {Table("attachments")}
            WHERE {TenantPredicate("tenant_id")} AND id = @id;
            """;

        // content is read only when requested.
        SelectAttachmentContent = $"""
            SELECT content, external_uri, media_type
            FROM {Table("attachments")}
            WHERE {TenantPredicate("tenant_id")} AND id = @id;
            """;

        // The external content is deleted BEFORE the row: the row is the
        // only record of where the content is, so it is read first.
        SelectAttachmentExternalUri = $"""
            SELECT external_uri
            FROM {Table("attachments")}
            WHERE {TenantPredicate("tenant_id")} AND id = @id;
            """;

        SelectAttachmentExternalUrisBySession = $"""
            SELECT id, external_uri
            FROM {Table("attachments")}
            WHERE {TenantPredicate("tenant_id")} AND session_id = @session_id;
            """;

        SelectAgentFile = $"""
            SELECT content
            FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name AND path = @path;
            """;

        DeleteAgentFile = $"""
            DELETE FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name AND path = @path;
            """;

        // The size is the column the writer fills, never the content: the content can be ciphertext, and SQL Server
        // keeps text as UTF-16. The third column counts the rows written before the column existed.
        SelectAgentFileTreeUsage = $"""
            SELECT COUNT(*), COALESCE(SUM(content_bytes), 0), COUNT(*) - COUNT(content_bytes)
            FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND path LIKE @prefix_like ESCAPE '\';
            """;

        SelectUnsizedAgentFileTree = $"""
            SELECT agent_name, path, content
            FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND path LIKE @prefix_like ESCAPE '\' AND content_bytes IS NULL;
            """;

        // A write that came after the row was read has sized it already; the stale size then changes no row.
        UpdateAgentFileContentBytes = $"""
            UPDATE {Table("agent_files")}
            SET content_bytes = @content_bytes
            WHERE {TenantPredicate("tenant_id")} AND agent_name = @agent_name AND path = @path AND content_bytes IS NULL;
            """;

        SelectAgentFileTree = $"""
            SELECT path, content
            FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND path LIKE @prefix_like ESCAPE '\'
            ORDER BY path;
            """;

        // No ORDER BY: the caller sorts by ordinal, which no collation of the three databases does alike.
        SelectAgentFileTreeItems = $"""
            SELECT path, content_bytes, updated_at
            FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND path LIKE @prefix_like ESCAPE '\';
            """;

        SelectAgentFileTreeFile = $"""
            SELECT content
            FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND path = @path;
            """;

        DeleteAgentFileTree = $"""
            DELETE FROM {Table("agent_files")}
            WHERE {TenantPredicate("tenant_id")} AND path LIKE @prefix_like ESCAPE '\';
            """;

        SelectWorkflow = $"""
            SELECT definition, version, updated_at
            FROM {Table("workflows")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        SelectWorkflows = $"""
            SELECT definition, version, updated_at, name
            FROM {Table("workflows")}
            WHERE {TenantPredicate("tenant_id")}
            ORDER BY name;
            """;

        DeleteWorkflow = $"DELETE FROM {Table("workflows")} WHERE {TenantPredicate("tenant_id")} AND name = @name;";

        // The history has no foreign key to `workflows` on purpose: deleting a workflow keeps
        // its versions, so a number is never given to a second content.
        InsertWorkflowVersion = $"""
            INSERT INTO {Table("workflow_definition_versions")} (tenant_id, name, version, definition, created_at)
            VALUES (@tenant_id, @name, @version, @definition, @created_at);
            """;

        SelectWorkflowVersion = $"""
            SELECT definition, created_at
            FROM {Table("workflow_definition_versions")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name AND version = @version;
            """;

        SelectNextWorkflowVersion = $"""
            SELECT COALESCE(MAX(version), 0) + 1
            FROM {Table("workflow_definition_versions")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name;
            """;

        // The save takes the larger of the counter and the agent's own row, because a process of an older release
        // writes the row without touching the counter; the forecast takes the same larger one.
        SelectNextAgentDefinitionVersion = $"""
            SELECT CASE WHEN counters.last_version > agents.version THEN counters.last_version ELSE agents.version END + 1
            FROM (SELECT COALESCE(MAX(last_version), 0) AS last_version
                    FROM {Table("agent_definition_version_counters")}
                   WHERE {TenantPredicate("tenant_id")} AND name = @name) AS counters
            CROSS JOIN (SELECT COALESCE(MAX(version), 0) AS version
                          FROM {Table("agent_definitions")}
                         WHERE {TenantPredicate("tenant_id")} AND name = @name) AS agents;
            """;

        SelectWorkflowVersions = $"""
            SELECT definition, version, created_at
            FROM {Table("workflow_definition_versions")}
            WHERE {TenantPredicate("tenant_id")} AND name = @name
            ORDER BY version DESC;
            """;

        // Tracon generates the checkpoint id; a conflict means only that
        // the same id was written twice, and that is an error -- it is not
        // silently skipped, so there is NO ON CONFLICT clause.
        InsertWorkflowCheckpoint = $"""
            INSERT INTO {Table("workflow_checkpoints")}
                (id, tenant_id, session_id, checkpoint_id, parent_id, run_id, state, state_schema_version, state_maf_version, created_at)
            VALUES (@id, @tenant_id, @session_id, @checkpoint_id, @parent_id, @run_id, @state, @state_schema_version, @state_maf_version, @created_at);
            """;

        SelectWorkflowCheckpoint = $"""
            SELECT state
            FROM {Table("workflow_checkpoints")}
            WHERE {TenantPredicate("tenant_id")} AND session_id = @session_id AND checkpoint_id = @checkpoint_id;
            """;

        // The state payload is DELIBERATELY not selected: this is a list of
        // metadata, and carrying kilobytes of opaque JSON next to every row
        // would make the UI's checkpoint list unopenable.
        SelectWorkflowCheckpoints = $"""
            SELECT id, tenant_id, session_id, checkpoint_id, parent_id, run_id, created_at, state_schema_version, state_maf_version
            FROM {Table("workflow_checkpoints")}
            WHERE {TenantPredicate("tenant_id")} AND session_id = @session_id
            ORDER BY created_at, checkpoint_id;
            """;

        SelectWorkflowCheckpointsByRun = $"""
            SELECT id, tenant_id, session_id, checkpoint_id, parent_id, run_id, created_at, state_schema_version, state_maf_version
            FROM {Table("workflow_checkpoints")}
            WHERE {TenantPredicate("tenant_id")} AND run_id = @run_id
            ORDER BY created_at, checkpoint_id;
            """;

    }
}
