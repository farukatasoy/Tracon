// Tracon sample host.
//
// This project demonstrates Tracon's capabilities in a real ASP.NET Core
// application: tool registration, code-defined agents, the catalog, run
// recording, database persistence, and multiple model providers.
//
// Two configurations are both supported (the "zero surprises" rule):
//   - an API key is configured  -> real OpenAI models
//   - no API key is configured  -> EchoModelProvider, which makes no network calls, or a
//     local model server (Ollama, Foundry Local) when its address and model are set
//   - a connection string is configured -> a SQL persistence store; otherwise
//     in-memory stores
//
// HTTP layer: a single `app.MapTracon("/tracon")` call wires up the
// management API and the OpenAI-compatible run endpoints.
//
// UI: the `.UseUI()` call registers the UI assets and opens a control plane
// running at http://localhost:5080/tracon.
//
// Observability, tool approval, and remote MCP tools:
//   - spans and metrics are produced automatically (TraconDiagnostics)
//   - the `cancel_order` tool requires approval; the UI shows an approval card
//   - `.UseMcp()` discovers tools from remote MCP servers
//
// Provider expansion and health checks:
//   - `.UseOpenAICompatible(name, ...)` connects to any OpenAI-compatible
//     endpoint (OpenRouter, Groq, vLLM, local Ollama/LM Studio...)
//   - `/tracon/api/models/health` checks provider reachability (produces
//     no cost); a circuit breaker temporarily stops a provider after
//     consecutive failures
//
// Agent-calls-agent:
//   - `CallableAgents` grants an agent permission to call other agents; an entry can pin
//     the version of the callee that runs (`new CallableAgentReference { Name = ..., Version = 2 }`)
//   - each sub-call produces a SEPARATE `runs` row; the UI draws it as a tree
//   - depth, token, and count limits are configured under `Tracon:AgentGraph`
//
// Workflow execution:
//   - `.UseWorkflows()` turns on the engine; `AddWorkflow(...)` defines a free-form
//     graph in code
//   - a workflow defined from the UI can only chain agents already in the
// catalog
//   - each execution is one `runs` row; the agents inside it attach beneath it
//   - a checkpoint is written at every super-step, so unfinished work can resume
//
// First-class Anthropic and Google providers:
//   - `.UseAnthropic(...)` and `.UseGoogle(...)` — both use the OFFICIAL SDK
//   - `ModelBinding.ProviderSettings` carries provider-specific, per-agent
//     settings (prompt caching, thinking budget, Gemini safety thresholds)
//   - a response that comes back EMPTY due to a safety filter is recorded as a
//     `content_filtered` error
//
// Azure OpenAI:
//   - `.UseAzureOpenAI(...)` — an ENDPOINT is required; Azure has no single
//     global address
//   - 🚨 `ModelBinding.Model` carries the DEPLOYMENT name, not the model name,
//     for this provider
//   - credentials are supplied via API key or Microsoft Entra; `Azure.Identity`
//     is NOT a dependency of Tracon, the credential factory comes from the
//     consumer
//
// Set secrets before running:
//   dotnet user-secrets set "Tracon:PostgreSql:ConnectionString" "Host=localhost;Database=Tracon;Username=...;Password=..."
//
// For SQL Server (instead of PostgreSQL; not given at the same time as either):
//   dotnet user-secrets set "Tracon:SqlServer:ConnectionString" "Server=localhost,1433;Database=Tracon;User Id=sa;Password=...;TrustServerCertificate=true"
//   dotnet user-secrets set "Tracon:Providers:OpenAI:ApiKey" "sk-..."
//   dotnet user-secrets set "Tracon:Providers:OpenAICompatible:openrouter:ApiKey" "sk-or-..."
//   dotnet user-secrets set "Tracon:Providers:Anthropic:ApiKey" "sk-ant-..."
//   dotnet user-secrets set "Tracon:Providers:Google:ApiKey" "AIza..."
//   dotnet user-secrets set "Tracon:Providers:AzureOpenAI:Endpoint" "https://<resource>.openai.azure.com/"
//   dotnet user-secrets set "Tracon:Providers:AzureOpenAI:ApiKey" "..."

using System.Text.Json;
using CommunityToolkit.VectorData.PgVector;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation.Quality;
using Microsoft.Extensions.VectorData;
using OpenAI;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Tracon;
using Tracon.Api;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();

// Telemetry export: the OTLP exporter, registered only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (see `OtlpExport`).
OtlpExport.AddWhenConfigured(builder.Services, builder.Configuration);

// Role-based authorization.
//
// 🚨 Tracon defines only the policy NAMES (TraconPolicies.Reader /
// Operator / Admin); the consumer binds them to its own identity system. When a
// name is not registered, every RequireRole(...) call inside Tracon is a
// NO-OP and the endpoint keeps only the three-layer guard (loopback, bearer
// token, general policy). That is the documented upgrade-safe behavior — but it
// also meant this reference application could never SHOW a role blocking
// anything.
//
// Turning `Tracon:Demo:Roles:Enabled` on registers the three names and a
// demonstration identity scheme that reads the role from a request header. The
// scheme verifies NOTHING and is unfit for production; a real deployment binds
// the same three names to OpenID Connect, JWT bearer or Windows authentication.
var demoRolesEnabled = builder.Configuration.GetValue<bool>("Tracon:Demo:Roles:Enabled");

if (demoRolesEnabled)
{
    builder.Services
        .AddAuthentication(DemoRoleAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, DemoRoleAuthenticationHandler>(
            DemoRoleAuthenticationHandler.SchemeName,
            configureOptions: null);

    // Reader ⊂ Operator ⊂ Admin: a higher role satisfies the lower policy too.
    builder.Services.AddAuthorizationBuilder()
        .AddPolicy(
            TraconPolicies.Reader,
            policy => policy.RequireRole(DemoRoles.Reader, DemoRoles.Operator, DemoRoles.Admin))
        .AddPolicy(
            TraconPolicies.Operator,
            policy => policy.RequireRole(DemoRoles.Operator, DemoRoles.Admin))
        .AddPolicy(
            TraconPolicies.Admin,
            policy => policy.RequireRole(DemoRoles.Admin));
}

// The OpenAPI document is the CONSUMER's choice. Tracon.AspNetCore does
// NOT depend on this package; endpoints carry metadata from the shared
// framework and appear in the document automatically once AddOpenApi() is
// called.
//
// The bare AddOpenApi() call is required: the XML documentation interceptor matches
// only that exact invocation, so a configuration delegate passed to it would drop
// every schema description. The correction below is registered by name next to it.
builder.Services.AddOpenApi();

// This repository publishes its OpenAPI document and generates two clients from it,
// so the three shapes the generator writes loosely are corrected here. A consumer
// that only reads the document in Swagger UI does not need this step.
builder.Services.Configure<Microsoft.AspNetCore.OpenApi.OpenApiOptions>("v1", PublishedDocumentCorrections.Configure);

// Run attribution: who ran this, and for which job. Registered BEFORE
// AddTracon() so it wins the TryAdd — the consumer's binding to its own
// identity pipeline always beats the built-in default.
//
// 🚨 The user is NEVER read from the run request body; see the class remarks.
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IRunAttributionContext, DemoRunAttributionContext>();

// Run authorization. Tracon ships AllowAllRunAuthorizationHandler
// by default, so without this block the seam is invisible here: every run is
// allowed and no case can show one being refused. The alternative was to
// hand-edit this file for a test and undo the edit afterwards, which is not a
// mechanism — the next person has to rediscover it, and a forgotten edit ships.
//
// 🚨 Registered BEFORE AddTracon() for the same reason as IRunAttributionContext
// above: TryAddSingleton must not overwrite it. The identity it compares
// against comes from the X-Demo-User header (DemoRunAttributionContext).
//
// An unrecognized value STOPS the application instead of falling back to the
// allow-all default: a misspelled mode that quietly allowed everything would
// turn a refusal test green for the wrong reason.
if (builder.Configuration[DemoRunAuthorization.ModeKey] is { Length: > 0 } demoAuthorizationMode)
{
    var parsedMode = demoAuthorizationMode.Trim().ToLowerInvariant() switch
    {
        "deny-all" => DemoRunAuthorizationMode.DenyAll,
        "allow-user-a" => DemoRunAuthorizationMode.AllowUserA,
        "throw" => DemoRunAuthorizationMode.Throw,
        "deny-foreign-session" => DemoRunAuthorizationMode.DenyForeignSession,
        "deny-session-read" => DemoRunAuthorizationMode.DenySessionRead,
        "deny-session-list" => DemoRunAuthorizationMode.DenySessionList,
        "deny-session-delete" => DemoRunAuthorizationMode.DenySessionDelete,
        "deny-session-branch" => DemoRunAuthorizationMode.DenySessionBranch,
        "deny-session-voice" => DemoRunAuthorizationMode.DenySessionVoice,
        _ => throw new InvalidOperationException(
            $"'{DemoRunAuthorization.ModeKey}' is '{demoAuthorizationMode}', which is not a known "
            + "mode. Use one of: deny-all, allow-user-a, throw, deny-foreign-session, "
            + "deny-session-read, deny-session-list, deny-session-delete, deny-session-branch, "
            + "deny-session-voice."),
    };

    builder.Services.AddSingleton<IRunAuthorizationHandler>(provider =>
        new DemoRunAuthorization(
            parsedMode,
            provider.GetRequiredService<ILogger<DemoRunAuthorization>>()));
}

// Tool-approval presentation: turns the cancel_order approval
// card's raw `{ "orderId": "ORD-1001" }` into "Cancel order for Priya Shah".
// Registered BEFORE AddTracon() for the same reason as
// IRunAttributionContext above — TryAddSingleton must not overwrite it.
builder.Services.AddSingleton<IToolApprovalPresenter, OrderApprovalPresenter>();

// 🚨 Tool authorization. Tracon allows every tool call unless a
// consumer refuses one, so this seam is invisible here by default. Same
// reasoning as Tracon:Demo:RunAuthorization:Mode: a refusal that can
// only be produced by editing this file and undoing the edit is not a
// mechanism. `deny-all` refuses every call.
if (builder.Configuration["Tracon:Demo:ToolAuthorization:Mode"] is { Length: > 0 } toolAuthMode)
{
    if (!string.Equals(toolAuthMode.Trim(), "deny-all", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException(
            $"'Tracon:Demo:ToolAuthorization:Mode' is '{toolAuthMode}', which is not a known mode. "
            + "The only supported value is: deny-all.");
    }

    builder.Services.AddSingleton<IToolAuthorizationHandler, DemoDenyAllToolAuthorization>();
}

// Response caching needs an IDistributedCache; Tracon
// never registers one itself (an agent that enables ResponseCache without
// this line fails to compile with a message naming exactly this gap).
// AddDistributedMemoryCache() is enough for a single-instance sample; a real
// multi-instance deployment points this at Redis/SQL Server instead. Set
// `Tracon:Demo:RedisConnectionString` to run two instances of this sample on one Redis: the
// cache is then shared, which `Tracon:Mcp:OAuthTokenStore = DistributedCache` needs (it keeps
// an MCP server's OAuth token there, encrypted; the content protection below is on already).
if (builder.Configuration["Tracon:Demo:RedisConnectionString"] is { Length: > 0 } redisConnectionString)
{
    builder.Services.AddStackExchangeRedisCache(options => options.Configuration = redisConnectionString);
}
else
{
    builder.Services.AddDistributedMemoryCache();
}

// The scoped dependency of OrderLedgerTools, an instance-method tool: every tool call gets a new OrderLedger. The tool
// class itself is not registered here; AddGeneratedTools() below builds it from its constructor inside the call's scope.
builder.Services.AddScoped<OrderLedger>();

var tracon = builder.AddTracon()
    // Tools are defined ONLY in code. The UI lets a user pick from this list;
    // it never lets them write tool code. This is a security boundary.
    // Methods not marked with [TraconTool] are never scanned.
    // Registered by a compile-time source generator — NO REFLECTION, no AOT
    // warning. It finds every [TraconTool]-marked method in this assembly
    // (OrderTools). Use AddToolsFrom for tools defined in another assembly.
    .AddGeneratedTools()
    // A client-side tool: its DECLARATION lives here, in code, like
    // every other tool, but the server never runs it. The model's call
    // is returned to the caller (a browser), which reads its own shopping
    // cart from local storage — something only the browser can see — and
    // sends the result back via `toolResults` on the next run request.
    .AddClientTool(
        "read_shopping_cart",
        "Reads the items currently in the customer's shopping cart in the browser.",
        System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
            """{"type":"object","properties":{}}"""))
    // Remote MCP servers. A server definition is added from the UI or the
    // /api/mcp-servers endpoint; discovery runs in the background. Nothing
    // happens if no server is registered. MCP tools require approval by
    // default.
    // Settings are read from the `Tracon:Mcp` section; defaults apply if
    // the section is absent. 🚨 Without this overload, an environment
    // variable such as `Tracon:Mcp:RefreshInterval` did NOTHING, WITH NO
    // ERROR AT ALL.
    .UseMcp(builder.Configuration.GetSection(TraconMcpOptions.SectionName), configure: null)
    // The other side of the mirror — exposes Tracon's own agents to the
    // outside. "summarizer" is chosen deliberately: it carries no tool, so it
    // never touches the approval boundary. Default MaxDepth=1: an inbound
    // call can delegate at most one level further (the same depth check as
    // ChildAgentInvoker). EnableTasks is off by default; the sample turns it
    // on to demonstrate the MCP Tasks extension end to end.
    .UseMcpServer(o =>
    {
        // 🚨 Which agents are exposed is a SECURITY decision, so the default is
        // the single agent this sample means to publish. The configuration key
        // exists for the same reason as Tracon:Demo:RunAuthorization:Mode
        // The guard that refuses to expose an agent carrying an
        // approval-requiring tool can only be OBSERVED by exposing a different
        // agent, and a line that has to be edited and put back is not a
        // mechanism. An empty or absent key keeps the safe default.
        foreach (var name in DemoExposedAgents(builder.Configuration, "Mcp"))
        {
            o.ExposedAgents.Add(name);
        }

        // Skills published through the MCP Skills extension: none unless named, e.g.
        // Tracon__Demo__ExposedSkills=refund-policy. Publishing a skill is its own decision.
        foreach (var name in (builder.Configuration["Tracon:Demo:ExposedSkills"] ?? string.Empty)
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            o.ExposedSkills.Add(name);
        }

        o.EnableTasks = true;
    })
    .UseA2A(o =>
    {
        foreach (var name in DemoExposedAgents(builder.Configuration, "A2A"))
        {
            o.ExposedAgents.Add(name);
        }
    })
    // The workflow execution engine. Agents in the catalog are wired together
    // with ready-made patterns. If the engine is not registered, definitions
    // are still manageable — only the run endpoint returns 501.
    .UseWorkflows()
    // The embedded management UI. No separate mapping call is needed:
    // MapTracon finds the registration and mounts the UI under the same
    // prefix.
    .UseUI()
    // Content moderation. 🚨 WITHOUT this call, no prompt is filtered, no
    // response is inspected, and no ring is added to the model pipeline: the
    // registration is the gate for the zero-surprise rule, not an Enabled flag.
    //
    // The sample app DELIBERATELY turns the guard on, so that this capability
    // is demonstrable. The built-in guard makes two decisions: a denied term
    // -> Block, a PII pattern -> Mask. The card-number pattern runs Luhn
    // validation, so an order number is never masked by mistake.
    //
    // A consumer plugs in their own rule set by implementing IContentGuard
    // and calling .AddContentGuard<T>(); multiple guards run in sequence and
    // the strictest verdict wins.
    // At-rest content protection. 🚨 WITHOUT this call, the settings below
    // are read but never applied: the registration itself is the zero-surprise rule's gate, same
    // as the content guard above. Settings (Enabled/ActiveKeyId/Keys) live in
    // appsettings.json; the raw key material never does (see the "//" note
    // next to ContentProtection there) — only when a SQL provider is also
    // configured does a missing key value surface, and only then (session
    // state, run input, tool arguments/results, agent files, and attachments
    // are the columns this sample leaves in scope).
    .AddContentProtection();

// A refused role or policy answers with a ProblemDetails body, as Tracon's own refusals
// do. WITHOUT this call the answer of the authorization middleware is empty: the status
// code and nothing else, while the published document says problem+json. The key turns it
// off so the empty answer can still be observed in one run.
if (builder.Configuration.GetValue("Tracon:Demo:ProblemDetailsOnDenial", defaultValue: true))
{
    tracon.UseProblemDetailsOnDenial();
}

// The provider is optional. Without an API key, the app runs with a sample
// provider that makes no network calls; nothing breaks.
var openAi = builder.Configuration.GetSection(OpenAIProviderOptions.SectionName);
var openAiEnabled = !string.IsNullOrWhiteSpace(openAi["ApiKey"]);

if (openAiEnabled)
{
    // This single call registers two providers: "openai" (Chat Completions)
    // and "openai-responses" (Responses API). An agent definition chooses
    // between them through ModelBinding.Provider.
    tracon.UseOpenAI(openAi);

    // Provider-hosted live voice. ⚠️ CHANGES THE HOSTING MODEL and opens an
    // outbound connection billed BY THE SECOND, which is why it is a separate
    // call rather than a flag on UseOpenAI: an application opts into the spend
    // explicitly.
    //
    // The provider runs the conversation and carries the audio straight to the
    // browser over WebRTC. Tracon stands in two places: it creates the
    // session — so tenancy, role and concurrency gates apply and the raw API key
    // never reaches the browser — and it attaches a server-side control
    // connection that turns the work the model delegates into ORDINARY runs,
    // with the same tools, guards, quota, cost and audit trail as
    // POST /api/agents/{name}/run.
    //
    // This is independent of UseVoiceConversation() above: that layer has
    // Tracon transcribe, run and synthesize for providers with no realtime
    // API. Both can be on at once.
    // 🚨 The three calls below are normally unconditional. They are wrapped
    // because each one is a SEAM whose absence has its own documented answer
    // — a 501 naming the missing call, a route that does not exist at all, a
    // startup failure naming the three registration options — and none of
    // those answers can be observed while the call is always made.
    //
    // `Tracon:Demo:SuppressRegistrations` takes a comma-separated list of the
    // names below and skips those registrations. It follows one rule: a line that
    // has to be commented out and put back is not a mechanism. An empty or
    // absent key changes nothing.
    var suppressed = DemoSuppressedRegistrations(builder.Configuration);

    if (!suppressed.Contains("OpenAILive"))
    {
        tracon.UseOpenAILive(
            builder.Configuration.GetSection(OpenAILiveOptions.SectionName));
    }

    if (!suppressed.Contains("LiveVoice"))
    {
        tracon.UseLiveVoice(
            builder.Configuration.GetSection(VoiceLiveOptions.SectionName));
    }

    // Image generation is separately enabled by Tracon:Images. Registering
    // this keyed adapter alone does not expose generate_image or map its endpoint.
    if (!suppressed.Contains("OpenAIImages"))
    {
        tracon.UseOpenAIImages();
    }

    // OpenAI speech as NAMED speech providers, next to the default UseVoice() binds.
    // A caller selects the synthesizer with "provider": "openai":
    //
    //   POST /tracon/api/voice/speak  {"text":"Merhaba","provider":"openai"}
    //
    // The transcriber is reached through ISpeechProviderResolver.GetTranscriberAsync("openai");
    // there is no HTTP route for transcription. Every call passes the tenant's provider checks
    // first, against the provider name "openai" the chat provider uses: a tenant whose egress
    // policy does not name it gets 403, and a tenant with its own "openai" binding speaks and
    // transcribes on its own key.
    tracon.UseOpenAISpeech(options =>
    {
        options.SynthesisModel = "gpt-4o-mini-tts";
        options.TranscriptionModel = "gpt-4o-mini-transcribe";
    });

    // Knowledge base / semantic search. Tracon does NOT choose an
    // embedding model (model names change faster
    // than NuGet release cadence); the consumer registers their own provider.
    // The dimension (TraconKnowledgeOptions.Dimensions, default 1536)
    // matches "text-embedding-3-small".
    builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
        new OpenAIClient(openAi["ApiKey"])
            .GetEmbeddingClient("text-embedding-3-small")
            .AsIEmbeddingGenerator());
}
else
{
    tracon.AddModelProvider(new EchoModelProvider());
}

// A model that takes its time, for showing a step's own timeout against
// a model that has not answered yet: `Tracon:Demo:SlowModel:Seconds=20` registers the
// provider "slow" (model "slow-1"), which answers after that many seconds and stops
// when its token is cancelled. Off unless the key is set, whatever provider is on.
if (builder.Configuration.GetValue<int?>("Tracon:Demo:SlowModel:Seconds") is { } slowSeconds)
{
    tracon.AddModelProvider(new SlowModelProvider(TimeSpan.FromSeconds(slowSeconds)));
}

// Any OpenAI-COMPATIBLE endpoint. Same configuration shape, different
// sub-section: Tracon:Providers:OpenAICompatible:openrouter:*. Without an
// ApiKey the provider is never registered — the "zero surprises" rule applies
// here too.
var openRouter = builder.Configuration.GetSection($"{OpenAICompatibleProviderOptions.SectionName}:openrouter");
var openRouterEnabled = !string.IsNullOrWhiteSpace(openRouter["ApiKey"]);

if (openRouterEnabled)
{
    tracon.UseOpenAICompatible("openrouter", openRouter);
}

// Anthropic (Claude) — a first-class provider. The official `Anthropic` SDK
// carries its own IChatClient adapter, so the shape matches Tracon.OpenAI.
// Without a key, the provider is never registered.
var anthropic = builder.Configuration.GetSection(AnthropicProviderOptions.SectionName);
var anthropicEnabled = !string.IsNullOrWhiteSpace(anthropic["ApiKey"]);

if (anthropicEnabled)
{
    tracon.UseAnthropic(anthropic);
}

// Google Gemini — a first-class provider. The provider name is "google", not
// "gemini": the same package may cover Vertex AI in the future.
var google = builder.Configuration.GetSection(GoogleProviderOptions.SectionName);
var googleEnabled = !string.IsNullOrWhiteSpace(google["ApiKey"]);

if (googleEnabled)
{
    tracon.UseGoogle(google);
    tracon.UseGoogleImages();

    // Gemini speech as a NAMED speech provider, next to the default UseVoice() binds. One voice:
    //
    //   POST /tracon/api/voice/speak  {"text":"Merhaba","provider":"gemini","voiceId":"Kore"}
    //
    // answers a WAV file. The same synthesizer voices a dialogue of two voices, through
    // ISpeechProviderResolver.GetDialogueSynthesizerAsync("gemini") (the `dialogue` workflow node below
    // can name it). GET /tracon/api/voice/providers reports its dialogue limits. Every call passes the
    // tenant's provider checks against the provider name "google" the chat provider uses, and a tenant
    // with its own Google key is served with that key.
    //
    // The model decides how a dialogue names its speakers: the gemini-3.8 models take PartMetadata (the
    // default); gemini-2.5-flash-preview-tts and gemini-3.1-flash-tts-preview take TextLabels.
    tracon.UseGoogleSpeech(options =>
    {
        options.Model = "gemini-3.8-flash-tts";
        options.Voices.Add(new VoiceDescriptor { VoiceId = "Kore", Name = "Kore" });
        options.Voices.Add(new VoiceDescriptor { VoiceId = "Puck", Name = "Puck" });
        options.Voices.Add(new VoiceDescriptor { VoiceId = "Charon", Name = "Charon" });
        options.Voices.Add(new VoiceDescriptor { VoiceId = "Aoede", Name = "Aoede" });
    });
}

// Azure OpenAI — the default path in the enterprise .NET world. Opening the
// provider requires an ENDPOINT; Azure has no single global address.
//
// 🚨 On this provider, ModelBinding.Model carries the DEPLOYMENT name, not
// the model name.
//
// This sample has NO reference to `Azure.Identity`; the API-key path is
// shown instead. Managed identity is enabled by chaining a second call:
//
//   tracon.UseAzureOpenAI(azureOpenAI)
//             .UseAzureOpenAI(o => o.CredentialFactory =
//                 static () => new DefaultAzureCredential());
var azureOpenAI = builder.Configuration.GetSection(AzureOpenAIProviderOptions.SectionName);
var azureOpenAIEnabled = !string.IsNullOrWhiteSpace(azureOpenAI["Endpoint"])
    && !string.IsNullOrWhiteSpace(azureOpenAI["ApiKey"]);

if (azureOpenAIEnabled)
{
    tracon.UseAzureOpenAI(azureOpenAI);
    tracon.UseAzureOpenAIImages();
}

// Voice tools. Without a key, no tool is registered and the /api/voice/*
// endpoints return 501 — the app still runs.
//
// The generated audio is written to the `attachments` table and the tool
// returns only the attachment's ID to the model. Putting the raw audio in
// the tool result would fill the context window with base64.
var voice = builder.Configuration.GetSection(VoiceOptions.SectionName);
var voiceEnabled = !string.IsNullOrWhiteSpace(voice["ApiKey"]);

if (voiceEnabled)
{
    tracon.UseVoice(voice);

    // Real-time speech. ⚠️ CHANGES THE HOSTING MODEL:
    // /tracon/api/voice/sessions/{id}/stream opens a WebSocket and the
    // connection lives for minutes. The connection is bound to ONE server
    // instance; a multi-instance deployment needs a sticky session, and the
    // reverse proxy must allow the WebSocket upgrade.
    //
    // If this call is not made, no WebSocket endpoint opens and behavior does
    // not change. Conversation needs BOTH resolution and synthesis; both come
    // with UseVoice.
    tracon.UseVoiceConversation(
        builder.Configuration.GetSection(VoiceConversationOptions.SectionName));
}

// A NAMED speech synthesizer, next to the default one UseVoice() binds. "tone" needs
// no key: it beeps once per word and returns a WAV file, the way a host's own GPU
// text-to-speech server would answer. A caller selects it by name:
//
//   GET  /tracon/api/voice/providers
//   POST /tracon/api/voice/speak  {"text":"Merhaba","provider":"tone"}
//
// Every speech call passes the tenant's provider checks first. A tenant whose egress
// policy does not name "tone" gets 403 and the synthesizer is not called; a local
// engine is not exempt (PUT /tracon/api/tenants/default/egress).
tracon.AddSpeechSynthesizer(ToneSpeechSynthesizer.Name, static _ => new ToneSpeechSynthesizer());

// A priced TOOL. `narrate` bills what the local "tone" engine would charge for the text, the way
// the `speak` workflow node below does, and reports it from its own body. Once the call tree's budget is spent,
// the next tool call does not start. Try it with the `double-narrator` agent, whose model asks for two narrate
// calls in one turn, and a small ceiling:
//
//   Tracon__AgentGraph__MaxTotalCost=0.005
//   POST /tracon/api/agents/double-narrator/run  {"message":"<a text of about a hundred characters>"}
//
// The first call runs and passes the ceiling; the second is refused, the run ends Failed with
// run_budget_exceeded, and GET /tracon/api/runs/{id}/tools lists both calls, the second as failed.
// The tool is registered with a factory: it reads the price table at setup, because Microsoft Agent
// Framework hands a tool an empty service provider at call time.
tracon.AddTool(provider => NarrateTool.Create(TonePricing.From(provider)));

// Local model servers need no key. Each one is the same UseOpenAICompatible call as any
// other compatible endpoint, and registers only when its address is set:
//
//   Tracon:Providers:OpenAICompatible:ollama:Endpoint          http://localhost:11434/v1
//   Tracon:Providers:OpenAICompatible:ollama:DefaultModel      qwen3:1.7b
//
// "foundry-local" reads the same two keys under its own name. When no OpenAI key is set,
// the demo agents run on the first of the two that also names a DefaultModel, so the
// first run needs no model key. samples/Tracon.AppHost sets both keys for Ollama.
// The host starts even when nothing listens on the address: the provider is then unhealthy, and
// a run of an agent that uses it fails.
ModelBinding? localModel = null;

foreach (var name in (string[])["ollama", "foundry-local"])
{
    var section = builder.Configuration.GetSection($"{OpenAICompatibleProviderOptions.SectionName}:{name}");

    if (string.IsNullOrWhiteSpace(section["Endpoint"]))
    {
        continue;
    }

    tracon.UseOpenAICompatible(name, section);

    if (section["DefaultModel"] is { Length: > 0 } localModelName)
    {
        localModel ??= new ModelBinding { Provider = name, Model = localModelName };
    }
}

// Most demo agents have tools. A model the catalog marks "SupportsTools": false refuses a request with tools on
// Chat Completions, so the demo agents then use the Responses surface of the same key. The runtime does not read
// the flag; this sample does.
var openAiModel = openAi["DefaultModel"] ?? "gpt-5.4-mini";
var refusesTools = openAi.GetSection("Models").GetChildren().Any(entry =>
    string.Equals(entry["Name"], openAiModel, StringComparison.OrdinalIgnoreCase) && !entry.GetValue("SupportsTools", true));

var model = openAiEnabled
    ? new ModelBinding
    {
        Provider = refusesTools ? OpenAIProviderNames.Responses : OpenAIProviderNames.ChatCompletions,
        Model = openAiModel,
    }
    : localModel ?? new ModelBinding { Provider = "echo", Model = "echo-1" };

// Online evaluation. 🚨 This call only registers WHICH model is USED as the
// judge — by itself it SCORES nothing. The real gate is
// `Tracon:OnlineEvaluation:Enabled` AND `:SampleRate`; both are OFF
// in the committed appsettings and are only turned on at runtime through an
// environment variable.
if (openAiEnabled)
{
    tracon.AddModelRunJudge(options =>
    {
        // In a real setup, a cheap model SEPARATE from the one being measured
        // is chosen (the same model scoring its own output is biased). This
        // sample uses the same value because only one model is registered.
        options.Model = model;
        options.Criteria.Add("Does the answer address the question directly and correctly?");
        options.Criteria.Add("Was the right tool called for order questions?");
    });

    // A calibrated evaluator from Microsoft.Extensions.AI.Evaluation.Quality,
    // bound as a second judge. Tracon does not reference that package; this
    // sample adds it itself, which is what a consumer does. Every metric the
    // evaluator reports becomes its own score row named `relevance.{metric}`,
    // and the judge-name prefix is what keeps two evaluators reporting the same
    // metric from overwriting each other.
    //
    // 🚨 Each evaluator costs a model call on every sampled run.
    tracon.AddEvaluatorJudge("relevance", new RelevanceEvaluator());
}

DemoCatalogRegistration.AddDemoCatalog(tracon, model, openAiEnabled, builder);

// Shared state and reload on AG-UI, off by default: `Tracon:Demo:AGUIState=true` adds a `cart-assistant` agent whose tool
// updates the front end's state (see MapTraconAGUI below). It needs a model that calls tools, so not the echo model.
var agUiState = builder.Configuration.GetValue<bool>("Tracon:Demo:AGUIState");

if (agUiState)
{
    tracon
        .AddTool(CartTool.Create())
        .AddAgent(new AgentDefinition
        {
            Name = "cart-assistant",
            Instructions = "The document named 'state' holds the shopping cart as {\"cart\": <number of items>}. "
                + "When asked to change the cart, call set_cart with the new total, then confirm in one sentence.",
            Model = model,
            ToolNames = [CartTool.Name],
        });
}

if (!openAiEnabled)
{
    var instructionsModel = new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoInstructionsModel };

    tracon
        .AddAgent(new AgentDefinition
        {
            Name = "podcast-writer",
            DisplayName = "Podcast Writer (parameters demo)",
            Description = "Writes an episode script in the requested tone.",
            Instructions = "Write the script in a {{tone}} tone.",
            Parameters = [new AgentParameter { Name = "tone", Kind = AgentParameterKind.Text, Required = true }],
            Model = instructionsModel,
        })
        .AddAgent(new AgentDefinition
        {
            Name = "podcast-editor",
            DisplayName = "Podcast Editor (parameters demo)",
            Description = "Edits a script for a tone and a voice.",
            Instructions = "Edit for a {{tone}} tone, voice {{voice}}.",
            Parameters =
            [
                new AgentParameter { Name = "tone", Kind = AgentParameterKind.Text, DefaultValue = "plain" },
                new AgentParameter { Name = "voice", Kind = AgentParameterKind.Text, DefaultValue = "alloy" },
            ],
            Model = instructionsModel,
        })

        // The local echo model prints the instructions it received, so a run of this
        // agent shows the rule the house-style extension added.
        .AddAgent(new AgentDefinition
        {
            Name = "house-style-demo",
            DisplayName = "House Style (extension demo)",
            Description = "Answers with the house-style rule an agent extension adds.",
            Instructions = "Answer the question.",
            Model = instructionsModel,
            ExtensionNames = [HouseStyleExtension.ExtensionName, ModelCallLoggingExtension.ExtensionName],
        });
}

if (openRouterEnabled)
{
    // Same support scenario, different provider. Proof of provider expansion:
    // the agent definition points to a completely different (non-official
    // OpenAI) endpoint just by changing ModelBinding.Provider.
    tracon.AddAgent(new AgentDefinition
    {
        Name = "openrouter-support",
        DisplayName = "OpenRouter Support",
        Description = "Same support scenario, runs through OpenRouter.",
        Instructions = "You are a support assistant. Answer briefly and clearly. " +
                       "Always use a tool for order questions.",
        Model = new ModelBinding
        {
            Provider = "openrouter",
            // OpenRouter model identifiers carry a provider prefix; not
            // "gpt-5.4-mini" but "openai/gpt-5.4-mini". Measured.
            Model = openRouter["DefaultModel"] ?? "openai/gpt-5.4-mini",
            // OpenRouter's credit check treats max_tokens as a "worst case";
            // the default (65536) produces HTTP 402 on low-balance keys.
            // Measured.
            MaxOutputTokens = 512,
        },
        ToolNames = ["get_order_status", "list_recent_orders", "cancel_order"],
    });
}

if (anthropicEnabled)
{
    // Same support scenario, on Claude. The tool-call mapping difference
    // (tool_use / tool_result blocks) is verified here.
    tracon.AddAgent(new AgentDefinition
    {
        Name = "claude-support",
        DisplayName = "Claude Support",
        Description = "Same support scenario, runs through Anthropic Claude.",
        Instructions = "You are a support assistant. Answer briefly and clearly. " +
                       "Always use a tool for order questions.",
        Model = new ModelBinding
        {
            Provider = AnthropicProviderNames.Anthropic,
            Model = anthropic["DefaultModel"] ?? "claude-haiku-4-5-20251001",

            // 🚨 max_tokens is REQUIRED in the Anthropic Messages API. If left
            // empty, AnthropicProviderOptions.DefaultMaxOutputTokens is used.
            MaxOutputTokens = 1024,
        },
        ToolNames = ["get_order_status", "list_recent_orders", "cancel_order"],
    });

    // An end-to-end proof of provider-specific settings (ProviderSettings):
    // extended thinking turned on. Temperature, TopP and TopK are not set: the
    // Anthropic SDK has no request field for them, so Tracon refuses them.
    tracon.AddAgent(new AgentDefinition
    {
        Name = "claude-thinking",
        DisplayName = "Claude Thinking",
        Description = "Extended thinking turned on; configured through ProviderSettings.",
        Instructions = "Think step by step, then give a short conclusion.",
        Model = new ModelBinding
        {
            Provider = AnthropicProviderNames.Anthropic,
            Model = anthropic["DefaultModel"] ?? "claude-haiku-4-5-20251001",
            MaxOutputTokens = 4096,
            ProviderSettings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                [AnthropicProviderNames.ThinkingBudgetTokensSetting] = JsonSerializer.SerializeToElement(2048),
            },
        },
    });
}

if (googleEnabled)
{
    // Same support scenario, on Gemini. The tool-call mapping difference
    // (functionCall / functionResponse parts) is verified here.
    tracon.AddAgent(new AgentDefinition
    {
        Name = "gemini-support",
        DisplayName = "Gemini Support",
        Description = "Same support scenario, runs through Google Gemini.",
        Instructions = "You are a support assistant. Answer briefly and clearly. " +
                       "Always use a tool for order questions.",
        Model = new ModelBinding
        {
            Provider = GoogleProviderNames.Google,
            Model = google["DefaultModel"] ?? "gemini-3.6-flash",
            MaxOutputTokens = 2048,
        },
        ToolNames = ["get_order_status", "list_recent_orders", "cancel_order"],
    });

    // Safety thresholds set to the STRICTEST level. This agent demonstrates
    // that a response filtered down to empty is recorded as a
    // "content_filtered" error.
    tracon.AddAgent(new AgentDefinition
    {
        Name = "gemini-strict-filter",
        DisplayName = "Gemini Strict Filter",
        Description = "All safety thresholds set to the strictest level; demonstrates filter behavior.",
        Instructions = "Answer the user's request.",
        Model = new ModelBinding
        {
            Provider = GoogleProviderNames.Google,
            Model = google["DefaultModel"] ?? "gemini-3.6-flash",
            MaxOutputTokens = 1024,
            ProviderSettings = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                [GoogleProviderNames.SafetyHarassmentSetting] = JsonSerializer.SerializeToElement("BLOCK_LOW_AND_ABOVE"),
                [GoogleProviderNames.SafetyHateSpeechSetting] = JsonSerializer.SerializeToElement("BLOCK_LOW_AND_ABOVE"),
                [GoogleProviderNames.SafetyDangerousContentSetting] = JsonSerializer.SerializeToElement("BLOCK_LOW_AND_ABOVE"),
                [GoogleProviderNames.SafetySexuallyExplicitSetting] = JsonSerializer.SerializeToElement("BLOCK_LOW_AND_ABOVE"),
            },
        },
    });
}

if (azureOpenAIEnabled)
{
    // Same support scenario, on Azure OpenAI.
    //
    // 🚨 The model field carries the DEPLOYMENT name. The value below must
    // match the deployment name defined in your Azure resource; if a model
    // name (e.g. "gpt-5.4-mini") is used instead, the request returns HTTP 404.
    tracon.AddAgent(new AgentDefinition
    {
        Name = "azure-support",
        DisplayName = "Azure Support",
        Description = "Same support scenario, runs through an Azure OpenAI deployment.",
        Instructions = "You are a support assistant. Answer briefly and clearly. " +
                       "Always use a tool for order questions.",
        Model = new ModelBinding
        {
            Provider = AzureOpenAIProviderNames.AzureOpenAI,
            Model = azureOpenAI["DefaultDeployment"] ?? "production-gpt",
            MaxOutputTokens = 1024,
        },
        ToolNames = ["get_order_status", "list_recent_orders", "cancel_order"],
    });
}

// Voice assistant. The agent is only defined if voice tools are REGISTERED:
// a definition pointing to a nonexistent tool does not compile, and the
// application fails at startup.
if (voiceEnabled && openAiEnabled)
{
    tracon.AddAgent(new AgentDefinition
    {
        Name = "voice-assistant",
        DisplayName = "Voice Assistant",
        Description = "Speaks its answer on request; transcribes an attached voice recording.",
        Instructions = "You are a support assistant. Answer briefly. " +
                       "If the user asks you to speak, call the `speak` tool. " +
                       "If asked which voices are available, call the `list_voices` tool.",
        Model = new ModelBinding
        {
            Provider = model.Provider,
            Model = model.Model,
            MaxOutputTokens = 1024,
        },
        ToolNames = ["speak", "transcribe", "list_voices", "get_order_status"],
    });
}

// Knowledge base assistant. `EnableVectorSearch` only works when an
// IVectorSearchStore (UsePostgreSql() with EnableKnowledge, or
// UseVectorDataKnowledgeStore() below) AND an IEmbeddingGenerator are both
// registered; if either is missing, the build stops with an explicit error. Document upload is an ADMIN operation
// (POST /tracon/api/knowledge/{collection}/documents), not something the
// agent does itself6.
if (openAiEnabled)
{
    tracon.AddAgent(new AgentDefinition
    {
        Name = "knowledge-assistant",
        DisplayName = "Knowledge Assistant",
        Description = "Answers questions using semantic search over the company knowledge base.",
        Instructions = "You are a company knowledge assistant. Before answering a question, " +
                       "always use the search_knowledge tool; base your answer only on the " +
                       "information the tool returns.",
        Model = model,
        Memory = new MemorySettings { EnableVectorSearch = true, VectorCollection = "knowledge-base" },
    });
}

// Session workspace. The agent lists, reads, searches, writes, edits and deletes files in a private
// area that belongs to ONE session: another session does not see them, they are not the agent's file memory,
// and they are deleted with the session (DELETE /api/sessions/{id}, an erasure of the data subject, or the
// retention period). A tool that changes a file always waits for a person to approve it; reading is allowed
// here without asking. The size limits are in Tracon:Workspace. A run with no session has no workspace.
if (openAiEnabled)
{
    tracon.AddAgent(new AgentDefinition
    {
        Name = "workspace-drafter",
        DisplayName = "Workspace Drafter",
        Description = "Drafts and edits files in a private workspace that belongs to the session.",
        Instructions = "You are a drafting assistant. Keep drafts and notes in files of your workspace, " +
                       "and read a file back before you change it. Answer briefly.",
        Model = model,
        Workspace = new WorkspaceSettings { Enabled = true, DisableReadApproval = true },
    });
}

// Conversation memory. The agent finds what the SAME user said to it in earlier sessions. The
// records live in a vector store this host registers: here the PgVector connector over the same
// PostgreSQL database, embedding with the embedding generator registered above (the store embeds; Tracon
// does not see that call). Scope is tenant + agent + user: the demonstration identity (X-Demo-User)
// decides who "the same user" is. A run with no user, or no session, remembers nothing.
if (openAiEnabled && builder.Configuration["Tracon:PostgreSql:ConnectionString"] is { Length: > 0 } memoryConnection)
{
    tracon.UseConversationMemory(options => options.VectorDimensions = 1536);

    // The knowledge base in the same vector store instead of the PostgreSQL knowledge tables. Off by default:
    // Tracon:Demo:VectorDataKnowledge=true turns it on. It wins over the store of UsePostgreSql(), so
    // search_knowledge and /api/knowledge/* then read and write the collection tracon_knowledge.
    if (builder.Configuration.GetValue<bool>("Tracon:Demo:VectorDataKnowledge"))
    {
        tracon.UseVectorDataKnowledgeStore();
    }

    builder.Services.AddSingleton<VectorStore>(provider => new PostgresVectorStore(
        memoryConnection,
        new PostgresVectorStoreOptions
        {
            Schema = builder.Configuration["Tracon:PostgreSql:SchemaName"],
            EmbeddingGenerator = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
        }));

    tracon.AddAgent(new AgentDefinition
    {
        Name = "memory-assistant",
        DisplayName = "Memory Assistant",
        Description = "Remembers what the same user told it in earlier sessions.",
        Instructions = "You are a personal assistant. Answer briefly. When a message under Memories answers the question, use it.",
        Model = model,
        Memory = new MemorySettings { EnableConversationMemory = true },
    });
}

// Hosted tools: a web search and a code interpreter the model PROVIDER
// runs inside the model call. They are code, as every tool is: a definition
// selects them by name in ToolNames, and an agent that does not is not offered
// them. Tracon puts no timeout, approval or permission in front of a hosted
// tool, and the provider bills each call: the price comes from
// Tracon:Pricing:HostedTools:{provider}:{kind}:PerCall (sample figures in
// appsettings.json), so a call reaches the run's cost, the budget, the quota
// and the run.completed webhook.
//
// Whether a provider runs a kind depends on its API surface. "openai" (Chat
// Completions) runs none of them and "openai-responses" runs all of them;
// POST /tracon/api/agents/validate says which agent asks a surface for a tool it
// would drop.
//
// The tool search keeps the function definitions of an agent out of the model
// request and loads the ones the model searches for. It needs a model that
// supports it (gpt-5.4 or later on the Responses API). No agent of this sample
// selects it; add "tool_search" to the tools of an agent with many tools.
tracon
    .AddHostedTool("web_search", HostedToolKind.WebSearch, static _ => new HostedWebSearchTool(), "Searches the web.")
    .AddHostedTool(
        "code_interpreter",
        HostedToolKind.CodeInterpreter,
        static _ => new HostedCodeInterpreterTool(),
        "Runs code in the model provider's sandbox.")
    // MEAI001: HostedToolSearchTool is marked "for evaluation purposes only".
#pragma warning disable MEAI001
    .AddHostedTool(
        "tool_search",
        HostedToolKind.ToolSearch,
        static _ => new HostedToolSearchTool(),
        "Loads tool definitions when the model searches for them.");
#pragma warning restore MEAI001

if (openAiEnabled)
{
    tracon.AddAgent(new AgentDefinition
    {
        Name = "hosted-openai",
        DisplayName = "Hosted tools (OpenAI)",
        Description = "A web search and a code interpreter the OpenAI Responses API runs.",
        Instructions = "Answer briefly. Use the web search for anything recent and the code interpreter for arithmetic.",
        Model = new ModelBinding
        {
            Provider = OpenAIProviderNames.Responses,
            Model = openAi["DefaultModel"] ?? "gpt-5.4-mini",
            MaxOutputTokens = 1024,
        },
        ToolNames = ["web_search", "code_interpreter"],
    });
}

if (anthropicEnabled)
{
    tracon.AddAgent(new AgentDefinition
    {
        Name = "hosted-claude",
        DisplayName = "Hosted tools (Claude)",
        Description = "A web search and a code interpreter Anthropic runs.",
        Instructions = "Answer briefly. Use the web search for anything recent and the code interpreter for arithmetic.",
        Model = new ModelBinding
        {
            Provider = AnthropicProviderNames.Anthropic,
            Model = anthropic["DefaultModel"] ?? "claude-haiku-4-5-20251001",
            MaxOutputTokens = 1024,
        },
        ToolNames = ["web_search", "code_interpreter"],
    });
}

if (googleEnabled)
{
    tracon.AddAgent(new AgentDefinition
    {
        Name = "hosted-gemini",
        DisplayName = "Hosted tools (Gemini)",
        Description = "A web search and a code interpreter Google runs. No price is configured for Google, so its calls are listed and not added to the cost.",
        Instructions = "Answer briefly. Use the web search for anything recent and the code interpreter for arithmetic.",
        Model = new ModelBinding
        {
            Provider = GoogleProviderNames.Google,
            Model = google["DefaultModel"] ?? "gemini-3.6-flash",
            MaxOutputTokens = 1024,
        },
        ToolNames = ["web_search", "code_interpreter"],
    });
}

// Persistence is optional. Without a connection string, the app runs with
// in-memory stores; nothing breaks, data simply ends with the process.
//
// 🚨 TWO PROVIDERS ARE NEVER REGISTERED AT THE SAME TIME. If both are
// registered, the last call wins, and which database the data goes to
// depends on call order; Tracon logs this as a startup warning.
// The sample therefore deliberately chooses a single provider.
var postgreSql = builder.Configuration.GetSection(TraconPostgreSqlOptions.SectionName);
var sqlServer = builder.Configuration.GetSection(TraconSqlServerOptions.SectionName);
var sqlite = builder.Configuration.GetSection(TraconSqliteOptions.SectionName);

// The active provider and persistence status are now read from
// GET /tracon/api/diagnostics; the sample does not keep a separate flag.
if (!string.IsNullOrWhiteSpace(sqlServer["ConnectionString"]))
{
    tracon.UseSqlServer(sqlServer);
}
else if (!string.IsNullOrWhiteSpace(postgreSql["ConnectionString"]))
{
    tracon.UsePostgreSql(postgreSql);
}
else if (!string.IsNullOrWhiteSpace(sqlite["ConnectionString"]))
{
    tracon.UseSqlite(sqlite);
}

// Data retention and archiving. If IArchiveSink is NOT registered, a policy
// with archive=true deletes no rows (no cloud SDK dependency is taken).
// This sample is a template that writes to the file system; in a real setup,
// derive your own S3/Blob sink from this. It is only registered if a root
// path is explicitly given in configuration.
var archivePath = builder.Configuration["Tracon:Retention:ArchivePath"];

if (!string.IsNullOrWhiteSpace(archivePath))
{
    builder.Services.AddSingleton<IArchiveSink>(new FileSystemArchiveSink(archivePath));
}

// Multi-tenancy is optional and OFF BY DEFAULT. When turned on, the tenant is
// resolved from a claim first, and only from a header if explicitly allowed.
// A header can be spoofed; the setup below is for the sample only and stays
// inactive unless explicitly turned on in configuration.
// 🚨 The branch runs when the key is PRESENT, not only when it is true. The
// false case is its own documented behavior — UseTenancy(Enabled = false) is
// still a single-tenant deployment, and the production profile must still
// count it as one — and that cannot be observed if the call is skipped
// whenever the value is false (the reasoning).
if (builder.Configuration["Tracon:Tenancy:Enabled"] is { Length: > 0 })
{
    tracon.UseTenancy(options =>
    {
        options.Enabled = builder.Configuration.GetValue<bool>("Tracon:Tenancy:Enabled");
        options.ClaimType = builder.Configuration["Tracon:Tenancy:ClaimType"];
        options.AllowHeaderResolution =
            builder.Configuration.GetValue<bool>("Tracon:Tenancy:AllowHeaderResolution");

        // 🚨 The option existed but this sample never bound it, so the
        // allow-list could not be exercised at all here: every tenant name
        // was accepted and the "a name outside the list does not fall back to
        // the default tenant" rule had nothing to refuse. Comma-separated;
        // an empty or absent key keeps the option empty, which means
        // "no allow-list" and is the previous behavior exactly.
        foreach (var name in (builder.Configuration["Tracon:Tenancy:AllowedTenants"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            options.AllowedTenants.Add(name);
        }
    });
}

// Production profile. The gate refuses to start a host whose
// permissive decisions have not been looked at. It is OFF here because this is
// a sample — turning it on unconditionally would stop `dotnet run` for anyone
// exploring the repository.
//
// 🚨 A demonstration flag rather than a hand-edit, for the same reason as
// Tracon:Demo:RunAuthorization:Mode: a line that has to be added and
// removed again is not a mechanism. `Tracon:Demo:ProductionProfile:Accept`
// takes the comma-separated risk names to accept, so the "an accept covers
// only the risk it names" behavior can be shown without editing this file.
if (builder.Configuration.GetValue<bool>("Tracon:Demo:ProductionProfile:Enabled"))
{
    var accepted = (builder.Configuration["Tracon:Demo:ProductionProfile:Accept"] ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    tracon.RequireProductionProfile(profile =>
    {
        foreach (var name in accepted)
        {
            // An unknown name stops the host rather than being ignored: a typo
            // that silently accepted nothing would make the gate look stricter
            // than it is, and a typo that silently accepted everything would
            // make it look weaker. Neither failure is visible in the output.
            if (!Enum.TryParse<TraconProductionRisk>(name, ignoreCase: true, out var risk))
            {
                throw new InvalidOperationException(
                    $"'Tracon:Demo:ProductionProfile:Accept' names '{name}', which is not a "
                    + $"TraconProductionRisk. Known values: {string.Join(", ", Enum.GetNames<TraconProductionRisk>())}.");
            }

            profile.Accept(risk);
        }
    });
}

// Tool approval POLICY (code) versus approval RULES (data). The policy is
// consulted first and its Required/NotRequired answers override the stored
// rules; a policy that answers Undecided leaves the rules in charge. 🚨 The
// sample registers none by default, so the precedence — code beats data — is
// not observable here. Same reasoning as the other demo hooks.
//
// Format: comma-separated `tool=Decision`, for example
// `refund_order=Required`. An unknown tool name is fine (the policy simply
// never fires); an unknown DECISION stops the host, because a misspelling
// that silently became Undecided would make a precedence test pass against
// the data rule it was supposed to override.
foreach (var entry in (builder.Configuration["Tracon:Demo:ToolApprovalPolicy"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
{
    var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);

    if (parts.Length != 2 || !Enum.TryParse<ToolApprovalPolicyDecision>(parts[1], ignoreCase: true, out var decision))
    {
        throw new InvalidOperationException(
            $"'Tracon:Demo:ToolApprovalPolicy' entry '{entry}' is not `tool=Decision`. Known decisions: "
            + string.Join(", ", Enum.GetNames<ToolApprovalPolicyDecision>()));
    }

    tracon.AddToolApprovalPolicy(parts[0], _ => decision);
}

// The pattern content guard, registered separately from the chain above so it
// can be left out. 🚨 Emptying its rule set is NOT the same as not registering
// it, and that difference is exactly what the production profile measures: the
// UninspectedContent check asks whether an IContentGuard is REGISTERED, not
// whether an options flag is set. Leaving it out is the only way to see that
// check report, so it is a setting rather than a hand-edit.
if (!DemoSuppressedRegistrations(builder.Configuration).Contains("ContentGuard"))
{
    tracon.AddPatternContentGuard(options =>
    {
        options.MaskedPii = PiiPatterns.CreditCard | PiiPatterns.Email | PiiPatterns.ProviderApiKey;
        options.DeniedTerms.Add("confidential-project");
    });
}

// Azure AI Content Safety, on only when the host names a resource: nothing is registered without an endpoint. Put the
// key in user-secrets or an environment variable, never in appsettings.json.
if (!string.IsNullOrWhiteSpace(builder.Configuration[$"{AzureContentSafetyOptions.SectionName}:Endpoint"]))
{
    tracon.AddAzureContentSafetyGuard();
}

// Health checks and diagnostics. Connects to the standard .NET health check
// system; this replaces the old hand-written /health body — the same
// information (persistence, provider status) is now collected in one place
// by TraconDiagnosticsCollector.
builder.Services.AddHealthChecks().AddTraconHealthChecks();

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

// Three states: Healthy / Degraded / Unhealthy. For a detailed summary:
// GET /tracon/api/diagnostics (Admin, turned on below with EnableDiagnosticsEndpoint).
app.MapHealthChecks("/health");

// wwwroot/live-test.html: the smallest page that proves the provider-hosted live
// voice path end to end — getUserMedia, one RTCPeerConnection, one fetch. It is a
// SAMPLE asset and is not packaged; the Tracon.UI panel is a separate concern.
app.UseStaticFiles();

app.MapOpenApi();

// Swagger UI: renders the document MapOpenApi() serves at /openapi/v1.json.
// A browsable reference for this sample's HTTP surface; no Tracon package
// depends on this — a consumer picks their own OpenAPI viewer.
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/openapi/v1.json", "Tracon API v1");
    options.RoutePrefix = "swagger";
});

// The single entry point. The management API (/tracon/api/*), the
// OpenAI-compatible run endpoints (/tracon/v1/*), and the embedded UI
// (/tracon) are all wired up by this one call.
//
// Access is restricted to loopback by default. In production, an
// authorization policy is attached:
//     options.RequireAuthorization("TraconAdmin");
//
// The bearer token is read only from secrets; it is NEVER written to
// appsettings.json:
//     dotnet user-secrets set "Tracon:Ui:AuthToken" "..."
app.MapTracon("/tracon", options =>
{
    if (builder.Configuration["Tracon:Ui:AuthToken"] is { Length: > 0 } token)
    {
        options.AuthToken = token;
    }

    // 🚨 The Tracon:Ui:AllowRemoteAccess key in appsettings.json was
    // previously NEVER wired up here — the value had no effect even though it
    // was present (a documentation/schema inconsistency only; not a security
    // hole, since the default was already the safe 'false').
    if (builder.Configuration.GetValue<bool?>("Tracon:Ui:AllowRemoteAccess") is { } allowRemoteAccess)
    {
        options.AllowRemoteAccess = allowRemoteAccess;
    }

    // 🚨 A shipped option whose OFF position this sample could never SHOW.
    // MapOpenAIConversations is decided here, at MapTracon time, so the only
    // way to reach its false branch was a temporary edit of this file — the
    // exact thing the project refuses. The key binds the REAL option; it adds no
    // behavior of its own, and its absence leaves the shipped default (true).
    if (builder.Configuration.GetValue<bool?>("Tracon:Demo:MapOpenAIConversations") is { } mapConversations)
    {
        options.MapOpenAIConversations = mapConversations;
    }

    // The same reason, for the Chat Completions tuning fields: the option is decided at MapTracon time, and the
    // key binds the real option so both positions can be shown without editing this file.
    if (builder.Configuration.GetValue<bool?>("Tracon:Demo:IgnoreChatCompletionsTuningSettings") is { } ignoreTuning)
    {
        options.IgnoreChatCompletionsTuningSettings = ignoreTuning;
    }

    // Cross-tenant access for platform operators: off unless the key says ReadOnly or ReadWrite. It only has an
    // effect together with Tracon:Tenancy:Enabled, because a single-tenant installation has no other tenant.
    if (builder.Configuration.GetValue<CrossTenantAccessMode?>("Tracon:Demo:CrossTenantAccess") is { } crossTenantAccess)
    {
        options.CrossTenantAccess = crossTenantAccess;
    }

    // The client ID metadata document of MCP servers: off unless the key says so. An authorization server reads
    // it without a credential, and only an HTTPS Tracon:Mcp:OAuthCallbackBaseUri produces one.
    if (builder.Configuration.GetValue<bool?>("Tracon:Demo:MapMcpOAuthClientMetadata") is { } mapClientMetadata)
    {
        options.MapMcpOAuthClientMetadata = mapClientMetadata;
    }

    // CORS: empty by default. Enables the embeddable chat
    // widget to be hosted on a different origin than this API.
    foreach (string origin in builder.Configuration.GetSection("Tracon:Ui:AllowedOrigins").Get<string[]>() ?? [])
    {
        options.AllowedOrigins.Add(origin);
    }

    // The diagnostics endpoint is OFF by default (a surface that reveals
    // information is turned on explicitly). It is turned on here for
    // demonstration; even without the Admin role registered, it still goes
    // through the three-layer guard (loopback + bearer token).
    options.EnableDiagnosticsEndpoint = true;

    // 🚨 The gate that keeps the demo honest: when the role names are meant to
    // be active, a missing registration must FAIL AT STARTUP instead of
    // silently turning every RequireRole(...) into a no-op. If someone later
    // removes the AddPolicy calls above, this application no longer starts.
    // 🚨 Normally tied to the demo roles: when the names are meant to be
    // active, a missing registration must fail at startup. The override exists
    // because the OPPOSITE combination — the gate on with NO policy registered
    // — is its own documented behavior and cannot be reached otherwise
    // (turning the demo roles on registers the policies, which satisfies it).
    options.RequireRolePolicies =
        builder.Configuration.GetValue<bool?>("Tracon:Demo:RequireRolePolicies") ?? demoRolesEnabled;
});

// MCP/A2A external surfaces. They inherit the SAME access protection as
// MapTracon (loopback + bearer token + authorization policy); calling
// them AFTER it is required.
app.MapTraconMcpServer();
app.MapTraconA2A();

// The AG-UI endpoint: POST /tracon/agui/{agent}. A front end that speaks the AG-UI protocol (CopilotKit and others)
// runs a Tracon agent through it. Same protection, same run record, same approval audit as the management API's run
// endpoint. `support` is the agent to try: it carries the client-side tool read_shopping_cart (the front end runs it) and
// cancel_order (waits for approval, which arrives as an AG-UI interrupt). Like the two above it needs MapTracon first.
// With Tracon:Demo:AGUIState the request's `state` reaches the model for its turn, set_cart's result comes back as
// STATE_SNAPSHOT, and a request with no new input returns the thread's messages as MESSAGES_SNAPSHOT.
app.MapTraconAGUI(TraconAGUIEndpointRouteBuilderExtensions.DefaultPattern, options =>
{
    if (agUiState)
    {
        options.AcceptState = true;
        options.StateSnapshotTools.Add(CartTool.Name);
        options.SendMessagesSnapshot = true;
    }
});

// A second pattern for the same endpoint, to see the two answer side by side and the same pattern refused at start.
// Off by default, like the other demo hooks; the value is the pattern, for example `/chat/agui`.
if (builder.Configuration["Tracon:Demo:AGUIExtraPattern"] is { Length: > 0 } extraAgUiPattern)
{
    app.MapTraconAGUI(extraAgUiPattern);
}

// A STEP RUN: work this application does without a model, recorded as a run of its own. The step voices a sentence with the
// local "tone" engine through the measured speech service, so the run keeps the billed characters as its non-token item:
//
//   POST /demo/steps/narration?text=Welcome%20to%20the%20show
//   GET  /tracon/api/runs/{runId}          "kind": "Step", "nonTokenCost"
//   GET  /tracon/api/runs/{runId}/usage    the characters the engine billed
//
// This endpoint is the application's own and Tracon does not protect it; a real host puts its own authorization on it.
app.MapPost("/demo/steps/narration", static async (
    ITraconStepRunner steps,
    ISpeechSynthesisService speech,
    string? text,
    CancellationToken cancellationToken) =>
{
    var sentence = string.IsNullOrWhiteSpace(text) ? "Welcome to the show." : text;

    if (sentence.Length > 500)
    {
        return Results.BadRequest("'text' takes at most 500 characters.");
    }

    var runId = Guid.CreateVersion7();

    var audioBytes = await steps.RunAsync(
        new TraconStepOptions { Name = "narration-step", RunId = runId },
        async stepToken =>
        {
            var spoken = await speech.SynthesizeAsync(
                new SpeechRequest { Text = sentence }, ToneSpeechSynthesizer.Name, stepToken);

            return spoken.Audio.Data.Length;
        },
        cancellationToken);

    return Results.Ok(new { runId, audioBytes });
});

app.Run();

// The graph of the two approval workflows registered earlier. The workflow name is passed in:
// it is part of each participant agent's identity (GetWorkflowAgent).
static string[] DemoExposedAgents(IConfiguration configuration, string surface)
{
    var configured = configuration[$"Tracon:Demo:ExposedAgents:{surface}"];

    return string.IsNullOrWhiteSpace(configured)
        ? ["summarizer"]
        : configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// The registration calls the sample skips, from
/// <c>Tracon:Demo:SuppressRegistrations</c>.
/// </summary>
/// <param name="configuration">The application configuration.</param>
/// <returns>The suppressed names; empty when the key is absent.</returns>
/// <remarks>
/// 🚨 Demonstration only. Known names: <c>OpenAILive</c>, <c>LiveVoice</c>,
/// <c>OpenAIImages</c>. An unknown name stops the host rather than being
/// ignored — a typo that suppressed nothing would make a case measuring the
/// "missing registration" answer pass against the registration that is still
/// there.
/// </remarks>
static HashSet<string> DemoSuppressedRegistrations(IConfiguration configuration)
{
    string[] known = ["OpenAILive", "LiveVoice", "OpenAIImages", "ContentGuard"];

    var configured = (configuration["Tracon:Demo:SuppressRegistrations"] ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var name in configured)
    {
        if (!known.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"'Tracon:Demo:SuppressRegistrations' names '{name}', which is not a known "
                + $"registration. Known values: {string.Join(", ", known)}.");
        }

        result.Add(name);
    }

    return result;
}
