using Tracon.PostgreSql.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.PostgreSql.IntegrationTests.Contracts;

/// <summary>Runs the contract tests against the PostgreSQL implementation.</summary>
public sealed class PostgresAgentDefinitionStoreContractTests(PostgresSchemaFixture schema)
    : AgentDefinitionStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IAgentDefinitionStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.AgentDefinitions;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresSkillScriptGrantContractTests(PostgresSchemaFixture schema)
    : SkillScriptGrantContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ISkillScriptGrantStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.SkillScriptGrants;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresAuditLogContractTests(PostgresSchemaFixture schema)
    : AuditLogContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresRunStoreContractTests(PostgresSchemaFixture schema)
    : RunStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresSessionStoreContractTests(PostgresSchemaFixture schema)
    : SessionStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ISessionStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Sessions;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresToolInvocationContractTests(PostgresSchemaFixture schema)
    : ToolInvocationContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Runs;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresNonTokenUsageContractTests(PostgresSchemaFixture schema)
    : NonTokenUsageContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Runs;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresAttachmentStoreContractTests(PostgresSchemaFixture schema)
    : AttachmentStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IAttachmentStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Attachments;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresTraceStoreContractTests(PostgresSchemaFixture schema)
    : TraceStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresWorkflowDefinitionStoreContractTests(PostgresSchemaFixture schema)
    : WorkflowDefinitionStoreContract, IClassFixture<PostgresSchemaFixture>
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
    protected override string RawNowExpression => "now()";

    /// <inheritdoc />
    protected override async ValueTask ExecuteRawAsync(string sql) => await schema.Context.ExecuteAsync(sql);
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresWorkflowCheckpointStoreContractTests(PostgresSchemaFixture schema)
    : WorkflowCheckpointStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWorkflowCheckpointStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.WorkflowCheckpoints;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresJobStoreContractTests(PostgresSchemaFixture schema)
    : JobStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IJobStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Jobs;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresJobScheduleStoreContractTests(PostgresSchemaFixture schema)
    : JobScheduleStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IJobScheduleStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.JobSchedules;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresEvalStoreContractTests(PostgresSchemaFixture schema)
    : EvalStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresExperimentStoreContractTests(PostgresSchemaFixture schema)
    : ExperimentStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IExperimentStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Experiments;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresQuotaStoreContractTests(PostgresSchemaFixture schema)
    : QuotaStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IQuotaStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Quotas;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresRetentionPolicyStoreContractTests(PostgresSchemaFixture schema)
    : RetentionPolicyStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRetentionPolicyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.RetentionPolicies;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresWebhookStoreContractTests(PostgresSchemaFixture schema)
    : WebhookStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWebhookStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.Webhooks;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresApiKeyStoreContractTests(PostgresSchemaFixture schema)
    : ApiKeyStoreContract, IClassFixture<PostgresSchemaFixture>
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
public sealed class PostgresNamedIdentityApiKeyStoreContractTests(PostgresSchemaFixture schema)
    : ApiKeyStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresTenantProviderBindingStoreContractTests(PostgresSchemaFixture schema)
    : TenantProviderBindingStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ITenantProviderBindingStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.TenantProviderBindings;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresInboundTriggerStoreContractTests(PostgresSchemaFixture schema)
    : InboundTriggerStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IInboundTriggerStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.InboundTriggers;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresTenantEgressPolicyStoreContractTests(PostgresSchemaFixture schema)
    : TenantEgressPolicyStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ITenantEgressPolicyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.TenantEgressPolicies;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresTenantToolPolicyStoreContractTests(PostgresSchemaFixture schema)
    : TenantToolPolicyStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ITenantToolPolicyStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.TenantToolPolicies;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresVoiceSessionStoreContractTests(PostgresSchemaFixture schema)
    : VoiceSessionStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IVoiceSessionStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.VoiceSessions;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresRunScoreStoreContractTests(PostgresSchemaFixture schema)
    : RunScoreStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IRunScoreStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.RunScores;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresSingletonLeaseStoreContractTests(PostgresSchemaFixture schema)
    : SingletonLeaseStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<ISingletonLeaseStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.SingletonLeases;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresRateLimitCounterStoreContractTests(PostgresSchemaFixture schema)
    : RateLimitCounterStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresIdempotencyStoreContractTests(PostgresSchemaFixture schema)
    : IdempotencyStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IIdempotencyStore> CreateStoreAsync()
    {
        await schema.ResetAsync();
        return schema.Context.IdempotencyKeys;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresAgentSkillStoreContractTests(PostgresSchemaFixture schema)
    : AgentSkillStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IAgentSkillStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.AgentSkills;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresToolApprovalRuleStoreContractTests(PostgresSchemaFixture schema)
    : ToolApprovalRuleStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IToolApprovalRuleStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.ApprovalRules;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresMcpServerStoreContractTests(PostgresSchemaFixture schema)
    : McpServerStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IMcpServerStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.McpServers;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresRetentionStoreContractTests(PostgresSchemaFixture schema)
    : RetentionStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
#pragma warning disable MAAI001 // AgentFileStore "evaluation purposes only"; same rationale as in the product code.
public sealed class PostgresAgentFileStoreContractTests(PostgresSchemaFixture schema)
    : AgentFileStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresRunInputStoreContractTests(PostgresSchemaFixture schema)
    : RunInputStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresRunInjectionStoreContractTests(PostgresSchemaFixture schema)
    : RunInjectionStoreContract, IClassFixture<PostgresSchemaFixture>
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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresPendingApprovalStoreContractTests(PostgresSchemaFixture schema)
    : PendingApprovalStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IPendingApprovalStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.PendingApprovals;
    }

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

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresWorkflowResponseStoreContractTests(PostgresSchemaFixture schema)
    : WorkflowResponseStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWorkflowResponseStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.WorkflowResponses;
    }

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


/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresWorkflowRequestStoreContractTests(PostgresSchemaFixture schema)
    : WorkflowRequestStoreContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWorkflowRequestStore> CreateStoreAsync()
    {
        UseAmbientTenant(schema.Tenant);
        await schema.ResetAsync();
        return schema.Context.WorkflowRequests;
    }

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

/// <summary>The takeover race of the idempotency store, on PostgreSQL.</summary>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class PostgresIdempotencyTakeoverRaceTests(PostgresSchemaFixture schema)
    : SqlIdempotencyTakeoverRaceContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IIdempotencyStore> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.IdempotencyKeys;
    }
}

/// <summary>The race of writers that save one new record with one identifier, on PostgreSql.</summary>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class PostgresUpsertSameNewKeyRaceTests(PostgresSchemaFixture schema)
    : SqlUpsertSameNewKeyRaceContract, IClassFixture<PostgresSchemaFixture>
{
    /// <inheritdoc />
    protected override async ValueTask<IWebhookStore> OpenAsync()
    {
        await schema.ResetAsync();

        return schema.Context.Webhooks;
    }
}

/// <inheritdoc cref="PostgresAgentDefinitionStoreContractTests" />
public sealed class PostgresProviderFileStoreContractTests(PostgresSchemaFixture schema)
    : ProviderFileStoreContract, IClassFixture<PostgresSchemaFixture>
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
