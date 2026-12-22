using Tracon.SqlServer.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.SqlServer.IntegrationTests.Contracts;

/// <summary>Runs the contract tests against the SQL Server implementation.</summary>
public sealed class SqlServerAgentDefinitionStoreContractTests(SqlServerSchemaFixture schema)
    : AgentDefinitionStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IAgentDefinitionStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.AgentDefinitions;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerSkillScriptGrantContractTests(SqlServerSchemaFixture schema)
    : SkillScriptGrantContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ISkillScriptGrantStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.SkillScriptGrants;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerAuditLogContractTests(SqlServerSchemaFixture schema)
    : AuditLogContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IAuditLog> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.AuditLog;
    }

    /// <inheritdoc />
    protected override bool SupportsRawTamper => true;

    /// <inheritdoc />
    protected override bool KeyedLogsShareStorage => true;

    /// <inheritdoc />
    protected override ValueTask<IAuditLog?> CreateKeyedLogAsync(string? signingKeyId, IReadOnlyDictionary<string, byte[]> keys)
        => ValueTask.FromResult<IAuditLog?>(new SqlAuditLog(
            schema.Context.StoreContext,
            schema.Context.TenantContext,
            AuditChainKeyRing.Create(signingKeyId, keys)));

    /// <inheritdoc />
    protected override string QualifiedAuditLogTable => $"{schema.Context.SchemaName}.audit_log";

    /// <inheritdoc />
    protected override async ValueTask ExecuteRawAsync(string sql) => await schema.Context.ExecuteAsync(sql);
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerRunStoreContractTests(SqlServerSchemaFixture schema)
    : RunStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override bool AppendsEventGroupsAtomically => true;

    protected override bool PromotesQueuedRunsAtomically => true;

    protected override bool MarksAStartedRunAlive => true;

    /// <inheritdoc />
    protected override async ValueTask<IRunStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Runs;
    }

    /// <inheritdoc />
    protected override ValueTask<IRunScoreStore?> CreateScoreStoreAsync()
        => ValueTask.FromResult<IRunScoreStore?>(schema.Context.RunScores);
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerSessionStoreContractTests(SqlServerSchemaFixture schema)
    : SessionStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ISessionStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Sessions;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerToolInvocationContractTests(SqlServerSchemaFixture schema)
    : ToolInvocationContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Runs;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerNonTokenUsageContractTests(SqlServerSchemaFixture schema)
    : NonTokenUsageContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Runs;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerAttachmentStoreContractTests(SqlServerSchemaFixture schema)
    : AttachmentStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IAttachmentStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Attachments;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerTraceStoreContractTests(SqlServerSchemaFixture schema)
    : TraceStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ITraceStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Traces;
    }

    /// <summary>
    /// <c>traces.run_id</c> is a foreign key; a span cannot be written without a
    /// run record.
    /// </summary>
    protected override async ValueTask SeedRunAsync(Guid runId)
        => await schema.Context.Runs.StartRunAsync(TestData.Run(runId));
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerWorkflowDefinitionStoreContractTests(SqlServerSchemaFixture schema)
    : WorkflowDefinitionStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWorkflowDefinitionStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Workflows;
    }

    /// <inheritdoc />
    protected override bool SupportsRawHistory => true;

    /// <inheritdoc />
    protected override string QualifiedWorkflowHistoryTable => $"{schema.Context.SchemaName}.workflow_definition_versions";

    /// <inheritdoc />
    protected override string RawNowExpression => "SYSDATETIMEOFFSET()";

    /// <inheritdoc />
    protected override async ValueTask ExecuteRawAsync(string sql) => await schema.Context.ExecuteAsync(sql);
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerWorkflowCheckpointStoreContractTests(SqlServerSchemaFixture schema)
    : WorkflowCheckpointStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWorkflowCheckpointStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.WorkflowCheckpoints;
    }

    /// <summary>The identifier columns of the SQL Server schema are as wide as the dialect's limit.</summary>
    /// <inheritdoc />
    protected override int? ExternalKeyLimit => new SqlServerDialect("dbo").ExternalKeyLimit;
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerJobStoreContractTests(SqlServerSchemaFixture schema)
    : JobStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IJobStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Jobs;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerJobScheduleStoreContractTests(SqlServerSchemaFixture schema)
    : JobScheduleStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IJobScheduleStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.JobSchedules;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerEvalStoreContractTests(SqlServerSchemaFixture schema)
    : EvalStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IEvalStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Evals;
    }

    /// <inheritdoc />
    protected override bool SupportsRawSql => true;

    /// <inheritdoc />
    protected override string QualifiedEvalCasesTable => $"{schema.Context.SchemaName}.eval_cases";

    /// <inheritdoc />
    protected override async ValueTask ExecuteRawAsync(string sql) => await schema.Context.ExecuteAsync(sql);
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerExperimentStoreContractTests(SqlServerSchemaFixture schema)
    : ExperimentStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IExperimentStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Experiments;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerQuotaStoreContractTests(SqlServerSchemaFixture schema)
    : QuotaStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IQuotaStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Quotas;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerRetentionPolicyStoreContractTests(SqlServerSchemaFixture schema)
    : RetentionPolicyStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRetentionPolicyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.RetentionPolicies;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerWebhookStoreContractTests(SqlServerSchemaFixture schema)
    : WebhookStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWebhookStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Webhooks;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerApiKeyStoreContractTests(SqlServerSchemaFixture schema)
    : ApiKeyStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IApiKeyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.ApiKeys;
    }
}

/// <summary>
/// The API key contract for an installation whose identity is named <c>acme</c>, on the same schema as the default one.
/// </summary>
public sealed class SqlServerNamedIdentityApiKeyStoreContractTests(SqlServerSchemaFixture schema)
    : ApiKeyStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override string KeyPrefix => "acme_";

    /// <summary>A key issued before the installation named its identity keeps working: a key is found by its hash.</summary>
    [Fact]
    public async Task A_key_issued_under_the_default_prefix_is_still_found()
    {
        var issued = await schema.Context.ApiKeys.CreateAsync(new ApiKeyDraft
        {
            TenantId = "test",
            Name = "before",
            Scopes = [ApiKeyScope.RunsRead],
        });

        issued.PlaintextKey.ShouldStartWith("ap_");

        var found = await Store.FindByHashAsync(ApiKeyGenerator.ComputeHash(issued.PlaintextKey));

        found.ShouldNotBeNull().Id.ShouldBe(issued.Record.Id);
    }

    /// <inheritdoc />
    protected override async ValueTask<IApiKeyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.NamedIdentityApiKeys;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerTenantProviderBindingStoreContractTests(SqlServerSchemaFixture schema)
    : TenantProviderBindingStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ITenantProviderBindingStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.TenantProviderBindings;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerInboundTriggerStoreContractTests(SqlServerSchemaFixture schema)
    : InboundTriggerStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IInboundTriggerStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.InboundTriggers;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerTenantEgressPolicyStoreContractTests(SqlServerSchemaFixture schema)
    : TenantEgressPolicyStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ITenantEgressPolicyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.TenantEgressPolicies;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerTenantToolPolicyStoreContractTests(SqlServerSchemaFixture schema)
    : TenantToolPolicyStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ITenantToolPolicyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.TenantToolPolicies;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerVoiceSessionStoreContractTests(SqlServerSchemaFixture schema)
    : VoiceSessionStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IVoiceSessionStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.VoiceSessions;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerRunScoreStoreContractTests(SqlServerSchemaFixture schema)
    : RunScoreStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunScoreStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.RunScores;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerSingletonLeaseStoreContractTests(SqlServerSchemaFixture schema)
    : SingletonLeaseStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ISingletonLeaseStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.SingletonLeases;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerRateLimitCounterStoreContractTests(SqlServerSchemaFixture schema)
    : RateLimitCounterStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override bool RemovesEndedWindows => true;

    /// <inheritdoc />
    protected override async ValueTask<IRateLimitCounterStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.RateLimitCounters;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerIdempotencyStoreContractTests(SqlServerSchemaFixture schema)
    : IdempotencyStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IIdempotencyStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.IdempotencyKeys;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerAgentSkillStoreContractTests(SqlServerSchemaFixture schema)
    : AgentSkillStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IAgentSkillStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.AgentSkills;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerToolApprovalRuleStoreContractTests(SqlServerSchemaFixture schema)
    : ToolApprovalRuleStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IToolApprovalRuleStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.ApprovalRules;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerMcpServerStoreContractTests(SqlServerSchemaFixture schema)
    : McpServerStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IMcpServerStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.McpServers;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerRetentionStoreContractTests(SqlServerSchemaFixture schema)
    : RetentionStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRetentionStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.RetentionData;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The voice-session-record target was chosen: it has its own <c>tenant_id</c>
    /// column, carries no foreign key, and can be seeded with a single write.
    /// </remarks>
    protected override async ValueTask SeedOldRowAsync(string tenantId)
        => await schema.Context.VoiceSessions.SaveAsync(new VoiceSessionRecord
        {
            Id = TraconId.NewId(),
            TenantId = tenantId,
            SessionId = $"session-{Guid.NewGuid():N}",
            AgentName = "support",
            StartedAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EndedAt = new DateTimeOffset(2020, 1, 1, 0, 5, 0, TimeSpan.Zero),
            Turns = 1,
        });

    /// <inheritdoc />
    protected override async ValueTask SeedOldRowAsync(string tenantId, DateTimeOffset startedAt)
        => await schema.Context.VoiceSessions.SaveAsync(new VoiceSessionRecord
        {
            Id = TraconId.NewId(),
            TenantId = tenantId,
            SessionId = $"session-{Guid.NewGuid():N}",
            AgentName = "support",
            StartedAt = startedAt,
            EndedAt = startedAt.AddMinutes(5),
            Turns = 1,
        });
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
#pragma warning disable MAAI001 // AgentFileStore "evaluation purposes only"; same rationale as in the product code.
public sealed class SqlServerAgentFileStoreContractTests(SqlServerSchemaFixture schema)
    : AgentFileStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<Microsoft.Agents.AI.AgentFileStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.AgentFiles;
    }

    /// <inheritdoc />
    protected override void EnterRunScope()
        => TraconRunContext.SetCurrent(new AgentRunScope
        {
            RunId = Guid.NewGuid(),
            RootRunId = Guid.NewGuid(),
            AgentName = "isolation-agent",
        });

    /// <inheritdoc />
    protected override void ExitRunScope() => TraconRunContext.SetCurrent(null);
}
#pragma warning restore MAAI001

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerRunInputStoreContractTests(SqlServerSchemaFixture schema)
    : RunInputStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunInputStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.RunInputs;
    }

    /// <summary>
    /// <c>run_inputs.run_id</c> is a foreign key to the <c>runs</c> table; the row
    /// must exist before an input is written.
    /// </summary>
    /// <inheritdoc />
    protected override async ValueTask PrepareRunAsync(Guid runId, string tenantId)
        => await schema.Context.Runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "contract",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = tenantId,
        });
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerRunInjectionStoreContractTests(SqlServerSchemaFixture schema)
    : RunInjectionStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunInjectionStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.RunInjections;
    }

    /// <inheritdoc />
    protected override async ValueTask PrepareRunAsync(Guid runId, string tenantId)
        => await schema.Context.Runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "contract",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = tenantId,
        });
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerPendingApprovalStoreContractTests(SqlServerSchemaFixture schema)
    : PendingApprovalStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IPendingApprovalStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.PendingApprovals;
    }

    /// <summary>The identifier columns of the SQL Server schema are as wide as the dialect's limit.</summary>
    /// <inheritdoc />
    protected override int? ExternalKeyLimit => new SqlServerDialect("dbo").ExternalKeyLimit;

    /// <summary>
    /// <c>pending_approvals.run_id</c> is a foreign key to the <c>runs</c> table;
    /// the row must exist before an approval is written.
    /// </summary>
    /// <inheritdoc />
    protected override async ValueTask PrepareRunAsync(Guid runId, string tenantId)
        => await schema.Context.Runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "contract",
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = tenantId,
        });
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerWorkflowResponseStoreContractTests(SqlServerSchemaFixture schema)
    : WorkflowResponseStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWorkflowResponseStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.WorkflowResponses;
    }

    /// <summary>The identifier columns of the SQL Server schema are as wide as the dialect's limit.</summary>
    /// <inheritdoc />
    protected override int? ExternalKeyLimit => new SqlServerDialect("dbo").ExternalKeyLimit;

    /// <summary>
    /// <c>workflow_responses.source_run_id</c> is a foreign key to the <c>runs</c> table;
    /// the row must exist before an answer is recorded.
    /// </summary>
    /// <inheritdoc />
    protected override async ValueTask PrepareRunAsync(Guid runId, string tenantId, string sessionId)
        => await schema.Context.Runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "contract",
            Kind = RunKind.Workflow,
            WorkflowName = "contract",
            SessionId = sessionId,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = tenantId,
        });

    /// <summary>
    /// Erases through the data subject store: the measurement that the source run's cascade
    /// reaches <c>workflow_responses</c> with no target of its own.
    /// </summary>
    /// <inheritdoc />
    protected override async ValueTask<bool> EraseRunAsync(Guid runId, string tenantId)
    {
        await schema.Context.DataSubjects.EraseAsync(
            tenantId,
            new DataSubjectScope { SessionIds = [], RunIds = [runId], ConversationIds = [] },
            static (_, _) => default);

        return true;
    }
}


/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerWorkflowRequestStoreContractTests(SqlServerSchemaFixture schema)
    : WorkflowRequestStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWorkflowRequestStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.WorkflowRequests;
    }

    /// <summary>The identifier columns of the SQL Server schema are as wide as the dialect's limit.</summary>
    /// <inheritdoc />
    protected override int? ExternalKeyLimit => new SqlServerDialect("dbo").ExternalKeyLimit;

    /// <summary>
    /// <c>workflow_requests.run_id</c> is a foreign key to the <c>runs</c> table;
    /// the row must exist before a request is recorded.
    /// </summary>
    /// <inheritdoc />
    protected override async ValueTask PrepareRunAsync(Guid runId, string tenantId, string sessionId)
        => await schema.Context.Runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "contract",
            Kind = RunKind.Workflow,
            WorkflowName = "contract",
            SessionId = sessionId,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = tenantId,
        });

    /// <summary>
    /// A run waits when its row says so: the stranded-run case needs a run that is
    /// <c>AwaitingInput</c>, which the inbox row alone does not make.
    /// </summary>
    /// <inheritdoc />
    protected override async ValueTask<bool> SetRunStatusAsync(Guid runId, string tenantId, RunStatus status)
    {
        await schema.Context.Runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = status,
            CompletedAt = DateTimeOffset.UtcNow,
            TenantId = tenantId,
        });

        return true;
    }

    /// <summary>
    /// Erases through the data subject store: the measurement that the run's cascade
    /// reaches <c>workflow_requests</c> with no target of its own.
    /// </summary>
    /// <inheritdoc />
    protected override async ValueTask<bool> EraseRunAsync(Guid runId, string tenantId)
    {
        await schema.Context.DataSubjects.EraseAsync(
            tenantId,
            new DataSubjectScope { SessionIds = [], RunIds = [runId], ConversationIds = [] },
            static (_, _) => default);

        return true;
    }
}

/// <summary>The takeover race of the idempotency store, on SQL Server.</summary>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class SqlServerIdempotencyTakeoverRaceTests(SqlServerSchemaFixture schema)
    : SqlIdempotencyTakeoverRaceContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IIdempotencyStore> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.IdempotencyKeys;
    }
}

/// <summary>The race of writers that save one new record with one identifier, on SqlServer.</summary>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class SqlServerUpsertSameNewKeyRaceTests(SqlServerSchemaFixture schema)
    : SqlUpsertSameNewKeyRaceContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWebhookStore> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.Webhooks;
    }
}

/// <inheritdoc cref="SqlServerAgentDefinitionStoreContractTests" />
public sealed class SqlServerProviderFileStoreContractTests(SqlServerSchemaFixture schema)
    : ProviderFileStoreContract, IClassFixture<SqlServerSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IProviderFileStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.ProviderFiles;
    }

    /// <inheritdoc />
    protected override async ValueTask<Guid> AddAttachmentAsync(string tenantId)
        => (await schema.Context.Attachments.SaveAsync(new AttachmentContent
        {
            TenantId = tenantId,
            FileName = "report.pdf",
            MediaType = "application/pdf",
            Data = new byte[] { 0x25, 0x50, 0x44, 0x46 },
        })).Id;

    /// <inheritdoc />
    protected override async ValueTask RemoveAttachmentAsync(string tenantId, Guid attachmentId)
        => await schema.Context.Attachments.DeleteAsync(tenantId, attachmentId);
}
