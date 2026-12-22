# Tracon.Core

The Tracon runtime: the agent catalog, the definition compiler, the tool
registry, and run recording.

This package runs on its own. Without any further configuration every store is an
in-memory implementation, so a first agent works with no database, no HTTP layer, and
no UI — add those when you need them.

```bash
dotnet add package Tracon.Core --prerelease
```

```csharp
builder.AddTracon()          // reads the "Tracon" configuration section
       .AddTool(GetOrderStatus)
       .UseOpenAI(apiKey);       // Tracon.OpenAI
```

Everything is registered with `TryAdd`. Register your own implementation of a seam
**before** this call and yours wins — Tracon never overwrites a consumer's
registration. Add `.RequireCustomBinding<T>()` for a seam the deployment must not run
without: the host does not start while Tracon's built-in default is what resolves.

Keep every Tracon package on the same version. Each package depends on its Tracon
siblings at exactly its own version, and a host whose loaded Tracon package
assemblies come from more than one release stops before any hosted service starts,
with an error that lists each assembly and version. `Tracon.Client` is not compared: it
talks to a server over HTTP. There is no setting that turns this check off, and a
process that never starts a host does not run it.

Security-sensitive settings come up permissive for the same "no surprises" reason.
Add `.RequireProductionProfile()` when that is the wrong default: it changes no
setting, and refuses to start while any of its production decisions is still on its
permissive default and the risk has not been accepted by name. The list of decisions
and how to answer each one is in
[Make a production decision required](https://tracon.dev/guides/embedding/#make-a-production-decision-required).

## What it does

An **agent definition** is data: a name, a model binding, a system prompt, and the
names of the tools, skills, and callable agents it may use. The compiler turns that
data into a Microsoft Agent Framework `AIAgent`.

| Stage | Responsibility |
|---|---|
| Agent sources | Load definitions from code or a database |
| `IAgentCatalog` | Resolve the named definition |
| `AgentDefinitionCompiler` | Validate and compile it into an `AIAgent` |
| `RunRecordingAgent` | Record the run around the compiled agent |
| `IRunStore` | Persist the run and its event stream |

`IAgentCatalog.ResolveAsync` is the entry point. What it hands back is already
wrapped in the run recording decorator, so **every** run is written to `IRunStore`
whether it came from the HTTP API, the UI, or your own code. There is no path that
runs an agent without recording it.

## MAF types are not wrapped

`AIAgent`, `AgentSession`, `ChatMessage`, and `AIFunction` are used directly and
appear in the public API as themselves. Tracon is a control plane over the
Microsoft Agent Framework, not an abstraction layer on top of it — anything you know
how to do with MAF keeps working, and MAF's own extension points stay reachable.

## Tools are defined in code only

```csharp
[Description("Returns the status of an order.")]
static string GetOrderStatus([Description("Order number")] string orderId)
    => orders.Find(orderId).Status;
```

`AddTool` registers a method; the parameter schema is generated from its signature.
An agent created from the UI or the HTTP API can *select* from these tools, but tool
**code** can never be written through them. That is a security boundary, and it is
not configurable.

A web search, a code interpreter, a file search or a tool search that the *model provider* runs is a hosted tool.
`AddHostedTool(name, HostedToolKind.WebSearch, _ => new HostedWebSearchTool())` registers it in code, and a
definition selects it by name in `ToolNames`. The provider runs it inside the model call, so no approval,
permission or timeout applies. A provider's API surface decides which kinds run. Each call is priced
with `Tracon:Pricing:HostedTools:{provider}:{kind}:PerCall`; a tool search has no call record and no price. See
[Hosted tools](https://tracon.dev/guides/hosted-tools/).

> A tool receives an **empty** service provider from MAF, so it cannot resolve a
> dependency at call time. Take dependencies at registration instead — register a
> factory, or close over the instance you need. When a dependency must be fresh for
> every call (a repository, a `DbContext`), register the tool with `AddScopedTool`, or
> mark an instance method with `[TraconTool]`: the class takes the dependency in its
> constructor and each call builds it from a scope of its own.

## Definitions are validated before they are stored

Compiling a definition checks that its model, tools, skills, extensions, and callable
agents all exist and that the call graph has no cycles. The same check runs on the save
path, so a definition that could not run is rejected at write time rather than at the
first run.

## Agent extensions reach Microsoft Agent Framework options

A Microsoft Agent Framework option that Tracon does not model, or an `AIContextProvider`
of your own, reaches a compiled agent through an extension. Code registers it with
`AddAgentExtension`, and a definition selects it by name in `ExtensionNames`:

```csharp
builder.AddTracon()
       .AddAgentExtension(
           "house-policy",
           context =>
           {
               if (context.ChatAgentOptions is { } options)
               {
                   options.AIContextProviders = [.. options.AIContextProviders ?? [], new HousePolicyProvider()];
               }
           });
```

The agent still goes through the compiler, so it keeps the model rings, the tenant's own
provider key, the egress policy, and cost. An extension cannot change an option the
definition or a tenant and security decision owns, such as the tool chain or the chat
history provider; the compilation fails and names the extension and the option.

A tool that an extension brings into the run (from a context provider, a chat client ring or
a wrapper) goes through the same tool chain as a tool registered in code: the run budget, the
tenant's tool policy, your authorization handler, argument validation, the timeout, approval,
output trimming and the call record. Declare what a tool does with `DescribeTool`; a tool you do
not describe counts as an external effect with no approval of its own:

```csharp
context.DescribeTool(
    "cancel_order",
    new ExtensionToolOptions { Effect = ToolEffect.Destructive, RequiresApproval = true });
```

An extension can also put a chat client into the model pipeline with
`context.UseChatClient`. In `ChatClientSlot.ModelCall` it sits inside the tool-call loop and
sees every model call; in `ChatClientSlot.Turn` it sees one call for each agent turn. The
content guard, the run budget, and the `chat` span stay below it, and the circuit breaker
and the fallback chain stay above it. A fallback model gets the same ring:

```csharp
builder.AddTracon()
       .AddAgentExtension(
           "model-call-log",
           context => context.UseChatClient(
               ChatClientSlot.ModelCall,
               inner => new ModelCallLogChatClient(inner)));
```

## Optional image generation

An image provider package can register the code-defined `generate_image` tool. The
feature is disabled until `TraconImageOptions.Enabled` is true and the selected
provider and image model are set. The tool returns attachment ids, not image bytes,
and records image or token usage in the normal tool invocation row.

```csharp
builder.AddTracon()
       .UseOpenAI(apiKey)
       .UseOpenAIImages(provider => provider.Model = "gpt-image-2.5-flare")
       .ConfigureImages(images => images.Enabled = true);
```

`UseOpenAIImages`, `UseAzureOpenAIImages`, and `UseGoogleImages` use keyed
generators, and each keeps its own model and settings in
`TraconImageOptions.Providers`. With one provider registered it is the default; with
more than one, name the default with `TraconImageOptions.Provider`. An unkeyed consumer
`IImageGenerator` remains the fallback for a custom provider. Configure image pricing
under `Tracon:Pricing:Images`; a missing price always records a `null` cost.

## Steps your own code runs

A job without a model call (draw a cover, voice a script) can be a run too.
`ITraconStepRunner` opens a run of kind `Step` around your code, and
`IImageGenerationService` and `ISpeechSynthesisService` call the providers under the
tenant's rules and record what each call spent on that run.

```csharp
await steps.RunAsync(
    new TraconStepOptions { Name = "cover" },
    async stepToken => await images.GenerateAsync(
        new TraconImageRequest { Prompt = "A lighthouse at dawn" }, stepToken),
    cancellationToken);
```

## Knowledge in a `VectorData` store

The knowledge base (`search_knowledge`, `/api/knowledge/*`) needs a vector search store.
PostgreSQL brings one; `UseVectorDataKnowledgeStore()` uses the
`Microsoft.Extensions.VectorData.VectorStore` the host registers instead, such as a
`CommunityToolkit.VectorData.*` connector:

```csharp
builder.Services.AddSingleton<VectorStore>(new PostgresVectorStore(connectionString));
builder.AddTracon()
       .UseVectorDataKnowledgeStore();
```

Every call filters by tenant and collection, and every record read back is checked again, so
a connector that drops the filter fails the call instead of showing another tenant's text. See
[Knowledge](https://tracon.dev/guides/knowledge/#keep-the-knowledge-base-in-a-vectordata-store)
for the schema, the limits and the connectors measured.

## In-memory by default, durable when configured

| Registered | Runs survive a restart | Good for |
|---|---|---|
| nothing | no | tests, a first look, single-process tools |
| `UsePostgreSql` / `UseSqlServer` / `UseSqlite` | yes | anything that has to be looked at later |

The seams are the same either way (`Tracon.Abstractions`), so moving from one to
the other is a registration change, not a code change.

## What is not in here

The HTTP API (`Tracon.AspNetCore`), the management UI (`Tracon.UI`), model
providers (`Tracon.OpenAI`, `.Anthropic`, `.Google`, `.Azure`), workflows
(`Tracon.Workflows`), and MCP (`Tracon.Mcp`) are separate packages. Install
`Tracon` to get the common set in one reference.

## Compatibility

Targets `net10.0`. The package is trimming- and AOT-compatible.

Two overloads are the exception and say so in their signature: `AddTool(Delegate)`
and `AddToolsFrom<T>()` build a tool from method metadata and therefore carry
`[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`. The warning is passed to
you rather than suppressed. The recommended path is `AddGeneratedTools()`, which a
source generator fills in at compile time with no reflection at all; passing an
`AIFunction` you built yourself to `AddTool(AIFunction)` is equally annotation-free.

## Links

- Full documentation: <https://tracon.dev>
- API reference: <https://tracon.dev/api/>

License: MIT. The text ships in the package as LICENSE.md.
Details: <https://tracon.dev/reference/licensing/>
