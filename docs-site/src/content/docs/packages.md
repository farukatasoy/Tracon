---
title: Choosing packages
description: What each of the 22 packages does, which come with the meta package, and what enters your dependency graph.
slug: packages
---

Twenty-two packages. Take the meta package for the common set, or pick individually
when you care about what enters your dependency graph.

## Licensing in one line

Every package is MIT. Details: [Licensing](/reference/licensing/).

## The meta package

:::note[Preview package]
The current release is `1.0.0-preview.12`. The command below selects it from
NuGet; pin the exact version for reproducible builds.
:::

```bash
dotnet add package Tracon --prerelease
```

Brings runtime, the OpenAI provider, the HTTP API, workflows, MCP, and the console —
seven packages counting the two that come transitively. It carries no storage engine:
add the one you use ([Persistence](/getting-started/persistence/)). Without one, every
store is in memory.

| Package | What it does |
|---|---|
| `Tracon.Abstractions` | Contracts. No provider, no web framework, no database |
| `Tracon.Core` | Catalog, definition compiler, tool registry, run recording, the startup composition gates, and the build-time analyzer |
| `Tracon.OpenAI` | OpenAI, plus any OpenAI-compatible endpoint — OpenRouter, Groq, or a self-hosted engine such as Ollama or vLLM |
| `Tracon.AspNetCore` | The HTTP API (including mid-run message injection endpoints), the access layers and opt-in cross-tenant access for platform operators |
| `Tracon.Workflows` | Multi-agent workflows, function nodes with typed settings, timeouts, a report of what they spent beyond tokens and a start gate on the call tree's cost and time budget, checkpoints, human input, run parameters, per-workflow run timeouts, a version history with rollback and agent version pins (in a graph built in code, fixed or chosen by a run parameter), a per-function concurrency limit, a per-tenant run limit, and the same step capabilities in graphs built in code (`GetWorkflowFunction`, `GetWorkflowAgentStep`) |
| `Tracon.Mcp` | Tools discovered from remote MCP servers, and their requests for user input |
| `Tracon.UI` | The embedded console |

## Not in the meta package

Add these when you need them.

| Package | Add it when |
|---|---|
| `Tracon.PostgreSql` | Durable storage on PostgreSQL, with built-in vector search (knowledge search) |
| `Tracon.SqlServer` | You run SQL Server |
| `Tracon.Sqlite` | One node, or durable local development |
| `Tracon.Anthropic` | You call Claude models — with effort, adaptive thinking, prompt-cache TTL and placement settings, and priced cache writes |
| `Tracon.Google` | You call Gemini models, or speak and voice a two-voice dialogue with a Gemini text-to-speech model |
| `Tracon.Azure` | You call Azure OpenAI deployments |
| `Tracon.Azure.ContentSafety` | You block prompt attacks, harmful text and harmful images with [Azure AI Content Safety](/guides/azure-content-safety/), on the calls of any provider |
| `Tracon.Voice` | You need speech synthesis, transcription, or live conversation |
| `Tracon.AGUI` | A front end that speaks the [AG-UI protocol](/guides/ag-ui/) — CopilotKit and others — runs your agents, under one pattern or several, and your code can decide an agent's run parameters and its first sentence on the server. It takes the AG-UI SDK, which the other packages never see |
| `Tracon.Testing` | You write tests against agents — fakes, not mocks |
| `Tracon.Testing.Contracts.Xunit` | You write your own store (`IRunStore` or another), `IModelProvider`, `IRunJudge`, `IAgentSource`, `IAgentDefinitionSource`, `IJobHandler`, `ISkillScriptExecutor`, a custom tool, or your own `IToolArgumentsValidator`/`IToolAuthorizationHandler`, and want the behavior contract the shipped implementations run |
| `Tracon.Templates` | `dotnet new tracon-api` |

`Tracon.OpenAI`, `Tracon.Azure`, and `Tracon.Google` also expose optional
image-generator registrations. They reuse their chat provider's authenticated client,
but image generation stays off until you configure `Tracon:Images`; see [image generation
providers](/guides/image-providers/).

## Calling Tracon from elsewhere

These are not runtime packages you host Tracon with — they call a running
Tracon instance, from a separate application or from a terminal.

| Package | What it does |
|---|---|
| `Tracon.Client` | A typed HTTP client for the management API, generated from the OpenAPI document. Every endpoint that answers with Server-Sent Events also gets a `...StreamAsync` method yielding one frame at a time. Takes no Tracon package and no NuGet package beyond `Microsoft.Extensions.DependencyInjection.Abstractions` |
| `Tracon.Cli` | The `tracon` global tool (`dotnet tool install -g Tracon.Cli`): `migrate` and `migrate status` apply pending migrations without starting the application, for the schema name, table prefix and optional migration sets given as options; `state-check` reports read-only whether this build can still read the session and checkpoint state already stored; `health` reads model provider health over HTTP through `Tracon.Client`; `eval` triggers an eval suite, polls it to completion, and gates a build on the result; `agent-skill` writes the gate skill a coding agent's harness loads before it writes Tracon code; `export` and `import` move the agents, workflows, skills and MCP servers of an installation to another one as a file, with a dry run by default |

A request through `Tracon.Client` that sets only the required members is valid. A free-form
member (a model's `ProviderSettings`, the `Metadata` of an agent or a skill) is an
`IDictionary<string, object>?` that starts unset. The client writes a value of the types its
JSON context knows (booleans, integers, `double`, `string`, `JsonElement`, nested dictionaries
and `string[]`) and throws `NotSupportedException` for another type, such as `decimal`.

See the [CLI guide](/guides/cli/) for setup and every command.

## Calling Tracon from TypeScript

`@tracon/client` is not a NuGet package — it is the npm counterpart to
`Tracon.Client`, generated from the same OpenAPI document for callers that
are not on .NET.

```bash
npm install @tracon/client
```

| Package | What it does |
|---|---|
| `@tracon/client` | A typed TypeScript client for the management API, built on `openapi-fetch` — its only runtime dependency. Exports an incremental `readSse` decoder for the endpoints that stream |

Same OpenAPI document, same version number as every package above — `@tracon/client`
and `Tracon.Client` are cut from the same `v*` git tag, so a matching pair always
describes the identical set of operations. There is no separate npm version scheme.
What differs is the ecosystem: it ships from a browser or Node.js process instead of
a .NET one, and it is not part of the six AOT-compatible packages or the twenty-two
NuGet packages counted above. See the [TypeScript client guide](/guides/typescript-client/)
for setup, the error model, streaming, and what it deliberately does not cover.

## Picking a database

All three implement the same contracts and are verified against the same shared
contract suite. Switching the store registration is simple; provider capabilities
and production topology are not identical.

| | Vector search | Notes |
|---|---|---|
| `Tracon.PostgreSql` | **yes** | The default. `pgvector` is only needed when `EnableKnowledge` is turned on; no ORM |
| `Tracon.SqlServer` | no | Knowledge needs a `VectorData` store (`UseVectorDataKnowledgeStore()`) or your own; otherwise `501` |
| `Tracon.Sqlite` | no | Ships a native library, so not AOT-compatible |

All three also offer an opt-in `runs_v1` read-only view (`EnableReadViews`) for
querying run data with your own SQL or an EF Core keyless entity — see
[Read contract views](/reference/read-views/).

## Picking a model provider

Several can be registered at once, and an agent chooses by provider name.

| Package | Provider names |
|---|---|
| `Tracon.OpenAI` | `openai`, `openai-responses`, and any name you register with `UseOpenAICompatible()` |
| `Tracon.Anthropic` | `anthropic` |
| `Tracon.Google` | `google` |
| `Tracon.Azure` | `azure-openai` |

:::caution[Azure: the deployment name is not the model name]
Azure calls the **deployment** name, chosen by whoever provisioned the resource. The
same model can be deployed under two names in two resources, and a wrong name produces
`404` rather than "model not found".
:::

Tracon ships **no built-in model list**. The catalogue comes from your
configuration and is not a validation list — a name not listed there still works.
Provider catalogues change faster than a NuGet release.

### Local and self-hosted models

`UseOpenAICompatible(name, …)` is part of `Tracon.OpenAI` — not a separate
package — and points at any server that speaks the OpenAI Chat Completions API,
including one running on your own hardware:

```csharp
builder.AddTracon()
       .UseOpenAICompatible("ollama", o =>
       {
           o.Endpoint = new Uri("http://localhost:11434/v1");
           // No ApiKey — local servers do not ask for one.
       });
```

The same call works for vLLM and LM Studio. The model call then stays inside your
network: no cloud account and no third-party endpoint on that path. This is the
option for regulated or air-gapped environments that cannot send prompts to a
third-party API. What the rest of the installation sends outward — exporters,
webhooks, other configured providers — stays your host's decision; see [what Tracon
deliberately is not](/getting-started/#what-it-deliberately-is-not).

## Trimming and native AOT

Six runtime packages make the trimming and Native AOT compatibility promise:
`Tracon.Abstractions`, `Core`, `PostgreSql`, `OpenAI`, `Azure`, and `Voice`. For the
provider and voice packages the promise is a measured result: a Native AOT app that
calls each of them through its real request and response path publishes with no trim
or AOT warning and runs. The following do not:

| Package | Why not |
|---|---|
| `Tracon.Anthropic` | The Anthropic SDK's `IChatClient` adapter uses reflection-based JSON; a Native AOT app fails on the first request. The promise returns when the SDK ships a source-generated adapter |
| `Tracon.Azure.ContentSafety` | Its own code raises no trim or AOT warning, but no Native AOT application has been published and run against it |
| `Tracon.Google` | The Gemini credential library (`Google.Apis.Auth`) uses reflection-based JSON; a Native AOT publish still emits trim and AOT warnings (three lines with `Google.GenAI` 2.7, one for each kind of warning of an assembly) |
| `Tracon.AspNetCore` | Minimal API delegate routing uses reflection |
| `Tracon.UI` | Embedded asset scanning |
| `Tracon.Sqlite` | `SQLitePCLRaw` carries a native library |
| `Tracon.SqlServer` | Measured clean, but not verified against a live query — the promise is withheld rather than guessed |
| `Tracon.Mcp` | MCP schema and serialization paths use runtime reflection |
| `Tracon.Workflows` | The MAF workflow engine uses runtime reflection |
| `Tracon.Testing` | Test-host infrastructure does not make an AOT promise |
| `Tracon.Testing.Contracts.Xunit` | The build-time contract-coverage check reflects over the consumer's test assembly |
| `Tracon` | The meta package brings non-AOT hosting packages into the graph |
| `Tracon.Client` | The generated client's JSON calls are hand-wired to a source-generated `JsonSerializerContext` (no runtime reflection), but the code generator hardcodes generic `JsonSerializer` overloads the trim/AOT analyzer flags regardless — the promise is withheld rather than guessed |

In `Tracon.Core` the only reflection is in `AddTool(Delegate)` and
`AddToolsFrom<T>()`, both annotated so the warning reaches you. `AddGeneratedTools()`
is the recommended path — filled in at compile time, no reflection at all, for an
instance method (the class is built by a `new` expression the generator writes) as much
as for a static one.

## Pre-release dependencies

`Tracon.AspNetCore` depends on `Microsoft.Agents.AI.Hosting` (preview) and
`.Hosting.OpenAI` (alpha). Every pre-release dependency is deliberately concentrated
there, so a consumer using only the runtime never takes one. Each one is pinned to an
exact version, because a pre-release makes no promise between its own previews; see
[Compatibility](/reference/compatibility/#a-pre-release-dependency-is-an-exact-pin).

The same package also carries the OpenAPI document for the endpoints it serves,
under `buildTransitive/tracon.json`. It is a static file and adds no
dependency; `Tracon.LocalReference.md` names its path so a coding agent can
read the HTTP surface without leaving the machine. The document describes the
surface `MapTracon()` always serves — opt-in endpoints such as A2A exposure,
the diagnostics route, and the voice stream are served but not listed.

Tracon publishes as `1.0.0-preview.N` until those two go GA. See [Versions and
upgrades](/reference/versioning/) for pinning the whole package family and
upgrading safely between previews.

## API stability

Every package's public surface is tracked by a Roslyn analyzer (`PublicAPI.Shipped.txt`
/ `PublicAPI.Unshipped.txt` per package). Adding, removing, or changing a public
member without updating that file **fails the build** — so an accidental surface
change cannot ship silently, and every intentional one is visible in the commit
that made it.

Four projects are deliberately excluded: `Tracon.Generators` is a `netstandard2.0`
build-time analyzer carried inside the Core package, not a separate NuGet package;
`Tracon.Templates` is a .NET 10 `dotnet new` content package, not runtime API;
`Tracon.Cli` is a dotnet tool, so it ships an executable and no library surface; and
`Tracon.Client` is generated from the OpenAPI document, whose own drift check is the gate
for it, so a regeneration does not become a diff of thousands of lines nobody reads.
The project it generates references the Tracon packages at **the template
package's own version**, so a template and the runtime it writes always come
from the same release. Pass `--TraconVersion x.y.z` to choose another one. The
generated project treats `NU1608` as an error, so a reference that moves one Tracon
package to another version stops at restore.

## What does not enter your graph

- No ORM, and no Entity Framework. Each SQL provider's `Options.DataSource` field
  accepts a `DbDataSource` you built yourself — for example to share a connection
  pool with your own EF Core `DbContext` — but the field's type is the framework's
  own `System.Data.Common.DbDataSource`, not an ORM type; see
  [Two connection planes: EF Core and Tracon](/guides/ef-core/)
- No OpenAPI package — route metadata only, so your own `AddOpenApi()` produces the
  document
- No JavaScript build. The console ships pre-built and Brotli-compressed inside the
  assembly; there is no `node_modules` in your project
- No `Azure.Identity` unless you use managed identity — the Azure package binds to the
  `Azure.Core` abstraction and lets you choose the credential

## What every Tracon graph carries

The packages target `net10.0` and depend on Microsoft Agent Framework 1.29, which asks for
`Microsoft.Extensions.AI` 11 and the `Microsoft.Extensions.*` 11.0 platform packages on that target.
A `net10.0` application therefore carries those 11.0 packages beside its runtime. A direct reference
to a 10.x version of one of them stops at restore as a downgrade (`NU1605`). The versions and the
reasons are in [Compatibility](/reference/compatibility/#what-is-tested-and-what-is-promised).

The `tracon` tool package (`Tracon.Cli`) is about 40 MB: `SQLitePCLRaw` 3 bundles native libraries
for mobile platforms too.

## What enters your graph if you opt in

Choosing a provider package pulls its official SDK. One of them brings extra
transitive weight beyond the SDK itself, worth naming up front:

- `Tracon.Google` — Google's official Gemini SDK (`Google.GenAI`) carries
  `Newtonsoft.Json`, `System.Management`, and `System.CodeDom` through
  `Google.Apis.Auth`. A consumer who does not reference `Tracon.Google`
  gets none of it.

## Reference

[Every public type](/api/), generated from the shipped assemblies and their
XML documentation. For pinning versions and upgrading, see [Versions and
upgrades](/reference/versioning/).

## Read next

- [Complete capability map](/capabilities/) — what each package adds, feature by feature
- [Compatibility matrices](/reference/compatibility/) — target frameworks, stores, and AOT support per package
- [Versions and upgrades](/reference/versioning/) — how to pin what you just chose
