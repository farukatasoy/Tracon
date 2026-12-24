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
    private static void RegisterCoreInfrastructure(IServiceCollection services)
    {
        services.AddLogging();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<TraconOptions>, TraconOptionsValidator>());

        // Refuses to start a host whose Tracon assemblies come from more than one
        // release. A Starting-stage check: the start-up check service runs it in
        // StartingAsync, before every StartAsync, including those registered ahead
        // of AddTracon() and the storage providers' migrations. Always on; the
        // check has no opt-out.
        services.TryAddSingleton<LoadedPackageFamily>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, PackageFamilyAlignmentService>());

        // Tenant context. In a multi-tenant setup, the consumer registers
        // their own implementation before this call.
        services.TryAddSingleton<ITenantContext>(
            static provider => new SingleTenantContext(provider.GetRequiredService<IOptions<TraconOptions>>()));

        // Run attribution: who ran this, and for which job. The default reports
        // only what AmbientRunAttributionScope carries, so an application that
        // registers nothing keeps its exact current behaviour. A consumer binds
        // this to its own identity pipeline; TryAdd makes that registration win.
        services.TryAddSingleton<IRunAttributionContext>(static _ => new DefaultRunAttributionContext());

        // Tool authorization: allows every call by default, so
        // an application that registers nothing keeps today's behaviour exactly.
        // A consumer replaces this registration to enforce its own policy.
        services.TryAddSingleton<IToolAuthorizationHandler, AllowAllToolAuthorizationHandler>();

        // Per-tenant tool policy: a gate in front of the handler above, not a replacement for it,
        // so a consumer's own handler does not switch it off. A tenant with no saved policy is unrestricted unless
        // Tracon:Tools:RequireTenantPolicy is on. The gate resolves the store when the tool registry is first built,
        // so the storage provider's replacement is the one it reads.
        services.TryAddTraconDefault<ITenantToolPolicyStore, InMemoryTenantToolPolicyStore>();
        services.TryAddSingleton(static provider => new TenantToolPolicyGate(
            provider.GetRequiredService<ITenantToolPolicyStore>(),
            provider.GetRequiredService<IOptions<TraconOptions>>()));

        // Run and session authorization: Tracon draws
        // ownership at the tenant level and never learns which user inside a
        // tenant a run or session belongs to. Allows every call by default, so
        // an application that registers nothing keeps today's behaviour exactly.
        // A consumer replaces this registration to enforce their own rule.
        services.TryAddSingleton<IRunAuthorizationHandler, AllowAllRunAuthorizationHandler>();

        // Composition gate for the seven embedding points.
        // A start-up check: every check runs before Tracon's own loops start,
        // so a host whose module order left a required binding on the built-in
        // default fails before Tracon's own background work starts.
        // A host that registers its own hosted service before AddTracon()
        // still starts that one first; that order is the host's to choose. The
        // gate resolves nothing unless the application declared a contract
        // through RequireCustomBinding.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, RequiredBindingValidator>());

        // Reports store contracts a storage provider declined to overwrite
        // because the application registered its own. The overwrite used to be
        // silent and that silence is what made the problem expensive to find.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ITraconStartupCheck, PreservedStoreRegistrationWarningService>());

        // Reports catalog models with no price. The cost mechanism was already
        // honest about an unknown price; what it never did was SAY so, and an
        // installation could record thousands of runs with empty cost columns
        // before anyone read the pricing_source enum to find out why.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ITraconStartupCheck, UnpricedModelWarningService>());

        // Reports the keys under a model of Tracon:Pricing that the hand-written binder does not read. A "CacheRead" beside
        // Input and Output was dropped silently and its tokens were priced at the plain input rate; the host still starts.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ITraconStartupCheck, UnrecognizedPricingKeyWarningService>());

        // Says once for each speech, transcription, live voice or image model that a call found no price for. The catalog
        // warning cannot: these models are never in a provider's catalog. Shared by every media price lookup.
        services.TryAddSingleton<UnpricedMediaWarnings>();

        // Composition gate for the production decisions.
        // Its sibling above covers the BINDING half of the same argument; this
        // one covers the OPTIONS half. Registered here for the same reason and
        // with the same guarantee: it resolves nothing at all unless the
        // application declared a profile through RequireProductionProfile.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, ProductionProfileValidator>());

        // The checks the gate reads. Registered unconditionally and EXPLICITLY:
        // Abstractions, Core and OpenAI stay AOT compatible, and scanning types
        // for an interface would break that stance. A package that sees a
        // decision the core cannot (Tracon.AspNetCore and tenant resolution)
        // adds its own check for the same risk, and the strictest answer wins.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, TenancyProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, SessionOwnershipProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, ContentProtectionProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, ContentGuardProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, RateLimitProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, RetentionProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, QuotaProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, RestartReconciliationProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, ToolAuthorizationProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, TenantEgressProfileCheck>());

        // The decisions that exist only when the deployment declares more than one instance
        // (Tracon:Deployment:Instances). Each is not applicable at the default of one, so a host
        // that never declared a second instance is asked exactly what it was asked before.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, InstanceStateProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, InstanceReconciliationProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, InstanceBackgroundWorkProfileCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProductionProfileCheck, InstanceRateLimitProfileCheck>());

        // The checks only a step after Build() can answer (MapTracon knows which role
        // policies are registered). The validator reads them with the registered ones.
        services.TryAddSingleton<LateProductionProfileChecks>();

        // Tool argument validation: valid by default. Registered as
        // the specific shared instance so ToolWrapperChain.Compose can recognize
        // it by reference and skip installing ValidatingAIFunction when a
        // consumer never registers their own validator.
        services.TryAddSingleton<IToolArgumentsValidator>(NoOpToolArgumentsValidator.Instance);

        // Structured response validation: valid by default.
        // Registered as the specific shared instance for the same reason as
        // IToolArgumentsValidator above; a consumer's own registration wins
        // through TryAddSingleton.
        services.TryAddSingleton<IStructuredResponseValidator>(NoOpStructuredResponseValidator.Instance);

        // Registries.
        // The image tool is conditional: registering its provider package alone
        // must not expose a paid tool. ToolRegistry.Create reads the final option
        // and IImageGenerator registrations only when the registry is first built.
        services.TryAddSingleton<IToolRegistry>(ToolRegistry.Create);

        // Runs the tools Tracon adds to a run itself (the file tools of the session workspace,
        // the knowledge search, the conversation memory search; none is in the registry) through the same tool
        // chain. Built on first use, so a host that uses none of them never builds it.
        services.TryAddSingleton(static provider => BuiltInToolGovernance.Create(provider));

        // Erases, counts and exports the files of a session with the session. Always registered:
        // a definition stored in the database can turn a workspace on at any time, and a host with no
        // workspace has no files to find.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISubjectContentEraser, SessionWorkspaceEraser>());

        // The hosted tools a host added with AddHostedTool. A registry of their own: the
        // contract above returns an AIFunctionDeclaration and a host may decorate it.
        services.TryAddSingleton(static provider => new HostedToolRegistry(provider.GetServices<HostedToolRegistration>()));

        // The circuit breaker is registered BEFORE IModelProviderRegistry:
        // ModelProviderRegistry resolves it in its constructor and wraps every
        // IChatClient it produces with it. An explicit factory is used: the
        // built-in DI container does not fill in constructor parameters that
        // carry a default value, and TimeProvider may not be registered.
        services.TryAddSingleton(static provider => new ModelProviderCircuitBreaker(
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
            provider.GetService<TimeProvider>()));

        // Per-provider outgoing concurrency limit. Same
        // registration rationale as the circuit breaker: registered BEFORE
        // IModelProviderRegistry so its constructor can resolve it.
        services.TryAddSingleton(static provider => new ProviderConcurrencyLimiter(
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>()));

        // Content moderation pipeline. Always registered, but when
        // HasGuards is false, the registry never adds the moderation wrapper.
        // Explicit factory: registration order does not matter, IContentGuard and
        // IMediaContentGuard instances can also be added after this call
        // (GetServices resolves lazily).
        services.TryAddSingleton(static provider => new ContentGuardPipeline(
            provider.GetServices<IContentGuard>(),
            provider.GetRequiredService<IOptionsMonitor<TraconContentGuardOptions>>(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<ILoggerFactory>(),
            provider.GetRequiredService<TraconMetrics>(),
            provider.GetServices<IMediaContentGuard>()));

        // Tenant provider bindings / BYOK. The stores are always
        // registered (first-class); nothing changes for a tenant with
        // no binding. Explicit factory: TenantProviderCredentialResolver
        // needs IConfiguration, which may not be registered outside ASP.NET
        // Core hosting (see its own null-safety remark).
        services.TryAddTraconDefault<ITenantProviderBindingStore, InMemoryTenantProviderBindingStore>();
        services.TryAddTraconDefault<ITenantEgressPolicyStore, InMemoryTenantEgressPolicyStore>();
        services.TryAddSingleton(static provider => new TenantProviderCredentialResolver(
            provider.GetService<IConfiguration>(),
            provider.GetRequiredService<IOptionsMonitor<TraconTenantProviderOptions>>(),
            provider.GetRequiredService<IOptions<TraconOptions>>()));

        // Speech providers by name. Registered here, not in UseVoice(): a
        // host with only AddSpeechSynthesizer(...) or its own ISpeechSynthesizer
        // still passes every speech call through the tenant's checks. Explicit
        // factory: the registrations are read when the resolver is first built,
        // so AddSpeechSynthesizer may come before or after this call.
        services.TryAddSingleton<ISpeechProviderResolver>(static provider => new SpeechProviderResolver(
            provider,
            provider.GetServices<SpeechProviderRegistration>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<ITenantEgressPolicyStore>(),
            provider.GetService<ITenantProviderBindingStore>(),
            provider.GetService<TenantProviderCredentialResolver>(),
            provider.GetService<IOptions<TraconTenantProviderOptions>>()));

        // The host's own speech calls, measured and recorded on the current run. The price reader comes from the speech
        // package when it is used; without it the price table is read directly.
        services.TryAddSingleton<ISpeechSynthesisService>(static provider => new SpeechSynthesisService(
            provider.GetRequiredService<ISpeechProviderResolver>(),
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
            provider.GetService<IVoicePricingReader>(),
            provider.GetService<UnpricedMediaWarnings>()));

        // Provider retry classifier. Registered BEFORE
        // IModelProviderRegistry so its constructor can resolve it. The
        // taxonomy is Tracon's opinion; thanks to TryAddSingleton, the
        // consumer's own classifier wins - a consumer that registers
        // nothing gets DefaultProviderRetryClassifier, so FallbackChatClient's
        // retry decisions stay bit-for-bit identical to before the seam existed.
        services.TryAddSingleton<IProviderRetryClassifier, DefaultProviderRetryClassifier>();

        // The telemetry clients every model-call pipeline shares, one for each provider and endpoint. A pipeline is
        // built for every compile and nothing disposes it, so its telemetry client cannot belong to it: the
        // framework's client makes a meter and an activity source that stay in process-wide lists until the client
        // is disposed. The container disposes this singleton when the host stops.
        services.TryAddSingleton(static provider => new ChatTelemetryLanes(
            TraconDiagnostics.ActivitySourceName,
            provider.GetService<ILoggerFactory>(),
            maxIdentities: provider.GetService<IOptions<TraconOptions>>()?.Value.Observability.MaxTelemetryLaneCardinality
                ?? TraconObservabilityOptions.DefaultMaxTelemetryLaneCardinality));

        // Sets up the WHOLE registry pipeline (moved out of the provider
        // packages). An explicit factory is required: the built-in
        // DI container does not fill in constructor parameters that carry a
        // default value.
        services.TryAddSingleton<IModelProviderRegistry>(static provider => new ModelProviderRegistry(
            provider.GetServices<IModelProvider>(),
            provider.GetService<ModelProviderCircuitBreaker>(),
            provider.GetService<IAttachmentStore>(),
            provider.GetService<ITenantContext>(),
            provider.GetService<ContentGuardPipeline>(),
            provider.GetService<ILoggerFactory>(),
            provider.GetService<ProviderConcurrencyLimiter>(),
            provider.GetService<ITenantProviderBindingStore>(),
            provider.GetService<ITenantEgressPolicyStore>(),
            provider.GetService<TenantProviderCredentialResolver>(),
            // When not registered, an agent that enables
            // ModelBinding.ResponseCache fails to compile instead of silently
            // running uncached - see ModelProviderRegistry.BuildPipeline.
            provider.GetService<Microsoft.Extensions.Caching.Distributed.IDistributedCache>(),
            provider.GetService<TraconMetrics>(),
            provider.GetService<IProviderRetryClassifier>(),

            // 🚨 NOT provider.GetService<IRunPricingResolver>() here: RunPricingResolver
            // depends on IModelProviderRegistry itself (it scans the catalog for a
            // model's price), so eagerly resolving it in THIS factory is a circular
            // dependency. `provider` is captured for RunBudgetChatClient to resolve it
            // lazily at pipeline-build time instead - see ModelProviderRegistry's own
            // constructor remarks.
            provider,
            provider.GetService<IOptions<TraconTenantProviderOptions>>(),
            provider.GetService<ChatTelemetryLanes>()));

        // Pre-flight context-window estimator. Registered
        // unconditionally: POST /api/agents/{name}/estimate works regardless
        // of TraconPreflightOptions.Enabled — that flag only gates the
        // inline check on the run endpoint, not the diagnostic endpoint.
        services.TryAddSingleton<ContextWindowEstimator>();

        // Cost resolver: model catalog, then Tracon:Pricing.
        services.TryAddSingleton<IRunPricingResolver, RunPricingResolver>();
        services.TryAddSingleton<RunCostRecalculationService>();

        // Error classifier. The taxonomy is Tracon's opinion;
        // thanks to TryAddSingleton, the consumer's own classifier wins.
        services.TryAddSingleton<IRunErrorClassifier, DefaultRunErrorClassifier>();

        // Run cancellation registry. Always registered: it has no
        // side effect beyond holding an in-memory dictionary (the "new
        // behavior ships disabled by default" decision is for features that
        // produce an overt side effect, this registry is not one of them).
        services.TryAddSingleton<IRunCancellationRegistry, RunCancellationRegistry>();

        // Health cache and optional background refresher. Explicit factory:
        // same rationale, TimeProvider may not be registered.
        services.TryAddSingleton(static provider => new ModelProviderHealthCache(
            provider.GetServices<IModelProvider>(),
            provider.GetRequiredService<IOptionsMonitor<TraconOptions>>(),
            provider.GetService<ModelProviderCircuitBreaker>(),
            provider.GetService<TimeProvider>())
        {
            Logger = provider.GetService<ILogger<ModelProviderHealthCache>>(),
        });
        services.TryAddGatedLoop<ModelProviderHealthBackgroundService>();

        // Schema-ready gate. Background services that touch SQL wait for this
        // BEFORE their first query; this way, registration order (.UseMcp()
        // first or .UseSqlite() first) does not produce "no such table". When
        // no SQL provider is registered, the gate is open by itself.
        services.TryAddSingleton<SchemaReadyGate>();

        // Diagnostics collector (embedding points).
        // IAgentCatalog, IToolRegistry, and IAttachmentStorage are registered
        // after this point, but the explicit factory resolves lazily;
        // registration order does not matter.
        services.TryAddSingleton(static provider => new TraconDiagnosticsCollector(
            provider.GetServices<IModelProvider>(),
            provider.GetRequiredService<ModelProviderHealthCache>(),
            provider.GetServices<ISqlPersistenceDiagnostics>(),
            provider.GetServices<SqlPersistenceRegistrationMarker>(),
            provider.GetRequiredService<IAgentCatalog>(),
            provider.GetServices<IAgentSource>(),
            provider.GetRequiredService<IToolRegistry>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<IRunAttributionContext>(),
            provider.GetRequiredService<IToolAuthorizationHandler>(),
            provider.GetRequiredService<IRunAuthorizationHandler>(),
            provider.GetServices<IRunEventSink>(),
            provider.GetRequiredService<IToolApprovalPresenter>(),
            provider.GetService<IAttachmentStorage>(),
            provider.GetService<ModelProviderCircuitBreaker>(),
            // 🚨 Both of these default to null on the constructor, so leaving
            // them off the factory compiles and runs — and then the report
            // states the built-in recording defaults instead of this
            // installation's, and a catalog read failure is swallowed without
            // a line anywhere. Neither shows up as an error; the report simply
            // describes an installation that is not the one running.
            provider.GetRequiredService<IOptions<TraconOptions>>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<TraconDiagnosticsCollector>>(),
            // 🚨 Optional on the constructor like the two above: leaving it off compiles, and the report then never names a
            // configured speech, image or embedding model that has no price.
            provider.GetRequiredService<ConfiguredModelPricing>()));

        // Chat history provider. Without registration, MAF would set up its own
        // in-memory provider for each agent and that instance would not be
        // reachable from outside; /api/sessions/{id} history could only be
        // read while PostgreSQL was on. Explicit registration gives the same
        // read path in both modes. State lives in the session's StateBag, not
        // the provider's fields; that is why a single instance being shared
        // across all sessions is the usage MAF anticipates.
        // Tracon.PostgreSql replaces this with PostgresChatHistoryProvider.
        services.TryAddTraconDefault<Microsoft.Agents.AI.ChatHistoryProvider>(
            static _ => TraconHistoryProviders.Register(new Microsoft.Agents.AI.InMemoryChatHistoryProvider(
                new Microsoft.Agents.AI.InMemoryChatHistoryProviderOptions
                {
                    // The Agent Framework's own options cannot write the source information its memory providers put
                    // on a message under Native AOT.
                    JsonSerializerOptions = SessionStateJson.Options,

                    // The Agent Framework's default, plus the mark of a context provider's message (a read stamps every
                    // message as history).
                    StorageInputRequestMessageFilter = ContextMessageOrigin.Stored,
                })));

        // File store for memory-backed AIContextProviders (FileMemoryProvider,
        // TextSearchProvider). MAF's own abstraction (not a file system). Not MAF's in-memory
        // store: that one ignores letter case, so two agents whose names differ only in it would
        // share one memory. A SQL provider replaces this with its own store.
        // MAAI001: AgentFileStore is marked "evaluation purposes only" - the
        // rationale is the same as in AgentDefinitionCompiler.
#pragma warning disable MAAI001
        services.TryAddTraconDefault<Microsoft.Agents.AI.AgentFileStore>(
            static provider => new OrdinalInMemoryAgentFileStore(provider.GetService<TimeProvider>()));
#pragma warning restore MAAI001

        // Compiler and cache. The cache takes its two bounds from Tracon:AgentCache and the clock from the
        // container; TimeProvider may not be registered, so it is read with GetService and the
        // constructor falls back to the system clock.
        services.TryAddSingleton(static provider => new CompiledAgentCache(
            provider.GetRequiredService<IOptions<TraconOptions>>().Value.AgentCache,
            provider.GetService<TimeProvider>()));

        // Sub-agent resolver. Requests the catalog on FIRST USE, not in its
        // CONSTRUCTOR; otherwise the IAgentCatalog -> IAgentSource ->
        // AgentDefinitionCompiler -> resolver -> IAgentCatalog cycle could not be built.
        services.TryAddSingleton<CallableAgentResolver>();

#pragma warning disable MAAI001 // AgentFileStore — the rationale is the same as in AgentDefinitionCompiler.
        services.TryAddSingleton(static provider => new AgentDefinitionCompiler(
            provider.GetRequiredService<IModelProviderRegistry>(),
            provider.GetRequiredService<IToolRegistry>(),
            new AgentCompilationServices
            {
                LoggerFactory = provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>(),
                Provider = provider,

                // When not registered, MAF's in-memory default is used.
                // Tracon.PostgreSql fills this in with PostgresChatHistoryProvider.
                ChatHistoryProvider = provider.GetService<Microsoft.Agents.AI.ChatHistoryProvider>(),
                Skills = provider.GetRequiredService<AgentSkillCatalog>(),

                // When not registered, there is no script support: no script can run.
                Scripts = provider.GetService<SkillScriptSupport>(),
                CallableAgents = provider.GetRequiredService<CallableAgentResolver>(),
                TenantContext = provider.GetRequiredService<ITenantContext>(),
                UtilityModel = provider.GetRequiredService<IOptions<TraconOptions>>().Value.UtilityModel,
                FileStore = provider.GetRequiredService<Microsoft.Agents.AI.AgentFileStore>(),

                // When not registered, a definition using McpResourceUris gets a
                // compilation error. Tracon.Mcp's UseMcp() call registers this.
                McpResources = provider.GetService<IMcpResourceMessageFactory>(),

                // When not registered, a definition naming McpSkills gets a
                // compilation error. Tracon.Mcp's UseMcp() call registers this.
                McpSkills = provider.GetService<IMcpSkillsSourceFactory>(),

                // When the slot holds no store, a definition requesting
                // EnableVectorSearch gets a compilation error.
                // Tracon.PostgreSql's UsePostgreSql() call fills the slot.
                VectorSearchStore = provider.GetRequiredService<VectorSearchStoreSlot>().Store,

                // The consumer registers their own IEmbeddingGenerator; the compiler takes it
                // inside the OpenTelemetry ring.
                EmbeddingGenerator = provider.GetRequiredService<InstrumentedEmbeddings>().Generator,
                KnowledgeMaxResults = provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>().Value.MaxResults,
                KnowledgeSearchMode = provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>().Value.SearchMode,

                // Resolves SharedInstructionsName. Registered unconditionally a few
                // lines below (the in-memory store by default), so this is never null
                // in practice - GetService, not GetRequiredService, only to avoid a
                // hard dependency order requirement between the two registrations.
                DefinitionStore = provider.GetService<IAgentDefinitionStore>(),
                AgentGraph = provider.GetRequiredService<IOptions<TraconOptions>>().Value.AgentGraph,
                TimeProvider = provider.GetService<TimeProvider>(),

                // The loop stop criteria a host added with
                // AddLoopEvaluator. Empty when none was added, and a definition
                // that names an unknown kind then fails to compile.
                LoopCriteria = provider.GetServices<TraconLoopEvaluatorRegistration>(),

                // The judge binding an aiJudge loop criterion calls. Unconfigured
                // unless AddModelRunJudge was called, in which case that criterion
                // fails to compile instead of borrowing the agent's own model.
                JudgeOptions = provider.GetService<IOptions<ModelRunJudgeOptions>>()?.Value,

                // The SAME store the registry checks: its policy enters the
                // compiled-agent cache key, so a policy saved after an agent was
                // cached reaches the next resolve.
                TenantEgressPolicies = provider.GetService<ITenantEgressPolicyStore>(),

                // The agent extensions a host added with AddAgentExtension.
                // Empty when none was added, and a definition that names one then
                // fails to compile.
                AgentExtensions = provider.GetServices<IAgentExtension>(),

                // The hosted tools a host added with AddHostedTool. Empty when none was
                // added, and a definition that selects a name then fails to compile as an unknown tool.
                HostedTools = provider.GetRequiredService<HostedToolRegistry>(),
                MaxToolsPerAgent = provider.GetRequiredService<IOptions<TraconOptions>>().Value.Tools.MaxToolsPerAgent,
            }));
#pragma warning restore MAAI001

        // Knowledge base management surface: document upload,
        // search, delete, list. While IsSupported == false, every method
        // throws an overt TraconException.
        // Every embedding call passes the tenant's provider checks; the
        // explicit factory makes the stores reach the check by construction.
        // Whether this host has a vector search store. The consumer's own registration, if any;
        // a provider that ships a store replaces this. Never resolve IVectorSearchStore to ask:
        // see VectorSearchStoreSlot.
        services.TryAddSingleton(static provider => new VectorSearchStoreSlot(provider.GetService<IVectorSearchStore>()));

        // The registered generator is wrapped once, and the three callers below take that one.
        services.TryAddSingleton(static provider => new InstrumentedEmbeddings(
            provider.GetService<Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>>(),
            provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()));

        services.TryAddSingleton(static provider => new EmbeddingProviderAccess(
            provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>(),
            provider.GetRequiredService<InstrumentedEmbeddings>().Generator,
            provider.GetService<ITenantEgressPolicyStore>(),
            provider.GetService<ITenantProviderBindingStore>(),
            provider.GetService<TenantProviderCredentialResolver>(),
            provider.GetService<IOptions<TraconTenantProviderOptions>>()));

        // Counts the tokens a search_knowledge query embeds into its run, priced at the embedding's own model.
        services.TryAddSingleton(static provider => new EmbeddingUsageMeter(
            provider.GetRequiredService<EmbeddingProviderAccess>(),
            provider.GetService<IRunPricingResolver>()));

        // The models configured outside a catalog whose price the startup warning and the diagnostics report check.
        services.TryAddSingleton(static provider => new ConfiguredModelPricing(
            provider.GetServices<IConfiguredMediaModelSource>(),
            provider.GetRequiredService<EmbeddingProviderAccess>(),
            provider.GetRequiredService<VectorSearchStoreSlot>()));

        services.TryAddSingleton(static provider => new KnowledgeIngestionService(
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<IOptions<TraconKnowledgeOptions>>(),
            provider.GetRequiredService<VectorSearchStoreSlot>().Store,
            provider.GetRequiredService<InstrumentedEmbeddings>().Generator,
            provider.GetRequiredService<EmbeddingProviderAccess>()));

        // Definition validation endpoint. Repeats the real
        // compilation path in its own order; IAgentCatalog can be taken directly
        // here because, unlike CallableAgentResolver, the validator is not part
        // of IAgentCatalog's OWN setup - it is a consumer added afterward, so
        // there is no risk of a circular dependency.
        services.TryAddSingleton(static provider => new AgentDefinitionValidator(
            provider.GetRequiredService<IModelProviderRegistry>(),
            provider.GetRequiredService<IToolRegistry>(),
            provider.GetRequiredService<AgentSkillCatalog>(),
            provider.GetRequiredService<IAgentCatalog>(),
            provider.GetRequiredService<AgentDefinitionCompiler>(),
            provider.GetRequiredService<IOptions<TraconOptions>>(),
            // When not registered, Tracon.Mcp is not in use; missing tool
            // names are reported directly as an error without attempting a fresh MCP scan.
            provider.GetService<IMcpToolRefresher>(),
            // A loop reviewer's version pin is looked up here, the way a workflow node's is.
            provider.GetService<IAgentDefinitionStore>(),
            // The call graph follows the definition of an agent that a definition source or the code holds.
            provider.GetRequiredService<AgentDefinitionLookup>()));

        // The same instance behind the public interface, for a host that writes definitions from its own code. The
        // host's own registration of the interface wins (TryAdd).
        services.TryAddSingleton<IAgentDefinitionValidator>(static provider => provider.GetRequiredService<AgentDefinitionValidator>());

        // Audit trail. The actor is read from AuditActorContext (AsyncLocal);
        // Tracon.AspNetCore writes HttpContext.User there at the start of
        // every protected request. This way Core can read the actor without
        // adding a dependency on ASP.NET Core.
        services.TryAddTraconDefault<IAuditLog, InMemoryAuditLog>();
        services.TryAddSingleton<IAuditActorResolver, AmbientAuditActorResolver>();

        // At-rest content protection. The default writes plaintext
        // unchanged; AddContentProtection(...) replaces it (the zero-surprise rule's gate is the
        // registration itself, same pattern as IAuditLog above).
        services.TryAddSingleton<IContentProtector>(NullContentProtector.Instance);
    }

    private static void RegisterCatalogAssembly(IServiceCollection services)
    {
        // A/B experiments. Since it is an entity the admin
        // creates/starts/stops, it is wrapped with the audit trail decorator
        // for the same rationale as IAgentDefinitionStore (unlike
        // IEvalStore/IJobStore, which are a byproduct of execution).
        services.TryAddTraconDefault<IExperimentStore>(static provider => new AuditingExperimentStore(
            new InMemoryExperimentStore(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingExperimentStore>>(),
            provider.GetRequiredService<TraconMetrics>()));
        services.TryAddSingleton<ExperimentAssignmentResolver>();

        services.TryAddTraconDefault<ITenantStore>(static provider => new AuditingTenantStore(
            new InMemoryTenantStore(),
            provider.GetRequiredService<IAuditLog>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<IAuditActorResolver>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AuditingTenantStore>>(),
            provider.GetRequiredService<TraconMetrics>()));

        // Telemetry. Metrics are set up through IMeterFactory when it is
        // registered; otherwise it creates its own Meter - the consumer is not
        // forced to call AddMetrics().
        services.TryAddSingleton(static provider => new TraconMetrics(
            provider.GetService<System.Diagnostics.Metrics.IMeterFactory>(),
            provider.GetService<IOptionsMonitor<TraconOptions>>()));

        // The span collector registers the ActivityListener in its
        // constructor; this is why resolving it once at the start is enough.
        // RunRecordingAgentDecorator resolves it.
        services.TryAddSingleton<RunTraceCollector>();

        // Code-defined approval policies (AddToolApprovalPolicy). Always
        // registered, even with no policies added — the registry is then empty and
        // every tool falls straight through to the data rules.
        services.TryAddSingleton<ToolApprovalPolicyRegistry>();

        // Service that evaluates approval rules.
        services.TryAddSingleton<ToolApprovalRuleEvaluator>();

        // A consumer's presentation resolver for a pending approval
        // request. NullToolApprovalPresenter is the no-op default; TryAdd
        // means a consumer's own registration always wins.
        services.TryAddSingleton<IToolApprovalPresenter>(NullToolApprovalPresenter.Instance);
        services.TryAddSingleton<ToolApprovalPresenterRunner>();

        // Session lifecycle. Independent of the store.
        // An explicit factory is used: the built-in DI container does not fill
        // in constructor parameters that carry a default value, TimeProvider
        // may not be registered.
        services.TryAddSingleton(static provider => new AgentSessionManager(
            provider.GetRequiredService<ISessionStore>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<IRunAttributionContext>(),
            provider.GetService<Microsoft.Extensions.Options.IOptionsMonitor<TraconSessionOwnershipOptions>>(),
            // The copy of a session's content a host's vector store keeps (conversation
            // memory). Empty unless UseConversationMemory was called.
            provider.GetServices<ISubjectContentEraser>(),
            provider.GetService<Microsoft.Agents.AI.ChatHistoryProvider>()));

        // The questions the HTTP endpoints ask before a run starts, for a host that runs an agent in
        // process. The session manager does not ask them (work with no caller has no identity), so a
        // host calls this explicitly.
        services.TryAddSingleton(static provider => new RunAdmission(
            provider.GetRequiredService<IRunAuthorizationHandler>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<IRunAttributionContext>(),
            provider.GetService<Microsoft.Extensions.Options.IOptionsMonitor<TraconSessionOwnershipOptions>>(),
            provider.GetRequiredService<ISessionStore>(),
            provider.GetRequiredService<IRunStore>(),
            provider.GetService<QuotaEnforcer>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<RunAdmission>>()));

        // A step of the host's own code recorded as a run: the third recorder, with the services every recorder shares.
        services.TryAddSingleton<ITraconStepRunner>(static provider => new TraconStepRunner(
            RunRecordingServices.Create(provider),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TraconStepRunner>>()));

        // The one path that deletes a session for a caller — record, the
        // copy of its content and its attachments. Internal: the HTTP edge asks the gates
        // first, so no consumer may reach it around them.
        services.TryAddSingleton(static provider => new SessionDeletion(
            provider.GetRequiredService<AgentSessionManager>(),
            provider.GetRequiredService<IAttachmentStore>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<ProviderFileReapSignal>()));

        // Conversation branching. IConversationBranchStore is
        // registered only while a SQL provider is on; without it, the service
        // says "not supported" and the endpoint returns 501 (see ConversationBranchService.IsSupported).
        services.TryAddSingleton(static provider => new ConversationBranchService(
            provider.GetRequiredService<ISessionStore>(),
            provider.GetRequiredService<IAgentCatalog>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<IConversationBranchStore>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<ConversationBranchService>>()));

        // The one place a parameterized run is compiled outside the catalog
        // Queued runs, batch items, approval resumes and workflow steps
        // all share it, so the decorator chain is applied in one spot.
        services.TryAddSingleton(static provider => new AgentSourceFailures(
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CompositeAgentCatalog>>(),
            provider.GetRequiredService<TraconMetrics>()));

        // Finds the definition behind a name the way the catalog resolves it: the sources in priority order,
        // the first one that holds the name. The parameter gate, the queue, eval, replay and every other
        // path that binds values read the schema from here, so they cannot disagree with the catalog.
        services.TryAddSingleton(static provider => new AgentDefinitionLookup(
            provider.GetServices<IAgentSource>(),
            provider.GetRequiredService<AgentSourceFailures>()));

        services.TryAddSingleton(static provider => new ParameterizedAgentFactory(
            provider.GetRequiredService<AgentDefinitionLookup>(),
            provider.GetRequiredService<AgentDefinitionCompiler>(),
            provider.GetServices<IAgentDecorator>(),
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<TraconOptions>>()));

        // Replay. Uses NOT the catalog but the definition store and
        // the compiler: model binding and tool modes require recompiling the
        // definition, and the result does NOT ENTER the cache.
        services.TryAddSingleton(static provider => new RunReplayService(
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<IRunInputStore>(),
            provider.GetRequiredService<IAgentDefinitionStore>(),
            provider.GetRequiredService<IAgentCatalog>(),
            provider.GetRequiredService<AgentDefinitionCompiler>(),
            provider.GetRequiredService<IToolRegistry>(),
            provider.GetServices<IAgentDecorator>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<ParameterizedAgentFactory>()));

        // Catalog sources. TryAddEnumerable prevents the same type from being added twice.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentSource, CodeAgentSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentSource, DefinitionStoreAgentSource>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, AgentSourceValidationService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, ToolRegistrationValidationService>());

        // Reports non-persistent storage in the Production environment. It reads
        // no database, so it is independent of migration order; it only looks at
        // which store implementations the container resolved.
        //
        // The explicit factory is REQUIRED, not a style choice: IHostEnvironment
        // is registered by the host, and AddTracon() is also valid on a bare
        // service collection with no host behind it. With constructor resolution
        // the container treats the missing dependency as an error even though the
        // parameter is nullable, and enumerating the start-up checks then throws
        // for every consumer - measured.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, NonPersistentStorageWarningService>(
            static provider => new NonPersistentStorageWarningService(
                provider.GetService<IHostEnvironment>(),
                provider.GetRequiredService<IAgentDefinitionStore>(),
                provider.GetRequiredService<IRunStore>(),
                provider.GetRequiredService<ISessionStore>(),
                provider.GetRequiredService<ILogger<NonPersistentStorageWarningService>>())));

        // Reports two other Production silent gaps: no IContentGuard registered
        // (content moderation never runs) and data retention left disabled from
        // configuration (rows accumulate indefinitely unless a database policy
        // exists). Same explicit-factory rationale as the warning above -
        // IHostEnvironment is host-provided and optional here.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITraconStartupCheck, SilentGapWarningService>(
            static provider => new SilentGapWarningService(
                provider.GetService<IHostEnvironment>(),
                provider.GetServices<IContentGuard>(),
                provider.GetRequiredService<IOptions<TraconRetentionOptions>>(),
                provider.GetRequiredService<ILogger<SilentGapWarningService>>(),
                provider.GetRequiredService<IServiceScopeFactory>())));

        // What every recorder of a run shares: the agent recorder, the workflow runner and the model judge.
        // One registration, so a dependency of the run path is added in one place. The container-built
        // type resolves every member with GetRequiredService (see RunRecordingServices.Create): a member
        // left null here switches its feature off while the build and the tests stay green.
        services.TryAddSingleton(static provider => RunRecordingServices.Create(provider));

        // Closes a run from outside the runner that opened it (an expired request, a refused job, a cancel of a queued
        // run, an orphan) and hands the closing event to every sink. Every such close goes through it.
        services.TryAddSingleton(static provider => RunClosure.Create(provider));

        // Cancels a run from host code and from POST /api/runs/{id}/cancel: queued, running here or elsewhere, or waiting
        // for a person. Scoped: it reads the tenant of the call.
        services.TryAddScoped<IRunCancellationService>(static provider => new RunCancellationService(
            new RunCancellationStores(
                provider.GetRequiredService<IRunStore>(),
                provider.GetRequiredService<IJobStore>(),
                provider.GetRequiredService<IPendingApprovalStore>(),
                provider.GetRequiredService<IWorkflowResponseStore>(),
                provider.GetService<IWorkflowRequestStore>()),
            provider.GetRequiredService<IRunCancellationRegistry>(),
            provider.GetRequiredService<IOptionsMonitor<RunReconciliationOptions>>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetRequiredService<RunClosure>(),
            new RunCancellationAudit(
                provider.GetRequiredService<IAuditLog>(),
                provider.GetRequiredService<IAuditActorResolver>(),
                provider.GetRequiredService<TraconMetrics>()),
            provider.GetRequiredService<ILoggerFactory>(),
            provider.GetService<TimeProvider>()));

        // Queues user messages for running agent runs from host code and POST /api/runs/{id}/inject.
        // Scoped: it reads the current tenant and attribution context.
        services.TryAddScoped<IRunInjectionService>(static provider => new RunInjectionService(
            provider.GetRequiredService<IRunStore>(),
            provider.GetRequiredService<AgentDefinitionLookup>(),
            provider.GetRequiredService<IRunInjectionStore>(),
            provider.GetRequiredService<ITenantContext>(),
            provider.GetService<IRunAttributionContext>(),
            provider.GetService<TimeProvider>(),
            new RunCancellationAudit(
                provider.GetRequiredService<IAuditLog>(),
                provider.GetRequiredService<IAuditActorResolver>(),
                provider.GetRequiredService<TraconMetrics>()),
            provider.GetRequiredService<ILoggerFactory>()));

        // Wrappers. Application order is determined by Order:
        // run recording (0) → telemetry (10) → tool approval (20) → agent.
        //
        // The recording decorator is set up with an explicit factory: it is built from the shared
        // services above, and its constructor is internal.
        //
        // The two-type-argument overload is REQUIRED: with the single-argument
        // form, the factory's return type becomes IAgentDecorator and
        // TryAddEnumerable cannot tell the implementations apart, producing
        // an "indistinguishable from other services" error.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentDecorator, RunRecordingAgentDecorator>(
            static provider => new RunRecordingAgentDecorator(
                provider.GetRequiredService<RunRecordingServices>(),
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RunRecordingAgent>>())));

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentDecorator, OpenTelemetryAgentDecorator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentDecorator, ToolApprovalAgentDecorator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentDecorator, StructuredResponseValidatingAgentDecorator>());

        services.TryAddSingleton<IAgentCatalog>(static provider => new CompositeAgentCatalog(
            provider.GetServices<IAgentSource>(),
            provider.GetServices<IAgentDecorator>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CompositeAgentCatalog>>(),
            provider.GetRequiredService<TraconMetrics>(),
            provider.GetRequiredService<AgentDefinitionLookup>(),
            provider.GetRequiredService<ParameterizedAgentFactory>()));

        // Graceful-shutdown drain. Registered LAST among
        // IHostedService implementations: the generic host stops hosted
        // services in the REVERSE of their registration order, so this one's
        // StopAsync runs FIRST during shutdown -- before JobWorkerBackgroundService
        // and RunReconciliationService stop, while runs they started are
        // still in flight. Always registered; while
        // TraconDrainOptions.Enabled is off (the default) IsDraining
        // never becomes true and StopAsync returns immediately.
        services.TryAddSingleton<TraconDrainService>();
        services.TryAddSingleton<ITraconDrainState>(
            static provider => provider.GetRequiredService<TraconDrainService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TraconDrainService>(
            static provider => provider.GetRequiredService<TraconDrainService>()));

    }
}
