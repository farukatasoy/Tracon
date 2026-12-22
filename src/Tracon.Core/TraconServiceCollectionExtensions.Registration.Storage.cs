using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

public static partial class TraconServiceCollectionExtensions
{
    private static void RegisterStorageAndJobs(IServiceCollection services)
    {
        // In-memory stores are registered wrapped with the audit-writing
        // decorators. The persistence package (Tracon.PostgreSql) wraps its
        // own implementations with the same decorators (see UsePostgreSql);
        // this way the audit trail works identically no matter which store is
        // registered.
        services.TryAddTraconDefault<IAgentDefinitionStore>(static provider => new AuditingAgentDefinitionStore(
            new InMemoryAgentDefinitionStore(provider.GetRequiredService<ITenantContext>()),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingAgentDefinitionStore>>(),
            provider.GetRequiredService<TraconMetrics>()));
        // A skill carries instructions AND server-side scripts, so saving or
        // deleting one enters the audit trail for the same reason an agent
        // definition does. Its script GRANT store was already audited
        // while the skill itself was not, which recorded who permitted a
        // script to run but not who wrote it.
        services.TryAddTraconDefault<IAgentSkillStore>(static provider => new AuditingAgentSkillStore(
            new InMemoryAgentSkillStore(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingAgentSkillStore>>(),
            provider.GetRequiredService<TraconMetrics>()));
        services.TryAddSingleton(static provider => new AgentSkillCatalog(
            provider.GetServices<CodeSkillRegistration>(),
            provider.GetRequiredService<IAgentSkillStore>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<IOptions<TraconOptions>>(),
            // Present only after UseSkillScripts; the catalog then finds disk skills too.
            provider.GetService<SkillScriptSupport>()));
        // Run/message scores. Registered BEFORE IRunStore:
        // InMemoryRunStore.GetStatisticsAsync's summary calculation obtains
        // this shared single instance via DI (see the InMemoryRunStore constructor).
        //
        // The agent name resolver closure captures `provider` but does not call
        // GetRequiredService<IRunStore>() until it actually RUNS (inside a later
        // SummarizeAsync call) -- IRunStore's own factory needs IRunScoreStore,
        // so resolving it eagerly here would be a constructor-time cycle
        services.TryAddTraconDefault<IRunScoreStore>(provider => new InMemoryRunScoreStore(
            provider.GetRequiredService<ITenantContext>(),
            (runId, cancellationToken) => ResolveScoredRunAgentNameAsync(provider, runId, cancellationToken)));
        // TimeProvider may not be registered, so it is read with GetService (the same clock the heartbeat
        // writer marks a run with, which is what the store ages it by).
        services.TryAddTraconDefault<IRunStore>(static provider => new InMemoryRunStore(
            provider.GetRequiredService<IRunScoreStore>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<TimeProvider>()));

        // Run inputs. The store is always registered (stores are
        // first-class) - replay works even without a SQL provider. Persistent
        // providers replace this with their own implementations.
        services.TryAddTraconDefault<IRunInputStore, InMemoryRunInputStore>();

        // Injected messages for running agent runs. Always registered like
        // run inputs; persistent SQL providers replace this default so an
        // injection accepted on any instance reaches the executing instance.
        services.TryAddTraconDefault<IRunInjectionStore, InMemoryRunInjectionStore>();

        // Async approval inbox. The store is always registered (the
        // SAME rationale): if a queued run requests approval, the
        // store works even without a persistent provider. Persistent providers
        // replace this with their own implementations.
        services.TryAddTraconDefault<IPendingApprovalStore>(static provider => new InMemoryPendingApprovalStore(
            provider.GetRequiredService<ITenantContext>()));

        // Answers to workflow requests. Always registered, like the approval
        // inbox: the respond endpoint records every answer, and a Single-answer workflow
        // claims its request here. Persistent providers replace it.
        services.TryAddTraconDefault<IWorkflowResponseStore>(static provider => new InMemoryWorkflowResponseStore(
            provider.GetRequiredService<ITenantContext>()));

        // The inbox of workflow requests. Always registered, like the answers above:
        // a run that waits writes its rows here, and the expiry reads them. Persistent
        // providers replace it.
        services.TryAddTraconDefault<IWorkflowRequestStore>(static provider => new InMemoryWorkflowRequestStore(
            provider.GetRequiredService<ITenantContext>()));

        // Script run permissions. The store is always registered; the run
        // feature itself is DISABLED until UseSkillScripts is called. The mere
        // existence of a permission record runs nothing by itself.
        services.TryAddTraconDefault<ISkillScriptGrantStore>(static provider => new AuditingSkillScriptGrantStore(
            new InMemorySkillScriptGrantStore(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingSkillScriptGrantStore>>(),
            provider.GetRequiredService<TraconMetrics>(),
                provider.GetService<TimeProvider>()));

        services.TryAddTraconDefault<ISessionStore>(static provider => new AuditingSessionStore(
            new InMemorySessionStore(provider.GetRequiredService<ITenantContext>()),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingSessionStore>>(),
            provider.GetRequiredService<TraconMetrics>()));
        services.TryAddTraconDefault<ITraceStore>(static provider => new InMemoryTraceStore(
            provider.GetRequiredService<ITenantContext>()));
        // Voice session records. Registered whether or not a voice layer is on: a host that runs its conversations on
        // another platform writes their summaries here, and the list endpoint and the console read them like any other.
        // A persistent provider replaces it like every other store.
        services.TryAddTraconDefault<IVoiceSessionStore, InMemoryVoiceSessionStore>();
        services.TryAddTraconDefault<IToolApprovalRuleStore>(static provider => new AuditingToolApprovalRuleStore(
            new InMemoryToolApprovalRuleStore(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingToolApprovalRuleStore>>(),
            provider.GetRequiredService<TraconMetrics>()));
        services.TryAddTraconDefault<IMcpServerStore>(static provider => new AuditingMcpServerStore(
            new InMemoryMcpServerStore(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingMcpServerStore>>(),
            provider.GetRequiredService<TraconMetrics>()));
        // Attachment store and type guard. When IAttachmentStorage is not
        // registered, content lives directly in memory (in production: the database).
        services.TryAddSingleton<AttachmentTypeGuard>();
        services.TryAddTraconDefault<IAttachmentStore>(
            static provider => new InMemoryAttachmentStore(provider.GetService<IAttachmentStorage>()));

        // Provider file copies of attachments (Tracon:Attachments:ProviderFiles). The map is always registered; the
        // collector that deletes copies runs while the feature is on, and always over a durable map.
        services.TryAddTraconDefault<IProviderFileStore>(static provider => new InMemoryProviderFileStore(
            provider.GetRequiredService<IAttachmentStore>(),
            provider.GetService<TimeProvider>()));
        services.TryAddSingleton<ProviderFileReapSignal>();
        services.TryAddSingleton(static provider => new ProviderFileReferences(
            provider.GetRequiredService<IProviderFileStore>(),
            provider.GetRequiredService<IAttachmentStore>(),
            provider.GetRequiredService<IOptions<TraconOptions>>(),
            provider.GetService<TraconMetrics>(),
            provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()));

        // Image generation uses the same attachment store as uploads and voice.
        // The writer is registered unconditionally, but it is reached only when
        // the conditional generate_image tool or its optional HTTP endpoint exists.
        services.TryAddSingleton<ImagePricing>();
        services.TryAddSingleton<ImageProviderSelection>();
        services.TryAddSingleton<ImageAttachmentWriter>();

        // The image models the host configured, for the pricing diagnostics. Options only: never a saved definition.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfiguredMediaModelSource, ConfiguredImageModels>());

        // Explicit factory, so the tenant's provider checks reach the
        // resolver by construction rather than by optional-parameter activation.
        services.TryAddSingleton(static provider => new ImageGeneratorResolver(
            provider,
            provider.GetRequiredService<ImageProviderSelection>(),
            provider.GetService<ITenantEgressPolicyStore>(),
            provider.GetService<ITenantProviderBindingStore>(),
            provider.GetService<TenantProviderCredentialResolver>(),
            provider.GetService<IOptions<TraconTenantProviderOptions>>()));

        // The host's own image calls: the same selection, tenant checks, masking and measurement the tool and endpoint apply.
        services.TryAddSingleton<IImageGenerationService>(static provider => new ImageGenerationService(
            provider.GetRequiredService<ImageProviderSelection>(),
            provider.GetRequiredService<ImageGeneratorResolver>(),
            provider.GetRequiredService<ImageAttachmentWriter>(),
            provider.GetRequiredService<ImagePricing>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<TimeProvider>()));

        // Workflow definitions and checkpoints. The stores are ALWAYS
        // registered; the execution engine, however, is DISABLED until
        // UseWorkflows() is called. This split is deliberate: the HTTP layer
        // must be able to list and manage definitions even without the
        // engine, only the "run" endpoint returns 501.
        services.TryAddTraconDefault<IWorkflowDefinitionStore>(static provider => new AuditingWorkflowDefinitionStore(
            new InMemoryWorkflowDefinitionStore(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingWorkflowDefinitionStore>>(),
            provider.GetRequiredService<TraconMetrics>()));
        services.TryAddTraconDefault<IWorkflowCheckpointStore, InMemoryWorkflowCheckpointStore>();

        // Job queue and scheduling stores. Same split as the
        // workflow stores: the stores are ALWAYS registered; the background
        // worker is turned on/off with TraconSchedulingOptions.RunWorker.
        // Neither of these two is wrapped with a decorator - the job queue
        // carries its own state machine, and an audit trail can be added here.
        services.TryAddTraconDefault<IJobStore, InMemoryJobStore>();
        services.TryAddTraconDefault<IJobScheduleStore, InMemoryJobScheduleStore>();

        // Rate-limit counter: the shared counter behind
        // Tracon:RateLimit:Scope = Deployment. The in-memory default adds no
        // database call and is what Scope = Instance never touches;
        // each SQL provider replaces it. DeploymentRateLimiter is the one place
        // that calls the store, so the endpoint filter and the inbound trigger
        // limiter share the same failure fallback and metric.
        services.TryAddTraconDefault<IRateLimitCounterStore, InMemoryRateLimitCounterStore>();

        // What the bound storage provider shares between processes. Not a store and not a contract
        // a consumer replaces: each provider package overwrites it, and only the production profile reads it.
        services.TryAddSingleton(StateSharing.InProcessMemory);
        services.TryAddSingleton(static provider => new DeploymentRateLimiter(
            provider.GetRequiredService<IRateLimitCounterStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<TraconMetrics>(),
            provider.GetService<ILogger<DeploymentRateLimiter>>()));

        // Inbound triggers: an external, signed event queues a run
        // through the SAME job queue as everything else. The store is always
        // registered; the accept endpoint is unauthenticated by
        // design (the pattern), so the dispatcher itself, not an
        // ASP.NET Core filter, verifies the signature. Explicit factories:
        // IConfiguration may not be registered outside ASP.NET Core hosting,
        // and the built-in DI container does not fill in constructor
        // parameters that carry a default value.
        services.TryAddTraconDefault<IInboundTriggerStore, InMemoryInboundTriggerStore>();
        services.TryAddSingleton(static provider => new InboundTriggerSecretResolver(
            provider.GetService<IConfiguration>(),
            provider.GetRequiredService<IOptionsMonitor<TraconInboundTriggerOptions>>(),
            provider.GetRequiredService<IOptions<TraconOptions>>()));
        services.TryAddSingleton(static provider => new InboundTriggerRateLimiter(
            provider.GetRequiredService<IOptionsMonitor<TraconInboundTriggerOptions>>(),
            provider.GetService<TimeProvider>(),
            provider.GetRequiredService<IOptionsMonitor<TraconRateLimitOptions>>(),
            provider.GetRequiredService<DeploymentRateLimiter>()));
        services.TryAddSingleton(static provider => new InboundTriggerDispatcher(
            provider.GetRequiredService<IInboundTriggerStore>(),
            provider.GetRequiredService<InboundTriggerSecretResolver>(),
            provider.GetRequiredService<InboundTriggerRateLimiter>(),
            provider.GetRequiredService<IIdempotencyStore>(),
            provider.GetRequiredService<IJobStore>(),
            provider.GetRequiredService<RunClosure>(),
            provider.GetRequiredService<IOptionsMonitor<TraconInboundTriggerOptions>>(),
            provider.GetService<TimeProvider>(),
            new InboundTriggerJobStamps(provider.GetService<IRunAttributionContext>(), provider.GetService<IWorkflowLaneSource>()),
            provider.GetService<ILogger<InboundTriggerDispatcher>>()));

        // 🚨 Every handler -- built-in and consumer alike -- is registered
        // SCOPED and keyed. The worker resolves it from a fresh scope per
        // execution and looks it up by exact key match, so registration order
        // no longer decides the winner and a handler may take scoped
        // dependencies. AddBuiltInJobHandler is the internal twin of the
        // public AddJobHandler<T>(key): it is the only path allowed to use the
        // reserved "tracon." namespace.
        services.AddBuiltInJobHandler<AgentBatchJobHandler>(JobHandlerKeys.AgentBatch);
        services.AddBuiltInJobHandler<AgentRunJobHandler>(JobHandlerKeys.AgentRun);

        // Post-approval resume. SEPARATE from AgentRunJobHandler:
        // runs with a NEW RunId, does not touch the old one.
        services.AddBuiltInJobHandler<ApprovalResumeJobHandler>(JobHandlerKeys.ApprovalResume);

        // Interrupted-run continuation. Triggered only by
        // RunReconciliationService, never by a client request; SEPARATE from
        // both AgentRunJobHandler and ApprovalResumeJobHandler for the same
        // "new RunId, old row never changes" reason.
        services.AddBuiltInJobHandler<RunContinuationJobHandler>(JobHandlerKeys.RunContinuation);

        // An explicit factory is used: the built-in DI container does not fill
        // in constructor parameters that carry a default value, and
        // IWorkflowRunner is not registered in most setups (unless
        // UseWorkflows() is called) - the same rationale applies to the
        // RunRecordingAgentDecorator registration too.
        //
        // Both workflow handlers take WorkflowRecovery, and it takes
        // IWorkflowRecoveryPolicy, which only UseWorkflows() registers. A
        // factory that drops it leaves recovery off with no error, whatever
        // ResumeInterruptedRuns says; one that drops the scheduling options
        // lets a batch job's last attempt start a continuation nothing closes.
        // The functional tests build both handlers from this container:
        // WorkflowRecoveryTests and WorkflowRecoveryAttemptLimitTests.
        services.AddBuiltInJobHandler(
            JobHandlerKeys.Workflow,
            static provider => new WorkflowJobHandler(
                provider.GetService<IWorkflowRunner>(),
                CreateWorkflowRecovery(provider),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<WorkflowJobHandler>>()));

        // A single queued workflow operation (Prefer: respond-async).
        services.AddBuiltInJobHandler(
            JobHandlerKeys.WorkflowRun,
            static provider => new WorkflowRunJobHandler(
                provider.GetService<IWorkflowRunner>(),
                CreateWorkflowRecovery(provider),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<WorkflowRunJobHandler>>()));

        // The public face of the queued workflow operation (IWorkflowRunQueue) and the three parts it shares with the HTTP
        // endpoints: the job writer, the checks a resume and an answer pass, and the answer's decision. Scoped, like the
        // handlers: an HTTP request and an embedded caller's scope take the same path. Explicit factories for the same reason
        // as above: IWorkflowRunner is not registered unless UseWorkflows() is called, and the built-in container does not
        // fill in a constructor parameter that has a default value.
        services.TryAddScoped<WorkflowRunJobWriter>(static provider => new WorkflowRunJobWriter(
            provider.GetRequiredService<IJobStore>(),
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<RunClosure>(),
            provider.GetRequiredService<IOptionsMonitor<TraconAsyncRunOptions>>(),
            provider.GetService<IWorkflowRecoveryPolicy>(),
            provider.GetRequiredService<ITraconDrainState>(),
            provider.GetService<TimeProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("Tracon.WorkflowEndpoints"),
            provider.GetService<IWorkflowLaneSource>()));
        services.TryAddScoped<WorkflowContinuationChecks>(static provider => new WorkflowContinuationChecks(
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<IJobStore>(),
            provider.GetRequiredService<IWorkflowCheckpointStore>(),
            provider.GetRequiredService<IWorkflowDefinitionStore>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<IWorkflowRunner>()));
        services.TryAddScoped<WorkflowResponseGate>(static provider => new WorkflowResponseGate(
            provider.GetService<IWorkflowRunner>(),
            new WorkflowAnswerStores(
                provider.GetRequiredService<IRunStore>(),
                provider.GetRequiredService<IJobStore>(),
                provider.GetRequiredService<IWorkflowCheckpointStore>(),
                provider.GetRequiredService<IWorkflowDefinitionStore>(),
                provider.GetRequiredService<IWorkflowResponseStore>(),
                provider.GetService<IWorkflowRequestStore>(),
                provider.GetRequiredService<RunClosure>()),
            new WorkflowAnswerAuditTrail(
                provider.GetRequiredService<IAuditLog>(),
                provider.GetRequiredService<IAuditActorResolver>(),
                provider.GetService<TraconMetrics>()),
            provider.GetRequiredService<IToolApprovalRuleStore>(),
            provider.GetRequiredService<IToolRegistry>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<WorkflowContinuationChecks>(),
            provider.GetRequiredService<WorkflowRunJobWriter>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            provider.GetService<TimeProvider>()));
        services.TryAddScoped<WorkflowResponseRelease>(static provider => new WorkflowResponseRelease(
            provider.GetRequiredService<IWorkflowResponseStore>(),
            provider.GetService<IWorkflowRequestStore>(),
            provider.GetRequiredService<IWorkflowCheckpointStore>(),
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<IJobStore>(),
            new WorkflowAnswerAuditTrail(
                provider.GetRequiredService<IAuditLog>(),
                provider.GetRequiredService<IAuditActorResolver>(),
                provider.GetService<TraconMetrics>()),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            provider.GetService<TimeProvider>()));
        services.TryAddScoped<IWorkflowRunQueue>(static provider => new WorkflowRunQueue(
            provider.GetService<IWorkflowRunner>(),
            provider.GetRequiredService<IRunStore>(),
            provider.GetService<IWorkflowRequestStore>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<IRunAttributionContext>(),
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
            provider.GetRequiredService<WorkflowRunJobWriter>(),
            provider.GetRequiredService<WorkflowContinuationChecks>(),
            provider.GetRequiredService<WorkflowResponseGate>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()));

        // Evaluation (eval) infrastructure. The suite/case/run store
        // is always registered; runs execute through the same job queue
        // (JobHandlerKeys.Eval). The check registry is built from custom records
        // (added via AddEvalCheck); the built-in kinds are fixed inside EvalCheckRegistry.
        services.TryAddTraconDefault<IEvalStore, InMemoryEvalStore>();
        services.TryAddSingleton<EvalCheckRegistry>();

        // The seam around "what grades a suite". TryAdd, so a
        // consumer's own factory wins and registering none keeps MAF's
        // LocalEvaluator built over the suite's own checks.
        services.TryAddSingleton<IEvalEvaluatorFactory, LocalEvalEvaluatorFactory>();
        services.AddBuiltInJobHandler<EvalJobHandler>(JobHandlerKeys.Eval);

        // Promoting production cases. Reads the query text
        // from the run's session; all of its dependencies are already registered above.
        services.TryAddSingleton<RunToCasePromoter>();

        // Online evaluation. The sampler and job handler are always
        // registered (first-class); nothing SCORES anything because the
        // OnlineEvaluationOptions default keeps both gates closed
        // (Enabled=false, SampleRate=0) and no IRunJudge is registered - the
        // way to turn on the built-in judge is the AddModelRunJudge() call.
        // A factory, not a type-based registration: the constructor is internal
        // and the container only activates a public one. The two optional
        // dependencies are passed explicitly, because a factory that omits one
        // leaves it null without any error.
        services.TryAddSingleton(static provider => new RunSampler(
            provider.GetRequiredService<IJobStore>(),
            provider.GetRequiredService<IOptionsMonitor<OnlineEvaluationOptions>>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<RunSampler>>()));
        services.TryAddSingleton<OnlineEvalSummaryService>();
        services.TryAddSingleton<RunJudgeSet>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, RunJudgeValidationService>());

        // The POST /api/runs/{id}/judge endpoint requests OnlineEvalJobHandler
        // by its OWN type to call JudgeRunAsync directly. Since then a
        // handler is registered by its concrete type anyway (the worker
        // resolves it through the registry's key -> type map), so ONE scoped
        // registration now serves both the endpoint and the worker.
        services.AddBuiltInJobHandler<OnlineEvalJobHandler>(JobHandlerKeys.OnlineEval);

        // Quotas and event publishing. The stores are always
        // registered; nothing is rejected unless a rule is defined, and no
        // event is published when there is no subscriber. This is why no
        // separate Use...() call is needed.
        services.TryAddTraconDefault<IQuotaStore, InMemoryQuotaStore>();
        services.TryAddTraconDefault<IWebhookStore, InMemoryWebhookStore>();

        // Tenant-scoped API keys. The store is always registered
        // (first-class); the static bearer token's behavior does not
        // change unless a key is created (zero surprise).
        services.TryAddTraconDefault<IApiKeyStore, InMemoryApiKeyStore>();

        // 🚨 The one guard every outbound surface builds its client from
        // Registered unconditionally: a surface that could not
        // resolve it would fall back to its own unguarded handler.
        services.TryAddSingleton(static provider => new EgressSocketGuard(
            provider.GetRequiredService<IOptionsMonitor<TraconEgressOptions>>()));

        // 🚨 SSRF protection is embedded inside this client; the consumer
        // cannot change it. Explicit factory: TimeProvider may not be
        // registered.
        services.TryAddSingleton(static provider => new WebhookHttpClient(
            provider.GetRequiredService<IOptionsMonitor<TraconWebhookOptions>>(),
            provider.GetRequiredService<IOptionsMonitor<TraconEgressOptions>>(),
            provider.GetRequiredService<IOptions<TraconOptions>>().Value.Identity));

        services.TryAddSingleton<IWebhookPublisher>(static provider => new WebhookPublisher(
            provider.GetRequiredService<IWebhookStore>(),
            provider.GetRequiredService<IJobStore>(),
            provider.GetRequiredService<IOptionsMonitor<TraconWebhookOptions>>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<WebhookPublisher>>()));

        services.TryAddSingleton(static provider => new QuotaEnforcer(
            provider.GetRequiredService<IQuotaStore>(),
            provider.GetRequiredService<IOptionsMonitor<TraconQuotaOptions>>(),
            provider.GetService<IWebhookPublisher>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<QuotaEnforcer>>()));

        // Quota gauge. A BackgroundService: the gauge callback reads
        // only the cached snapshot and this service refreshes it on a timer.
        // Behind a gate, because the on/off flag is not known here - the
        // consumer may configure TraconOptions after AddTracon. The gate reads
        // the flag when the host starts; while EnableQuotaUsageGauge is off
        // (the default) the observer is not built: no instrument, no timer,
        // no query. Turned on, it is built at start and its gauges exist.
        services.TryAddGatedLoop(
            static provider => new QuotaUsageObserver(
                provider.GetRequiredService<IQuotaStore>(),
                provider.GetRequiredService<ITenantStore>(),
                provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
                provider.GetRequiredService<IOptionsMonitor<TraconQuotaOptions>>(),
                provider.GetRequiredService<SchemaReadyGate>(),
                provider.GetService<System.Diagnostics.Metrics.IMeterFactory>(),
                provider.GetService<TimeProvider>(),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<QuotaUsageObserver>>()));

        // The delivery handler uses the SAME queue.
        services.AddBuiltInJobHandler(
            JobHandlerKeys.WebhookDelivery,
            static provider => new WebhookDeliveryJobHandler(
                provider.GetRequiredService<IWebhookStore>(),
                provider.GetRequiredService<WebhookHttpClient>(),
                provider.GetRequiredService<IOptionsMonitor<TraconWebhookOptions>>(),
                provider.GetRequiredService<IOptions<TraconOptions>>(),
                provider.GetService<IConfiguration>(),
                provider.GetService<TimeProvider>(),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<WebhookDeliveryJobHandler>>(),

                // Without this the handler checked every delivery
                // against `new TraconEgressOptions()`, so a host that opened
                // private targets with `Tracon:Egress:AllowPrivateNetworkTargets`
                // alone saved the subscription and saw every delivery Dropped.
                egressOptions: provider.GetService<IOptionsMonitor<TraconEgressOptions>>(),
                schedulingOptions: provider.GetService<IOptionsMonitor<TraconSchedulingOptions>>()));

        // Idempotency-Key support. The store is always registered
        // (first-class); InMemoryIdempotencyStore is sufficient for a
        // single-instance deployment. No separate Use...() call is needed.
        services.TryAddTraconDefault<IIdempotencyStore, InMemoryIdempotencyStore>();

        // Data retention and archiving. The policy/run store is
        // always registered (control plane); the data plane
        // (IRetentionStore), however, is non-functional in an in-memory setup
        // (NullRetentionStore) - retention is meaningful only with a
        // persistent SQL provider on. When IArchiveSink is NOT registered, a
        // policy requesting archiving deletes no rows.
        services.TryAddTraconDefault<IRetentionPolicyStore, InMemoryRetentionPolicyStore>();
        services.TryAddTraconDefault<IRetentionStore, NullRetentionStore>();
        services.TryAddSingleton<RetentionPolicyResolver>();

        // Data subject export/erasure. Same precedent as
        // IRetentionStore above: the data plane is non-functional in an
        // in-memory setup (NullDataSubjectStore). There is deliberately NO
        // default registration for IDataSubjectResolver — Tracon does not
        // store personal identity, so only the consumer can supply one; the
        // endpoints return 409 until it is registered.
        services.TryAddTraconDefault<IDataSubjectStore, NullDataSubjectStore>();

        // Resolves the internal chat-history conversation a session carries
        // (ISessionStore + IAgentCatalog are both always registered, so this has
        // no separate on/off switch).
        services.TryAddSingleton<SessionConversationResolver>();

        // An explicit factory is used: the built-in DI container does not fill
        // in constructor parameters that carry a default value (IArchiveSink,
        // TimeProvider, ILogger may not be registered).
        services.TryAddSingleton(static provider => new RetentionExecutor(
            provider.GetRequiredService<IRetentionPolicyStore>(),
            provider.GetRequiredService<IRetentionStore>(),
            provider.GetRequiredService<RetentionPolicyResolver>(),
            provider.GetRequiredService<IOptionsMonitor<TraconRetentionOptions>>(),
            provider.GetService<IArchiveSink>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<RetentionExecutor>>()));

        services.AddBuiltInJobHandler(
            JobHandlerKeys.Retention,
            static provider => new RetentionJobHandler(
                provider.GetRequiredService<RetentionExecutor>(),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<RetentionJobHandler>>()));

        // A retention job cleans the tenant it was queued for. Which tenants an installation has is the host's to
        // say, so the fan-out asks a seam; the default knows the registered tenants, the tenants that own a policy
        // and the default tenant. Nothing schedules the fan-out: that is the host's one registration.
        services.TryAddSingleton<IRetentionTenantSource>(static provider => new DefaultRetentionTenantSource(
            provider.GetRequiredService<ITenantStore>(),
            provider.GetRequiredService<IRetentionPolicyStore>(),
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>()));

        // The tenants a platform operator picks from in the console's tenant switcher. The default joins the
        // registered tenants with the retention source; a host that keeps its tenants elsewhere registers its own.
        services.TryAddSingleton<ITenantDirectory>(static provider => new DefaultTenantDirectory(
            provider.GetRequiredService<ITenantStore>(),
            provider.GetService<IRetentionTenantSource>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<DefaultTenantDirectory>>()));

        services.AddBuiltInJobHandler(
            JobHandlerKeys.RetentionFanOut,
            static provider => new RetentionFanOutJobHandler(
                provider.GetRequiredService<IRetentionTenantSource>(),
                provider.GetRequiredService<IJobDispatcher>(),
                provider.GetRequiredService<IJobStore>(),
                provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<RetentionFanOutJobHandler>>()));

        // Reads what a retention run would delete for the current tenant. The host's own registration wins.
        services.TryAddSingleton<IRetentionPreviewService>(static provider => new RetentionPreviewService(
            provider.GetRequiredService<RetentionExecutor>(),
            provider.GetRequiredService<ITenantContext>()));

        // 🚨 Built BEFORE the worker's first tick and before the migrations:
        // a duplicate or reserved handler key must break the host's START, not
        // surface later as one swallowed background log line.
        services.TryAddSingleton(static provider => JobHandlerRegistry.Create(
            provider.GetServices<JobHandlerRegistration>()));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ITraconStartupCheck, JobHandlerRegistryValidator>());

        // The supported way for consumer code to queue work: it fills in the
        // persistence fields IJobStore.EnqueueAsync demands, and refuses a
        // handler key nobody registered.
        services.TryAddSingleton<IJobDispatcher>(static provider => new JobDispatcher(
            provider.GetRequiredService<IJobStore>(),
            provider.GetRequiredService<JobHandlerRegistry>(),
            provider.GetRequiredService<IOptionsMonitor<TraconSchedulingOptions>>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<IRunAttributionContext>()));

        // The two tenant concerns of the worker, taken together so its constructor does not grow for each: the
        // ceiling (the workflows package's, or the one the scheduling settings name) and the scope the host opens (both
        // optional, both null when nobody made one). 🚨 The settings' ceiling is read HERE and is not registered as an
        // IJobTenantCapSource: the first registration wins, this one comes before the workflows package's, and a core
        // source in the container would silently hide the engine's.
        services.TryAddSingleton(static provider => JobTenantBindings.Create(
            provider.GetService<IJobTenantCapSource>(),
            provider.GetService<IHostTenantScope>(),
            provider.GetRequiredService<IOptions<TraconSchedulingOptions>>().Value));

        // Behind a gate: a host that serves requests and leaves the jobs to a
        // worker process (RunWorker = false) does not build the worker at all.
        services.TryAddGatedLoop<JobWorkerBackgroundService>();

        // What the drain on shutdown reads to wait for the jobs the worker is running. It looks the worker up through
        // its gate when asked and builds nothing: a host without a worker answers zero.
        services.TryAddSingleton<IJobWorkerActivity>(static provider => new JobWorkerActivity(provider));

        // Queue-depth gauge. The same shape and the same reasons as
        // QuotaUsageObserver above: a background refresh behind a cache-only
        // callback, behind a gate. While EnableJobQueueDepthGauge is off (the
        // default) the observer is not built and the store is never queried.
        services.TryAddGatedLoop(
            static provider => new JobQueueDepthObserver(
                provider.GetRequiredService<IJobStore>(),
                provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
                provider.GetRequiredService<SchemaReadyGate>(),
                provider.GetService<System.Diagnostics.Metrics.IMeterFactory>(),
                provider.GetService<TimeProvider>(),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<JobQueueDepthObserver>>(),
                provider.GetRequiredService<TraconMetrics>()));

        // Orphaned run reconciliation. Neither is built, and the store sees no
        // query, while RunReconciliationOptions.Enabled is off (the default).
        services.TryAddGatedLoop<RunHeartbeatWriter>();
        // What the two closers of an interrupted workflow root owe the quota counter (the recovery and the reconciliation).
        services.TryAddSingleton(static provider => new InterruptedRunQuotaWriter(
            provider.GetRequiredService<IRunStore>(),
            provider.GetService<QuotaEnforcer>(),
            provider.GetService<IOptions<TraconOptions>>()?.Value.Pricing.Currency,
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetService<Microsoft.Extensions.Logging.ILogger<InterruptedRunQuotaWriter>>()));
        services.TryAddGatedLoop<RunReconciliationService>();

        // Approval expiration scan. TraconApprovalOptions.ExpirationEnabled
        // defaults to ON (a safety requirement unlike RunReconciliationOptions):
        // every ScanInterval the store expires the approvals past their deadline.
        // In memory that is a scan of this process's own pending list; on SQL it
        // is one statement per interval, on the instance that holds the lease.
        services.TryAddGatedLoop<ApprovalExpirationService>();

        // The one deleter of provider file copies.
        services.TryAddGatedLoop(static provider => new ProviderFileReaper(
            provider.GetRequiredService<IProviderFileStore>(),
            provider.GetRequiredService<IAttachmentStore>(),
            new ProviderFileDeleteTargets(
                provider.GetServices<IModelProvider>(),
                provider.GetService<ITenantProviderBindingStore>(),
                provider.GetService<TenantProviderCredentialResolver>()),
            new ProviderFileDeleteJournal(
                provider.GetService<IAuditLog>(),
                provider.GetService<IAuditActorResolver>(),
                provider.GetService<TraconMetrics>(),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<ProviderFileReaper>>()),
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
            provider.GetRequiredService<SchemaReadyGate>(),
            provider.GetRequiredService<ProviderFileReapSignal>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<ContentGuardPipeline>()));

        // Canary evaluation and automatic rollback.
        // CanaryOptions.AutoRollbackEnabled defaults to DISABLED; the service is
        // not built and no experiment is scanned unless turned on.
        services.TryAddGatedLoop<CanaryEvaluationService>();
    }

    /// <summary>
    /// Resolves a run's agent name for <c>InMemoryRunScoreStore</c>'s
    /// <see cref="IRunScoreStore.SummarizeAsync"/>. A separate method (not a
    /// lambda body) only so the DI registration comment above it stays
    /// readable.
    /// </summary>
    private static async ValueTask<string?> ResolveScoredRunAgentNameAsync(
        IServiceProvider provider,
        Guid runId,
        CancellationToken cancellationToken)
    {
        var run = await provider.GetRequiredService<IRunStore>()
            .GetRunAsync(runId, cancellationToken)
            .ConfigureAwait(false);

        return run?.AgentName;
    }

    /// <summary>
    /// Builds the recovery both workflow job handlers share, from the execution's scope.
    /// </summary>
    /// <remarks>
    /// Every dependency is passed by hand: the built-in container does not fill in a
    /// constructor parameter that has a default value, and a policy left out here
    /// would change recovery with no error.
    /// </remarks>
    private static WorkflowRecovery CreateWorkflowRecovery(IServiceProvider provider)
        => new(
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<IWorkflowCheckpointStore>(),
            provider.GetService<IWorkflowRecoveryPolicy>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<WorkflowRecovery>>(),
            provider.GetService<InterruptedRunQuotaWriter>(),
            provider.GetRequiredService<RunClosure>());
}
