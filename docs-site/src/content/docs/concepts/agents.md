---
title: Agents and definitions
description: An agent as data, where definitions come from, how they are compiled, and what versioning gives you.
sidebar:
  order: 2
---

An agent definition is **data**: a name, a model binding, instructions, and the names of the
tools, skills, and other agents it may use. The compiler turns that data into a MAF
`AIAgent`.

```csharp
new AgentDefinition
{
    Name = "support",
    DisplayName = "Support Assistant",
    Instructions = "You are a support assistant. Answer briefly and clearly.",
    Model = new ModelBinding { Provider = "openai", Model = "…" },
    ToolNames = ["get_order_status"],
    SkillNames = ["refund-policy"],
    CallableAgents = ["billing"],
}
```

Because it is data, a definition stored through the console or API can be edited without a
deployment — and versioned, diffed, rolled back, and A/B tested. That is the whole reason
for the shape. A definition registered in code with `AddAgent` changes with your code.

## Culture-keyed instructions

`InstructionsByCulture` maps a culture tag (`"en"`, `"tr"`) to its own instructions
text. `POST /api/agents/{name}/run` accepts an optional `culture` field; the compiler
resolves it in this order:

1. An exact match (`culture: "tr"` → the `"tr"` entry)
2. The requested culture's parent subtag (`"tr-TR"` → the `"tr"` entry)
3. `Instructions` — the default, used whenever nothing else matches

An unmatched culture never fails the run; it falls back to the default. The
`Accept-Language` HTTP header is not consulted — a browser header silently changing
the content sent to the model would be a surprise, so the culture is always an
explicit field on the request.

A compiled agent is cached per tenant and per instruction entry the culture selects:
`tr` and `tr-TR` share one compiled instance when the agent has a `tr` entry, every
culture that matches no entry shares the one with the default instructions, and runs
that select different entries never share an instance.

A queued run (`Prefer: respond-async`) uses the `culture` of the request that queued
it. The run record keeps the requested text (`culture` on `GET /api/runs/{runId}`), and
a run that Tracon starts from an earlier run uses the same culture: the continuation
after an approval decision, a replay, and an automatic continuation after a crash.
An approval sent in the next request's `approvals` collection uses that request's
`culture`. The record holds at most 85 characters, and a longer `culture` in a request
is refused with `400`.

A run whose culture the definition no longer has an entry for runs with the default
instructions, and so does a run started from one recorded before the run record had a
`culture`.

A [callable agent](#agents-calling-agents) runs with the culture of the run that calls it,
and so does a sub-agent of a sub-agent. A callable agent that has no entry for the
culture runs with its own default instructions, as a root run does. The sub-agent's
own run records the culture it got.

## Parameters

`Parameters` declares named placeholders an agent's instructions may reference as
`{{name}}`:

```csharp
new AgentDefinition
{
    Name = "greeter",
    Model = new ModelBinding { Provider = "openai", Model = "…" },
    Instructions = "You help {{customer}}. Use a {{tone}} tone.",
    Parameters =
    [
        new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true },
        new AgentParameter { Name = "tone", Kind = AgentParameterKind.Text, DefaultValue = "formal" },
    ],
}
```

A placeholder is `{{name}}`, and spaces or tabs inside the braces are allowed (`{{ name }}`). The name is
a letter or underscore followed by letters, digits or underscores, and it must be declared in
`Parameters`: an undeclared one is a compile error. Nothing else is substituted. A single-brace
`{name}`, a dotted `{{a.b}}` and a placeholder split over two lines stay in the text as written, so
a prompt that was written for another template engine needs its placeholders rewritten to `{{name}}`.
Validation warns about the likeliest mistake: a single-brace `{name}` of a parameter that the agent declares
is reported as `single_brace_placeholder` (a warning, so the definition stays valid), by
`POST /api/agents/validate` and by `IAgentDefinitionValidator`. The warning is narrow on
purpose. It fires only for the single-brace form of a name the agent declares, so a JSON example
(`{ "level": 0 }`), a brace around a name the agent does not declare (`{other}`) and `{{{name}}}`
stay quiet, an agent that declares no parameters is not checked at all, and every
`InstructionsByCulture` variant is. A declared parameter that no placeholder uses is not an error and
produces no message either.

The console's agent editor declares parameters under **Advanced**, and the playground asks for
their values.

A run supplies values on the `parameters` field of `POST /api/agents/{name}/run` (and
`/estimate`, which checks the same values without calling a model). A required
parameter with no value and no `DefaultValue` stops the run before it starts, and
names the missing parameter; a value for a name the schema does not declare is
rejected too, not silently dropped. An empty string counts as a value: a required parameter
given `""` is accepted, and an optional one given `""` is substituted as empty text, not as its
`DefaultValue`. Leave the name out to get the default. This holds for a definition saved through the
API, for one registered in code with `AddAgent`, and for one a
[custom definition source](/guides/write-your-own-agent-source/#return-a-definition-and-tracon-compiles-it)
returns. Tracon reads the schema from the source that holds the name, the same source
the catalog runs. An agent from a factory or from a
[custom agent source that builds its own `AIAgent`](/guides/write-your-own-agent-source/#a-sources-agent-takes-no-parameter-values)
has no schema that Tracon can read, so a run that supplies a value for it is refused
as unknown.

These ways to start a run carry values too:

- a **queued run** (`Prefer: respond-async`) takes the same `parameters` field, checks it
  the same way, and the worker checks it again against the version it runs
- a **batch or schedule** item can name its own values, see
  [Recurring schedules](/guides/schedules/#give-an-item-its-own-values)
- a **workflow step** receives the values its own schema declares from the workflow's
  run, see [Workflow parameters](/concepts/workflow-parameters/)
- an **AG-UI run** takes them from `forwardedProps.parameters`, only when the host turned on
  `AcceptForwardedParameters`, or from the host's own `ResolveParameters` code, which decides them on the server. They
  are checked like the `parameters` field, and the same rules apply; see
  [Run parameters](/guides/ag-ui/#run-parameters). With neither, as is the default, AG-UI carries no values and
  an agent with a required parameter cannot be started from it

A registered [content guard](/concepts/governance/#text-that-goes-into-the-instructions) reads each
value a caller supplies before it goes into the instructions, on every one of these paths and on a
replay or a resume. A masked value is what the model, the run record and the tools get; a blocked
value ends the run with `content_blocked` before the model is called. A workflow run reads its own
values the same way, see [Workflow parameters](/concepts/workflow-parameters/).

A tool of the run can read the values: `TraconRunContext.Current?.Parameters` holds the set the run was bound with
(the supplied values with the defaults applied) and `ParameterSource` says who supplied them. **Read the two
together.** A value of `ParameterValueSource.Client` is text a user, or a script in the user's browser, chose, and it
carries no authority: a tool does not decide who may see or change something by it. `Caller` is your own embedding
code (`AgentResolveOptions.Parameters`) and `Host` is a value the host's code produced on the server for the request
(the [AG-UI resolver](/guides/ag-ui/#decide-the-values-on-the-server)). A run that repeats the values of an earlier
request (a queued run, a resume from the approval inbox, a replay) reads them as `Client`, because the source is not
stored with them. A sub-agent the run calls receives none, and for an agent that declares no parameters the set is
`null`.

A run records the values it was bound with — the supplied ones with the defaults
applied — beside its input. A **replay**, an **automatic continuation** after a crash
and the resume after a **tool approval** all repeat a recorded run, so they bind the
same values instead of the defaults. A replay request can change some of them with its
own `parameters`; a name the replayed version does not declare is refused.

A run that recorded no values (input recording was off, or the run is older than
parameter recording) cannot be repeated when the agent declares parameters: running
it on the defaults would change the instructions. That refusal says so.

Every other entry point carries no values: the OpenAI-compatible endpoints, MCP, A2A,
an agent called by another agent, voice, and an agent that your own .NET code resolves
from `IAgentCatalog` without values. Those runs bind each parameter's
`DefaultValue`, and an agent with a required parameter that has no default does not
run there. Where a request enters, it is refused (`400` with `missingParameters`);
where there is no request to refuse, the run fails before any model call and names
the parameter. Such a run records no values, so it cannot be replayed.

A value may be at most `Tracon:MaxParameterValueLength` UTF-8 bytes. The default is `4096`, the smallest valid
setting is `1`, and there is no upper bound; raise it for a value that is a whole document, and
remember that the value is sent to the model whole and kept in the run record. Every entry that binds values
checks it.

### Give a value from .NET code

Your own code that runs a catalog agent hands the values to `ResolveAsync`:

```csharp
var catalog = provider.GetRequiredService<IAgentCatalog>();
var articleText = "Tides follow the moon.";

var summarizer = await catalog.ResolveAsync(
    "summarizer",
    new AgentResolveOptions
    {
        Parameters = new Dictionary<string, string> { ["articleContent"] = articleText },
    });

var response = await summarizer!.RunAsync("Summarize the article.");
```

The values go through the same checks as `POST /api/agents/{name}/run`. A required value
that is missing, a name the agent does not declare and a value over
`MaxParameterValueLength` throw `TraconParameterException` from `ResolveAsync`. The
exception lists the names in `MissingParameters`, `UnknownParameters` and
`TooLongParameters`, and its message names parameters and never repeats a value. No
provider is called and no run row is written.

The agent you get back is compiled for exactly those values, so it is not shared through
the compiled-agent cache, and it still carries every decorator the catalog applies: run
recording, telemetry and tool approval. The run records the final value set, defaults
included, beside its input. A replay, a continuation and a tool-approval resume repeat it.

- `Parameters = null` binds nothing. The agent is the cached one with the defaults applied,
  and the run records no values.
- `Parameters = new Dictionary<string, string>()` binds the defaults and records them, so
  the run can be replayed.
- An agent that declares no parameters accepts only an empty set. Any name is unknown.

Pass `Version` and `Culture` in the same options to pin a definition version and pick an
instruction culture. The values are checked against the schema of that version.

### Ask what an agent declares

To learn whether an agent exists for the current tenant and which parameters it declares, ask the
catalog to describe it. Nothing is compiled and no run row is written:

```csharp
var catalog = provider.GetRequiredService<IAgentCatalog>();
var described = await catalog.DescribeAsync("summarizer");

if (described is null)
{
    // No source holds the name for this tenant.
}
else
{
    foreach (var parameter in described.Parameters)
    {
        // parameter.Name, parameter.Required and parameter.DefaultValue.
    }
}
```

`Parameters` is also on every descriptor `ListAsync` returns. The same source wins the name as
in the listing, a definition the host keeps for every tenant is visible inside a tenant, and another
tenant's definition is not. An agent a custom `IAgentSource` builds itself, and an agent registered
from a factory, declare nothing Tracon can read: their list is empty unless the source fills it, and
Tracon checks no value against what a source lists. A source that fails is skipped, as in the listing,
so `null` can also mean that the source holding the name failed; the failure is logged.

This is **value substitution, not a template engine**. There is no expression,
condition, loop, or field access (`{{a.b}}`) — a template language is a security
surface once it is in a library, and every consumer eventually wants their own
dialect. Substitution is single-pass: a value that itself contains `{{name}}` is
inserted literally, never substituted again. A placeholder written as a full JSON
string value in the instructions (`"customer": "{{customer}}"`) has its value
JSON-escaped so the produced text stays valid JSON; anywhere else, the value is
inserted as-is.

Binding runs once per request, after culture resolution and before compilation, and
the compiled agent is never cached for that run — two runs with different parameter
values never share a compiled instance.
Kind (`Text`, `Number`, `Boolean`) only labels the value's expected shape for the
console's own input form; every value travels as a string.

An agent with an empty `Parameters` list is entirely unaffected by this feature —
`{{...}}` in its instructions stays plain, coincidental text, exactly as before this
feature existed.

## Shared instructions blocks

A shared instructions block is an ordinary `AgentDefinition` — there is no separate
type or table for it. Point another definition at it with `SharedInstructionsName`,
and its `Instructions` text is prepended to the referencing definition's own resolved
text at compile time:

```csharp
// The block: any definition works, even one nobody runs directly.
new AgentDefinition { Name = "house-rules", Model = new ModelBinding { Provider = "openai", Model = "…" }, Instructions = "Always cite your source." }

// The reference:
new AgentDefinition { Name = "support", Model = new ModelBinding { Provider = "openai", Model = "…" }, SharedInstructionsName = "house-rules", Instructions = "Answer billing questions." }
```

The console's agent editor picks the block under **Advanced**, from the stored agents that use
no block of their own.

Because it is saved through the same store as any other definition, a block gets
versioning, tenancy, and the audit trail for free. A block cannot reference another
block — the reference is a single hop, checked and rejected at compile time, not a
cycle-detecting walk.

## Where agents come from

The catalog merges registered sources, in priority order:

```mermaid
flowchart LR
    accTitle: Agent catalog sources
    accDescr: Code registrations, database definitions, custom definition sources and custom agent sources merge into one catalog, with lower priority values winning name collisions.
    C["Code<br/>AddAgent(definition) or AddAgent(name, model, factory)"] --> CAT["IAgentCatalog"]
    D["Database<br/>definitions written through the API"] --> CAT
    G["Custom definitions<br/>IAgentDefinitionSource registration"] --> CAT
    X["Custom agents<br/>IAgentSource registration"] --> CAT
    CAT --> R["ResolveAsync(name, options)"]
```

`AddAgent(name, model, factory)` is a code registration too — the factory returns a MAF
`AIAgent` directly, built however you want, and the catalog still applies Tracon's
decorators (recording, telemetry, approval) when it resolves the agent. The factory
runs on every resolve, and its agent does not pass through the compiler. You declare
the model, and Tracon builds the chat client for it and hands it to the factory as
`context.ChatClient`. That client carries the model rings (run budget, circuit
breaker, fallback, response cache, content guards, the `chat` span), the tenant's own
provider key, and the tenant's egress policy. The model you declared is the model of
the agent in the catalog, so the run record names it and prices the run, a cost quota
stops the agent, and `POST /api/agents/{name}/estimate` answers.

The factory builds its own `ChatOptions`, so a request field on the binding
(`Temperature`, `MaxOutputTokens`, `ResponseFormat` and the rest) is refused when you
register: Tracon would ignore it. Set the field in the factory.

`AddAgent(name, factory)` declares no model. A client that factory builds with
`IModelProviderRegistry.CreateChatClient` keeps the model rings, but that synchronous
call applies no tenant provider key and no egress policy, and the run records no
model, so it has no cost. Tracon writes one warning for the agent name when it sees
this, and when the chat client does not come from the registry at all. Use that form
for an agent that does not call a model through Tracon. [Use any Microsoft Agent
Framework feature](/guides/any-maf-feature/) compares the doors, and [Move an agent
from AddAIAgent to Tracon](/guides/from-maf-hosting/) maps the MAF hosting calls to
them.

An application can add an `IAgentDefinitionSource` for definitions stored outside
Tracon, in Git or an object store or its own database. The source returns the
`AgentDefinition` and Tracon compiles it, so parameters, the compiled-agent cache,
version pins and the descriptor work as they do for a stored agent. For agents owned
by another runtime, or built by your own code, it can add an `IAgentSource` instead.
Custom-source agents are visible in the console but remain read-only in the management
API. See [write your own agent source](/guides/write-your-own-agent-source/) for the
lifecycle, priority, tenancy, and contract-test rules.

On a name clash the higher-priority source wins and the other is dropped from the
list. **Code wins.** That is why the API refuses to store a definition under a name a
code agent already uses: the stored definition would never resolve, and a silent
shadow is worse than a `409`.

The built-in database store is **per tenant**: a definition saved under one tenant is not found under another,
and there is no shared layer. A host that owns definitions every tenant should run (a table of its own, a
repository) returns them from an `IAgentDefinitionSource` that ignores the ambient tenant, or registers them in code
with `AddAgent`. Tracon compiles the same definition for each tenant; the compiled agents stay apart by tenant.

The run endpoint follows the same order. A custom source with a lower `Priority` value
than the database wins a name the database also holds, and `POST /api/agents/{name}/run`
runs that source's agent, with that agent's parameter schema. Earlier releases read the
schema from the code registrations and then the database, so a stored definition that
declared parameters pulled the run away from the source that had won the name.

A code-defined agent has no stored definition and no version history — its history is
your source history. The API reports that distinctly: `GET /api/agents/{name}` still
returns `200`, with `definition` set to `null` and `isEditable` set to `false`. The
console checks `isEditable` to decide whether to offer an edit form.

## Compiling a definition

```mermaid
flowchart LR
    accTitle: Agent definition compilation
    accDescr: A saved definition resolves its model, tools, skills, and callable agents, then produces the Microsoft Agent Framework AIAgent.
    D["AgentDefinition"] --> M["Model provider registry<br/>→ IChatClient"]
    D --> T["Tool registry<br/>→ AIFunction[]"]
    D --> S["Skill catalog"]
    D --> G["Callable agents<br/>→ child invokers"]
    M -.->|"unknown provider"| E["compilation error"]
    T -.->|"unknown tool"| E
    S -.->|"unknown skill"| E
    G -.->|"unknown agent"| E
    M --> A["AIAgent"]
    T --> A
    S --> A
    G --> A
```

Every name must resolve. An unknown tool, skill, extension, provider, or callable agent is a
compilation error, not a run-time surprise.

A provider name holds only the ASCII letters, the digits, `_`, `.` and `-`, and is kept in lower case: a
tenant's own provider key is bound by that name, and a name outside the alphabet cannot be bound (the
binding routes answer `400`; [why](/reference/compatibility/#storage-engines)).

A request field of the model binding passes the same check. The provider's API surface must send it,
the model catalog must not say the model rejects it, and its value must lie in the range the provider
accepts; the primary model and every fallback link are checked. The error names the field and the
provider ([Sampling and tool-use fields](/guides/model-providers/#sampling-and-tool-use-fields)).

The same check runs on the **save** path, so a definition that could not run is
rejected when it is written. `POST /api/agents/validate` runs it without saving and
without calling any model — useful in CI. A validation failure there is not an HTTP
error: the response is `200` with a report, because "this definition is invalid" is an
answer, not a transport failure.

### What a harness agent turns on

A `HarnessSettings` value turns on Microsoft Agent Framework's harness: context
compaction, todo tracking and the agent mode provider, with the framework's `plan` and
`execute` modes or [your own](/guides/context-and-memory/#name-your-own-modes). Three more harness
features stay off until the definition asks for each one:

| Feature | Turned on by | What it never does |
|---|---|---|
| Skills | `SkillNames`, and only the named skills | Read `SKILL.md` files from the server's working directory |
| File memory | `Memory.EnableFileMemory`, on the registered `AgentFileStore` | Write files under the server's working directory |
| Web search | `Harness.EnableWebSearch`, the provider's hosted search | Turn on because the harness has it |

The skill tools ask for approval by default. `Skills.DisableReadApproval` turns that off for
`load_skill` and `read_skill_resource`, and an agent that is exposed over A2A or MCP needs it
([Approval of the skill tools](/concepts/tools/#approval-of-the-skill-tools)).

A definition that turns a feature on and sets its `Disable*` switch is a
compilation error. Hosted web search runs at the model provider, which bills it,
and depends on the provider surface: OpenAI Chat Completions (`openai`) accepts it
only for search models and answers `400` otherwise, while `openai-responses`
offers it to every model.

`MaximumIterationsPerRequest` bounds the tool-call loop of one invocation, on a
fallback model too. At the limit the last model call offers no function tools,
so the model has to answer.

Compiled agents are cached by name, version, and a fingerprint of their dependencies,
so changing a skill, the tenant's egress policy, or an MCP server that serves one of
the agent's tools invalidates the agents that use it. The next run compiles again.

## Agent extensions

How do you set a Microsoft Agent Framework option that Tracon does not model, or add your
own `AIContextProvider`, on an agent that is stored as data? You register an agent
extension in code, and the definition selects it by name in `ExtensionNames`. Code defines,
data selects: the same boundary as tools.

```csharp
builder.AddTracon()
    .AddAgentExtension(
        "house-policy",
        context =>
        {
            // Add after the providers Tracon built; the compiler refuses a change to them.
            if (context.ChatAgentOptions is { } options)
            {
                options.AIContextProviders = [.. options.AIContextProviders ?? [], new HousePolicyProvider()];
            }
        },
        description: "Adds the house policy to the instructions of every model call.");
```

`HousePolicyProvider` is your own `AIContextProvider`.

The compiler runs the extensions a definition names, in the order the definition lists
them, after it has set every option the definition decides. It runs them when it compiles
the agent, not on every run. The compiled agent is cached for each tenant, agent name,
and definition, so the runs that follow share it; a run with parameter values, and an agent
of a tenant that holds its own provider key, is not cached and runs the extensions each time.
The agent keeps the model rings, the tenant's own provider key, the egress
policy, and cost, because it still goes through the compiler.

The compiler compares the options before and after each extension. The definition or a
tenant and security decision owns the tool chain, the tool approval settings, the
instructions and sampling settings, the chat history provider, file access, the
working-directory skill scan, file memory, web search, compaction, the loop, and the
sub-agent tree. Some framework options are protected too, because they change one of
these settings indirectly or do not work under Tracon. An extension that changes a protected
option fails the compilation with an error that names the extension and the option. The
[guide](/guides/any-maf-feature/) lists them. The provider list is append-only, and every
other option is the extension's to set. The check covers the
options object only. It does not look inside a provider or a wrapper that an extension adds,
so register extension code that you trust, as you do for a tool.

An extension can also put a chat client ring into the model pipeline with
`context.UseChatClient`. A ring in `ChatClientSlot.ModelCall` sits inside the tool-call
loop and sees every model call, including the call that takes a tool result to the model.
A ring in `ChatClientSlot.Turn` sits above the loop and sees one call for each turn. The
content guard, the run budget, the response cache, and the `chat` span stay below the ring;
the circuit breaker, the fallback chain, and error normalization stay above it. A fallback
model gets the same ring, and the compaction summarizer gets none. The
[guide](/guides/any-maf-feature/#add-a-chat-client-ring) shows a ring and what each slot keeps.

Three rules complete the contract:

- **A name must resolve.** `POST /api/agents/validate` and a save refuse an unknown or a
  repeated name and report `extensionNames[i]`. Validation compiles the definition, so it
  runs the extensions it names.
- **Listing runs no code.** `GET /api/agent-extensions` returns the registered names and
  descriptions. The agent editor offers them as a list.
- **A tool that an extension brings goes through the tool chain.** A tool from the
  extension's context provider, chat client ring, or run options is authorized, approved,
  timed, and recorded like a tool that code registers. `DescribeTool` declares its effect
  and whether it needs approval. See
  [Tools that an extension brings](/guides/any-maf-feature/#tools-that-an-extension-brings).

[Use any Microsoft Agent Framework feature](/guides/any-maf-feature/) compares this door
with the decorator, the factory agent, and the custom agent source.

## Versions

Every save appends a version rather than overwriting. Nothing rewrites history:

- `GET /api/agents/{name}/versions` — full snapshots, newest first, not deltas
- `GET /api/agents/{name}/versions/{a}/diff/{b}` — both snapshots, verbatim; the diff
  is computed by the client, because the server takes no position on presentation
- `POST /api/agents/{name}/rollback` — writes the old content as a **new** version

Rollback moving forward is the point: the rollback is itself auditable and can be
rolled back in turn.

A version number belongs to one installation. Another installation, or another tenant,
numbers the same agent its own way. When you [move definitions between
installations](/guides/move-definitions/), a pin to a version of an agent is translated
to the version the target holds, and a pin the file cannot translate stops the import.

A version number is an identity, and a name never gets one twice. `DELETE /api/agents/{name}`
removes the definition and every version, but the numbering stays: create the agent again and
its first version is one more than the highest the name ever had. An agent that had versions 1
to 3 and was deleted comes back as version 4, and versions 1 to 3 name nothing. A pin to one of
those numbers (a workflow step, a loop reviewer, an experiment arm) or an approval that waited
on it therefore stops with "no such version" instead of running the text of the new agent.
`POST /api/agents` answers with that number, so a create is version `1` only for a name that was
never saved. A host that writes definitions from code can read the number the next save will get
with `IAgentDefinitionStore.PeekNextVersionAsync`, which saves nothing and moves nothing; the
import's dry run reads it to report a new agent's `targetVersion`.

A name is the agent's identity. It is the URL, it is unique in its tenant, and a code-defined
agent has no other identity. What Tracon keeps for an agent is kept under its name: the
[conversation memory](/guides/context-and-memory/#remember-a-user-across-sessions), the files of a
[session workspace](/guides/context-and-memory/#give-an-agent-files-in-each-session), the
[file memory](/guides/context-and-memory/#understand-the-memory-flags), and the sessions themselves.
`DELETE /api/agents/{name}` deletes the definition and none of these. Create the agent again under
the same name and it reads them as its own: a user's earlier memory, the files of a session, and
the file memory. It continues an old session too. Nothing crosses a tenant. Conversation memory
stays with the user who said it, but a plain agent's file memory is shared by every user of the name, so the new
agent's users read the notes the old agent kept for anyone. If the new agent has another purpose,
give it another name, or remove what the old one kept first:

| Kept under the name | How to remove it |
|---|---|
| Conversation memory and session workspace files | They go with their session: `DELETE /api/sessions/{id}`, a [data subject erasure](/concepts/data-subject-rights/) (`DELETE /api/data-subjects/{id}`), or the [retention](/concepts/governance/#retention) target `sessions` |
| File memory | No erasure of a data subject or retention reaches it. [Erase it](/guides/context-and-memory/#manage-an-agents-file-memory) (`DELETE /api/agents/{name}/file-memory`), which also works after the agent is deleted, or use another name |

To show a different name to people, change `displayName`; the name stays. Tracon has no rename.

Versions are also what make [experiments](/concepts/evaluation/) possible —
an A/B test splits traffic between two versions of the same agent, which is why a
code-defined agent cannot be experimented on. A [workflow step](/concepts/workflows/#pin-an-agent-step-to-a-version)
can pin one version of a stored agent, so a chain keeps running tested text while the
agent is edited; a code-defined agent has no version to pin.

## Agents calling agents

List other agents in `CallableAgents` and the compiler wraps each one in a child
invoker and hands them to MAF's background agents provider. The model starts a task,
waits, and reads the result.

```mermaid
flowchart TD
    accTitle: Callable agent task execution
    accDescr: A root run starts a bounded child-agent task, persists child results, and returns the result to the root agent through a generated tool.
    P["root run · depth 0"] --> T["start task"]
    T --> CI["child invoker<br/>depth · budget · tenant checks"]
    CI -->|"allowed"| CR["child run · depth 1<br/>its own run row"]
    CI -->|"refused"| X["a readable error as the tool result<br/>no run row is created"]
    CI --> E["child.started / child.completed<br/>on the root stream"]
```

Five rules hold across the tree:

- Every run in the tree shares one budget, so a tree cannot spend more than a single
  run was allowed
- Every run in the tree shares one trace id, and only the root owns the trace buffer
- A child runs in the **same tenant**; a tenant change refuses the call
- A child **cannot ask for approval** — a child run that tries fails
- A child call has a two-layer wait limit: a cooperative deadline that cancels a
  child reading its token, and a hard cutoff for one that does not. Past the hard
  cutoff the tree keeps going; the child keeps running in the background and its
  eventual result is discarded. (A workflow step is the exception: no model reads
  its answer, so a step past its limit fails the workflow — see
  [Workflows](/concepts/workflows/).) Set `SubAgentSettings` on the calling agent to
  override the installation-wide default:

  ```csharp
  new AgentDefinition
  {
      Name = "router",
      Model = new ModelBinding { Provider = "openai", Model = "…" },
      CallableAgents = ["researcher"],
      SubAgents = new SubAgentSettings
      {
          ChildDeadline = TimeSpan.FromSeconds(10),
          WaitTimeout = TimeSpan.FromSeconds(20),
      },
      // ...
  };
  ```

  A timed-out call writes a `ChildRunTimedOut` event to the root run's stream,
  naming which layer cut it.

  A sub-call the **provider** broke off is a different thing and is reported as
  one: no `ChildRunTimedOut` event is written, and the caller is told the model
  provider did not answer rather than that the sub-agent ran past its limit. So
  the wait-limit event counts wait limits only — if it moved, one of the two
  layers above really did fire.

The whole tree is readable with `GET /api/runs/{runId}/tree`, from any member.

### One tool for each agent

Background tasks fit work that runs in parallel, but one delegation takes several model
calls: the model starts the task, waits for it, reads the result, and clears it. The
framework's instructions and six task tools go to the model on every turn. For a single call
to one agent, set `SubAgentSettings.CallMode` to `Tool`. Each callable agent then becomes
one tool, named after the agent, and one tool call runs the sub-agent and returns its answer:

```csharp
new AgentDefinition
{
    Name = "router",
    Model = new ModelBinding { Provider = "openai", Model = "…" },
    CallableAgents = ["support"],
    SubAgents = new SubAgentSettings { CallMode = SubAgentCallMode.Tool },
    // ...
};
```

The mode is part of the definition, so a version, a rollback, an experiment arm, and the
agent editor in the console carry it. It applies to a chat agent and to a harness agent. The
sample `router` agent, asked one question that needs its `support` agent (real OpenAI
`gpt-5.4-mini`, Microsoft Agent Framework 1.25, three runs each, 2026-10-20):

| The router agent | Background tasks (default) | `Tool` |
|---|---|---|
| Model calls | 5 | 2 |
| Input tokens | 3,603–3,705 | 409–412 |
| Output tokens | 139–170 | 48–53 |
| Time of the whole run | 5.8–9.0 s | 3.1–3.3 s |
| Tools the model sees | six `background_agents_*` tools | `support` |

The sub-agent itself costs the same in both modes: two model calls and about 790 tokens.
The measure is one question for one agent. It does not cover several agents that work in
parallel; for that work, background tasks stay the better choice.

The limits of the tree do not change. The depth limit, the budget of the tree, the tenant
check, the two-layer wait limit, and the refusal of a child that needs tool approval apply in
both modes, and each refusal comes back to the model as the tool result. The sub-agent keeps
its own run row, linked to the caller with `ParentRunId`, and the caller's stream carries
`child.started` and `child.completed`. Four things are different:

- **The name must be free.** The tool name is the agent name with each run of characters
  other than letters and digits replaced by one underscore, so `support-agent` becomes
  `support_agent`. A name that another tool of the agent already has — a tool in
  `ToolNames`, a skill tool, `search_knowledge` while semantic search is on, a task list
  (`todos_*`), agent mode (`mode_get`, `mode_set`) or file memory (`file_memory_*`) tool the
  agent has switched on, or the tool of another callable agent — fails validation with `sub_agent_tool_name_conflict` and the path
  `callableAgents[i].name`. A save returns `400` and names both. A definition written in code
  fails the compilation with the same message.
- **The agent tool skips the tool chain.** It is not a registered tool, so Tracon does not
  authorize, approve, or time it as one. The wait limits above bound it. The tools the
  sub-agent runs keep their own authorization and approval. The run records the call as a
  tool call of the caller.
- **A failed sub-agent answers with its reason.** If the sub-agent's model provider is down
  or the agent no longer exists, the tool result reads `Agent 'support' could not complete:`
  and the reason, as a background task reports `Task failed:`. The reason names the provider
  and the kind of fault and never the provider's own message. The failure does not count as a
  failed tool turn, so a model that retries the agent does not end the parent's run. An
  exception that is not Tracon's own keeps the framework's behavior: the model sees
  `Error: Function failed.`
- **The tool takes one `query` argument.** An empty query fails the tool call before the
  sub-agent starts, and the model sees a generic tool error. If the model asks for two agent
  tools in one turn, they run at the same time only when `ToolLoop.AllowConcurrentToolCalls`
  is on.

### Pin a callable agent to a version

Without a pin, a child resolves the callable agent's **current** version, each time it is
called: an edit of the callee reaches the caller at the next call. To keep a caller on a
callee it was tested with, give the entry a version:

```csharp
new AgentDefinition
{
    Name = "writer",
    Model = new ModelBinding { Provider = "openai", Model = "…" },
    CallableAgents =
    [
        new CallableAgentReference { Name = "researcher", Version = 3 },
        "editor",
    ],
    // ...
};
```

A name converts to a reference with no version, so `CallableAgents = ["editor"]` runs the
current version of `editor`. Over HTTP the field is `callableAgents`, a list of
`{ "name": "researcher", "version": 3 }` objects, and `version` may be left out. The
console's Callable agents panel shows a *Version of … to run* select under each checked
agent that has versions.

- The pinned callee runs that version's instructions, model and tools, and its child run
  row records that version. For a callee kept in the database, the description the model reads
  to decide when to call it comes from that version too. This holds in both call modes. A
  callee from a custom agent source keeps its current description, and the source decides
  whether it has the version.
- A new version of the callee leaves the compiled caller as it is. A caller with no pin is
  compiled again when the callee changes.
- A caller that a workflow step or an approval resumption pins to a version of its own runs
  the callee versions **that version** names. A parent pinned to version 1 no longer calls a
  child at version 3 unless version 1 says so.
- A pin applies to the entry that carries it. An [experiment](/concepts/evaluation/#experiments)
  arm still applies only to the agent it was set on, not to the agents that agent calls; to
  compare a callee's versions, run an experiment on the callee directly.
- Only a stored agent has versions. Pinning an agent defined in code is refused.
- The call graph and the cycle check follow the version a reference names. A pinned callee's
  callable agents are those of **that stored version**; an unpinned callee's are those of its
  current version, pins included. A cycle that exists only through a pinned older version is
  refused when the definition is saved, with the pin in the path
  (`There is a cycle in the call graph: a -> b@1 -> a`), and a pin that steps around the cycle
  the current version closes is saved. The check reads each definition from the source the catalog
  runs, a definition source of your own and the code included. An agent built by a factory has no
  definition, so the check cannot see what it calls; the depth limit is the second line there.

A save returns `400`, and `POST /api/agents/validate` reports each finding with the path of
the entry:

| Code | Path | Meaning |
|---|---|---|
| `callable_agent_version_invalid` | `callableAgents[i].version` | The version is below 1, or the callee is defined in code |
| `callable_agent_version_not_found` | `callableAgents[i].version` | The callee has no such version |
| `callable_agent_duplicate` | `callableAgents[i].name` | The name is listed more than once |

The compile repeats the check, because the callee can be deleted after the caller was saved.
A numbering that goes on after a delete (see [Versions](#versions)) means version 3 of a
deleted and recreated callee never names the new agent's content, so the caller fails with
`Agent 'writer' pins callable agent 'researcher' to version 3, but the agent has no version
3` instead of running other text.

Before 1.0 the field was `callableAgentNames`, a list of names. An HTTP body that still
carries it is refused with `400` and the name of the new field, and a row stored before the
change reads back as entries with no version: nothing needs a migration, and a row takes the
new shape the next time it is saved.

## Run until the work is done

A single agent invocation answers once. `HarnessSettings.Loop` re-invokes the agent until a declared
stop criterion says the work is finished. See [Run an agent until the work is done](/concepts/agent-loops/).

## Read next

- [Runs and recording](/concepts/runs/) — inspect recorded status, events, tokens, and recording limits.
- [Tools, skills, and MCP](/concepts/tools/) — choose code tools, instruction skills, or remote MCP integration.
