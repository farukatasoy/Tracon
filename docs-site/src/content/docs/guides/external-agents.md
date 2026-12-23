---
title: Connect and expose agents
description: Consume MCP tools and context, or publish selected Tracon agents through MCP and A2A with explicit security boundaries.
---

Tracon supports three different external-agent directions. Keep them separate:

| Direction | Purpose | Registration | HTTP surface |
|---|---|---|---|
| MCP client | Bring remote tools, prompts, and resources into Tracon | `UseMcp()` | Managed through `/api/mcp-servers/*` |
| MCP server | Publish a Tracon agent as an MCP tool | `UseMcpServer()` | `/tracon/mcp` by default |
| A2A server | Publish an agent through the agent-to-agent protocol | `UseA2A()` | `/tracon/a2a/{agent}` by default |

```mermaid
flowchart LR
    accTitle: The three external-agent directions
    accDescr: As an MCP client Tracon calls remote servers to gain tools. As an MCP server and as an A2A server Tracon is called by outside callers, and each of those directions has its own allowlist, budget, and credential requirement.
    subgraph Inbound["Who can call your agents"]
        MCPC["MCP caller"] --> MCPS["UseMcpServer<br/>allowlist · run budget · ExternalInvoke key"]
        A2AC["A2A caller"] --> A2AS["UseA2A<br/>one agent card per exposed agent"]
    end
    MCPS --> AGENT["Your agent"]
    A2AS --> AGENT
    AGENT --> CLIENT["UseMcp<br/>discovery, refreshed on an interval"]
    CLIENT --> REMOTE["Remote MCP server<br/>tools · prompts · resources"]
```

The first direction expands what your agents can call. The other two expand who can
call your agents. They have different trust boundaries and must be enabled separately.

## Consume a remote MCP server

Add the non-AOT `Tracon.Mcp` package and register discovery:

```csharp
var tracon = builder.AddTracon()
    .UseOpenAI(builder.Configuration.GetSection(OpenAIProviderOptions.SectionName))
    .UsePostgreSql(connectionString)
    .UseMcp(options =>
    {
        options.RefreshInterval = TimeSpan.FromMinutes(5);
        options.ConnectionTimeout = TimeSpan.FromSeconds(30);
        options.MaxToolsPerServer = 100;
    });
```

`UsePostgreSql` comes from the `Tracon.PostgreSql` package, which the `Tracon` meta package does not include: `dotnet add package Tracon.PostgreSql --prerelease`.

Create server records through the console or management API. Only the configuration
key name is persisted; the credential value stays in your secret provider:

```json
{
  "endpoint": "https://mcp.example.com/mcp",
  "headerConfigurationKeys": {
    "Authorization": "Tracon:McpSecrets:ExampleToken",
    "X-Api-Key": "Tracon:McpSecrets:ExampleKey"
  }
}
```

```bash
dotnet user-secrets set "Tracon:McpSecrets:ExampleToken" "Bearer ..."
dotnet user-secrets set "Tracon:McpSecrets:ExampleKey" "..."
```

Each key name sits under `Tracon:McpSecrets:`, and a tenant other than the default one
uses `Tracon:McpSecrets:<tenant>:`. A credential in plain `headers` is refused with
`400` — see [credential headers](/getting-started/security/#credential-headers-are-declared-by-key-name).
The value is read on every connection, but a changed value does not reconnect by
itself: call the refresh endpoint below after rotating it.

Discovery is asynchronous and does not block startup. Refresh immediately after a
configuration change with `POST {prefix}/api/mcp-servers/refresh`. A server that
cannot be reached produces a warning; other servers continue. If the server was
listed before and its definition is unchanged, its last tool list is kept for
`StaleToolRetention` (15 minutes) after that listing, so one network blip does not
stop the agents that use it. After that the tools drop out, and an agent that names
one is refused until the server lists them again. A server that is edited, deleted
or disabled drops its tools at once.

An agent compiled against a tool also follows what the server says about it: when
a refresh lists a changed description or input schema, the next run compiles again
and the model sees the new definition.

### The MCP client security boundary

- Only HTTP and HTTPS transports are accepted. Tracon does not start MCP `stdio`
  processes on the host.
- Discovered tool names are `{server}_{tool}`. A code-defined tool with the same name
  wins, so a remote server cannot replace it.
- New MCP tools require approval by default.
- Discovery is tenant-scoped and limited to 100 tools per server by default.
- OAuth tokens live in memory by default, so plan for reauthorization after a process restart. With
  `Tracon:Mcp:OAuthTokenStore` set to `DistributedCache` they live, encrypted, in your `IDistributedCache` and
  survive a restart; see [MCP tools and OAuth across instances](/guides/mcp-across-instances/).

An agent can also receive static MCP resources through
`AgentDefinition.McpResourceUris`. Tracon adds them to every model call of the agent.
Each entry is `{server}:{uri}`. The limits are
64 KB per resource and 256 KB total. `UseMcp()` is required. The console's agent editor lists
them under **Advanced**, one server and resource URI per row. The resources reach the model as one
reference message, not as instructions, and a
[content guard](/concepts/governance/#content-guards) reads it as a document. See
[predictable MCP resources](/guides/context-and-memory/#add-predictable-mcp-resources).

### Show the progress of a long tool

When a tool of a remote server runs for a while, its server can report progress. Inside a
run, Tracon sends a `progressToken` with the call and records each report it keeps as a
`tracon.tool.progress` event: the console draws it on the tool's card while the call runs,
and the [run stream](/concepts/runs/#what-a-live-stream-shows-while-the-run-goes-on) and the
[AG-UI endpoint](/guides/ag-ui/#run-signals) send it live. The event carries the tool's name in
`toolName`, the call's identity in `toolCallId` and `progress: <n>/<total>` in `text`; its
payload holds `type` (`tool_progress`), `progress`, `total` when the server gave one and
`message` when it sent one (cut at 2 048 characters).

The server is not trusted. One call writes at most `MaxEventsPerCall` events (default 100), no
two closer than `MinInterval` (default 1 second); of the values that arrive in between, the last
one is written. A value that is not a finite number of zero or more, or that does not increase,
is dropped. With `RunRecording:RecordToolPayloads` off the numbers are recorded and the message
is not.

```csharp
builder.AddTracon()
       .UseMcp(o =>
       {
           o.ToolProgress.MaxEventsPerCall = 40;
           o.ToolProgress.MinInterval = TimeSpan.FromSeconds(2);
       });
```

Progress is on by default (`true`)<!-- claim:option McpToolProgressOptions.Enabled=true -->; set
`Tracon:Mcp:ToolProgress:Enabled` to `false` to send no token at all. With `Tracon:Mcp:EnableTasks`
on, a server that offers the MCP Tasks extension gets no token either, and its calls report
nothing: the extension has no progress notifications for a task, and a server that sends one from
inside a task can fail the call.

### Call long tools as tasks

A `tools/call` holds its request open until the tool answers. A client that speaks the
`2026-07-28` revision gets the response headers together with the result, so a proxy that
limits the time to the first byte cuts a long call, even one your own timeouts would allow.
The MCP Tasks extension removes the long request: the server answers at once with a task
id, and the client asks for the result with short `tasks/get` requests.

Turn it on for the client. It is off by default:

```csharp
builder.AddTracon()
    .UseMcp(options =>
    {
        options.EnableTasks = true;
        options.TaskTimeout = TimeSpan.FromMinutes(30);
    });
```

`Tracon:Mcp:EnableTasks` and the other `Tracon:Mcp` keys bind the same settings when you
pass the section to `UseMcp`. A server gets task calls only when it declares the
`io.modelcontextprotocol/tasks` extension and the connection speaks `2026-07-28` or later;
every other server is called as before. A server decides for each call whether to open a
task, so a tool that answers at once still answers at once.

While tasks are on, Tracon waits half of `ConnectionTimeout`, at most 30 seconds (and never
less than 5), for the server's answer to the connection's first request. A server that answers
later is spoken to with the older handshake, which cannot run tasks: its tools are then called
directly, with no error. `GET {prefix}/api/tools` shows which way a tool goes: the timeout of a
tool that runs as a task is `TaskTimeout`, and a direct tool has none of its own.

```mermaid
sequenceDiagram
    accTitle: A tool call run as an MCP task
    accDescr: Tracon calls the tool, the server answers with a task id, Tracon asks for the task's state until it completes, and the model receives the result as the tool's result.
    participant Model
    participant Tracon
    participant Server as MCP server

    Model->>Tracon: tool call
    Tracon->>Server: tools/call
    Server-->>Tracon: task id, pollIntervalMs
    loop until the task ends
        Tracon->>Server: tasks/get
        Server-->>Tracon: working
    end
    Tracon->>Server: tasks/get
    Server-->>Tracon: completed, with the result
    Tracon-->>Model: the tool result
```

The run waits for the task inside the tool call, and the model receives the same result a
direct call gives. Approval, authorization, argument validation and output limits apply as
they do to any tool. The remote server is not trusted to set how long Tracon waits:

| Bound | Setting | Default |
|---|---|---:|
| The whole tool call | `TaskTimeout`. Past it, the call ends with a tool timeout | 10 minutes |
| The request that opens the task | `Tracon:Tools:DefaultTimeout`, as for any tool | 30 seconds |
| Wait between two polls | the server's `pollIntervalMs`, held between `TaskMinPollInterval` and `TaskMaxPollInterval` | 1 to 30 seconds |
| One `tasks/get`, `tasks/update` or `tasks/cancel` | `ConnectionTimeout` | 30 seconds |
| Failed `tasks/get` requests in a row | fixed | 3 |
| Requests for input from one task | fixed | 10 |

The polls go through the same connection as every other request, with the same egress
guard, headers and response limit.

Tracon sends `tasks/cancel` when the run is cancelled, when the call reaches `TaskTimeout`,
and whenever it stops following a task before the task ended. The request does not hold up
the run. It also goes out when the connection the task was opened on closes: a changed,
disabled or deleted server, or a stopping host. Closing waits for it, no longer than
`ConnectionTimeout`, and the call then fails with a message that names the closed connection.
A refresh does not wait for that close: it publishes the new tool list first, and closes
connections side by side, so a server that does not answer delays no other server, tenant
or refresh. A stopping host waits for all of them together, not one after another.

A run cancelled while the server is still opening the task keeps the request for 5 more
seconds, so the task the answer names can be cancelled. Only then is the request cancelled,
so a tool that answers directly hears of the cancellation up to 5 seconds later, and a task
named after that runs until its time-to-live ends. The protocol's cancellation is a request,
not a guarantee: a server may finish a task anyway.

A task that asks for input suspends the run as `AwaitingInput`, the same way a direct call
does ([a server asks the user for input](/concepts/tools/#a-server-asks-the-user-for-input)).
Tracon cancels that task, and the answered turn calls the tool again, which opens a new one.

Three limits:

- A server that offers the extension is not asked for
  [progress](#show-the-progress-of-a-long-tool), not even for a call it answers directly.
- The process that runs the agent follows the task and stores nothing about it. If it stops,
  the remote task keeps running until its own time-to-live ends, and the run is closed only
  where [orphaned run recovery](/guides/background-work/#singleton-services-and-orphaned-run-recovery)
  is on (`Tracon:RunReconciliation:Enabled`), as for any interrupted run. The task id is
  written to the log.
- A server built with the MCP C# SDK cannot ask for input by ending the call with
  `input_required` inside a task: it fails the task with `MRTR and tasks cannot be composed`.
  Keep `EnableTasks` off for such a server.

## Publish agents as MCP tools

Choose the allowlist before the application is built, then map the management API
before the MCP endpoint:

```csharp
var tracon = builder.AddTracon()
    .UseOpenAI(builder.Configuration.GetSection(OpenAIProviderOptions.SectionName))
    .UsePostgreSql(connectionString)
    .UseMcpServer(options =>
    {
        options.ExposedAgents.Add("support");
        options.ToolNamePrefix = "acme";
        options.Budget = new AgentRunBudget
        {
            MaxDepth = 1,
            MaxTotalRuns = 4,
            MaxTotalTokens = 40_000,
        };
    });

var app = builder.Build();

app.MapTracon("/tracon", options =>
{
    options.AllowRemoteAccess = true;
    options.RequireRolePolicies = true;
});
app.MapTraconMcpServer();
```

No agent is exposed by default. `ExposeAllAgents` exists, but an allowlist is safer
for a catalog that operators can edit. Each MCP call creates a fresh run budget; the
default maximum depth is one, so an external caller cannot open an unbounded agent
tree.

The endpoint inherits the loopback, bearer, and authorization settings from
`MapTracon`. Remote exposure also requires at least one active, unexpired API key
with the exact `ExternalInvoke` scope. A static bearer token alone is rejected at
startup. Create the key before enabling remote access.

An exposed agent cannot contain an approval-required tool. A tool needs approval when its
registration sets `RequiresApproval`, when the function is already wrapped in
`ApprovalRequiredAIFunction` — the default of Microsoft Agent Framework's
`DockerShellExecutor.AsAIFunction()` — or when a code-defined
[approval policy](/concepts/governance/) is registered for its name: the policy can answer `Required` for any
call, so the tool counts even when the registration sets no flag. The application waits
until the catalog is queryable, checks the selected agents, and prevents MCP requests
from running if an approval boundary would be crossed. An external protocol caller
cannot act as the missing human. A tool that gains approval after the agent was exposed
is refused at the call, and the run closes `Failed` with the error type
`approval_unanswerable`: nobody can ever answer it, so it does not wait.

The skill tools follow the same rule. They are not in the tool registry: Microsoft Agent
Framework adds them when it builds the agent, and it makes all three ask for approval. An
exposed agent that names skills must set `Skills.DisableReadApproval` on its definition
(see [Approval of the skill tools](/concepts/tools/#approval-of-the-skill-tools)). Without it,
the host refuses to open the agent and the message names the agent and the setting. With it,
`load_skill` and `read_skill_resource` run. `run_skill_script` keeps its approval, so the check does
not count it; a model that calls it ends the run with `approval_unanswerable`, unless a standing
approval rule covers the tool.

The file tools of a [session workspace](/guides/context-and-memory/#give-an-agent-files-in-each-session)
are not in the registry either. The tools that change a file always ask for approval, so an exposed
agent may have a workspace only if it is read-only and asks for no approval to read:
`Workspace.ReadOnly` and `Workspace.DisableReadApproval` together. Any other workspace on an
exposed agent stops the host from opening it, and the message names the agent and the settings.

The check reads the catalog once, when the host starts, with no request in scope. An agent that you
save through the API after that is not checked, and neither is an agent that a callable agent
reaches. The run-time refusal is the boundary for those agents.

The check does not see a tool that an
[agent extension brings](/guides/any-maf-feature/#tools-that-an-extension-brings), because that tool is not in the
registry. Do not give an exposed agent an extension tool that asks for approval: nobody on an external surface can
answer it.

### Long-running calls as MCP tasks

By default, a `tools/call` for a published agent holds the connection open until the
agent finishes. A client that speaks the `2026-07-28` revision gets the response
headers together with the result, not before it, so a proxy that times out while it
waits for the first byte cuts a long call. Set `EnableTasks` to serve long-running calls
as MCP tasks instead: a task-aware client gets an immediate task id back, closes the connection, and polls
`tasks/get` for the result — useful when an agent's response can take longer than a
client is willing to keep a connection open. Another Tracon instance calls your agents
this way when it [turns tasks on](#call-long-tools-as-tasks) for its MCP client.

```csharp
.UseMcpServer(options =>
{
    options.ExposedAgents.Add("support");
    options.EnableTasks = true;
    options.TaskTimeToLive = TimeSpan.FromHours(2);
    options.TaskPollInterval = TimeSpan.FromSeconds(5);
});
```

`EnableTasks` is `false` by default: a client that never asks for the tasks
capability keeps getting today's immediate response either way. The task id is the
same id the run itself uses, so a task also shows up as an ordinary run in the
management API and cost reports. An agent that ends up needing approval never
surfaces as a task waiting on input — it is reported as a completed task carrying
the same rejection message the synchronous path returns, for the same reason an
approval-required tool cannot be exposed in the first place: an external protocol
caller cannot act as the missing human.

## Publish agents through A2A

A2A exposes a distinct identity and agent card for each selected agent:

```csharp
var tracon = builder.AddTracon()
    .UseOpenAI(builder.Configuration.GetSection(OpenAIProviderOptions.SectionName))
    .UsePostgreSql(connectionString)
    .UseA2A(options =>
    {
        options.ExposedAgents.Add("support");
        options.Budget = new AgentRunBudget
        {
            MaxDepth = 1,
            MaxTotalTokens = 40_000,
        };
    });

var app = builder.Build();

app.MapTracon("/tracon", options =>
{
    options.AllowRemoteAccess = true;
    options.RequireRolePolicies = true;
});
app.MapTraconA2A();
```

The invocation path is `/tracon/a2a/support`; its card is under
`/tracon/a2a/support/.well-known/agent-card.json`. The card's `description` and `version` are the
agent's catalog entry as of the request, so editing a stored agent changes the next card; an agent the
catalog does not hold gets its name as the description and version `1`. The card gives the interface as an
absolute URL (`supportedInterfaces[].url`), because a client outside the host, such as the
official A2A JavaScript SDK, builds its transport from that value as written. The URL is the
scheme, host and path base the request arrived on, so a host behind a reverse proxy has to
tell ASP.NET Core about it: run `UseForwardedHeaders` with `XForwardedHost` and `XForwardedProto`
(from the proxies you trust) and `UsePathBase` for a prefix the proxy removes, and set
`AllowedHosts` so the card cannot name a host you do not serve. Tracon reads no forwarding header
itself: a header the host does not honour changes nothing. The response is marked `Vary` on the
headers the address depends on, and `Cache-Control: private, max-age=300` keeps a cache shared between
callers from holding one caller's address. Measured with nginx 1.27 `proxy_cache`: a default cache honours
`private` and stores nothing; one told to ignore `Cache-Control` still keeps a separate entry for each
`Host` and `X-Forwarded-Host`, because it honours `Vary`; only a cache told to ignore both `Cache-Control`
and `Vary`, and keyed without the `Host`, hands one caller's address to another.

A2A names are frozen during service registration because the underlying hosting API
registers one server per name. The agent implementation is still resolved from the
catalog on every call, so updating a database definition changes later behavior, but
adding a new name requires an application restart and registration change. There is
no expose-all switch.

Tracon declares streaming, push notifications, and background A2A runs as
unsupported. A message is answered with a message, never with a task: since Microsoft
Agent Framework 1.29 the A2A server is message-only, and `tasks/get` and `tasks/cancel`
answer `UnsupportedOperation` (`-32004`). The same `ExternalInvoke`, approval, tenant,
and budget boundaries as the MCP server apply.

### A2A conversations

A message that carries a `contextId` continues a conversation. Tracon stores the
session of each conversation, so the agent sees the earlier turns of the same
`contextId`. A message without a `contextId` is a single turn: the response carries
a new `contextId` that the caller can send next.

A conversation belongs to the caller. Tracon stores it under the tenant, the agent,
the caller, and the `contextId`. A `contextId` is a handle, not a credential: a
caller that sends the `contextId` of another caller starts a new conversation and
cannot read or extend the first one.

| The request carries | The caller is |
|---|---|
| A signed-in user | That user. The user is read the way the audit trail reads its actor, so `Tracon:Audit:ActorClaimType` applies |
| An API key | That key |
| The static `AuthToken` | The installation |
| Nothing (loopback, no token) | The local operator. All such requests share one conversation space |

A signed-in user whose identity cannot be read is refused. Tracon does not move that
user into the local operator's space.

Keep these effects in mind:

- **Cost.** Each turn sends the whole history to the model, so the tokens per message
  grow with the conversation. Send a new `contextId` to start over.
- **Storage.** Every message Tracon answers leaves a session, also a message with no
  `contextId`: Tracon makes one up and the reply carries it. Session retention is off by
  default because a session is user data. Set a maximum age for the `sessions` target to
  bound the table; see [Retention defaults](/reference/configuration/#retention-defaults).
- **Parallel messages.** Two messages on one `contextId` at the same time cannot both
  be stored. One succeeds. The other fails and the caller receives a JSON-RPC
  internal error (`-32603`). Send the messages one after the other.
- **A streamed message the caller leaves.** The A2A library answers `SendStreamingMessage`
  and keeps its turn running after the caller has gone, then saves the session when the
  model answers. Tracon keeps the caller's tenant, key and user for that save, so the
  finished turn is part of the conversation like any other. The model call is not
  cancelled: a caller that leaves still pays for the turn. An `IsolationKeyProvider`
  of your own is asked once, when the request starts, and not again at that save, so it
  can read the request.
- **Refusals.** A call Tracon refuses reaches the caller as a JSON-RPC error with the
  code `-32603` and a text that says which refusal it is: the process is draining
  (retry shortly), the name has no agent in the catalog, the agent needs a parameter a
  message cannot carry (the text names it), or the turn stopped at a tool approval that
  no caller can answer. The texts name no configuration. Any other failure, such as
  two messages on one `contextId` at the same time, stays the bare `-32603` error;
  its cause is in the server log at `Error` level.
- **An agent that cannot be compiled.** A provider binding whose key has no value, or an
  egress policy that no longer allows the provider, answers `-32603` with a text of its
  own: `Agent '<name>' cannot be run: it could not be compiled (<error type>). This is a
  configuration error on the server and a retry will not succeed. (ref: <id>)`. The `ref`
  finds the full failure in the server log. The text never names the configuration key. An
  MCP tool call gets the same text as a tool error.
- **Session ownership.** When session ownership is on and
  `RequireAuthenticatedOwner` is `true`, a message whose identity Tracon cannot
  attribute is refused **before** the model is called, and so is a message that resumes
  a conversation another user owns. This matters when one API key speaks for several
  users: the key is one caller, the owner is the end user. Bind `IRunAttributionContext`
  to the identity pipeline, or an A2A caller cannot open a conversation.
- **A turn that needs an approval.** If a tool that needs approval reaches an exposed
  agent after startup, the turn ends with an error that says the caller cannot respond
  to an approval request, and it stays in the conversation; the call is recorded as
  declined, and the next message goes through.
- **The console.** A conversation is a session. The Sessions page lists it under the
  exposed agent, with an identity that starts with `a2a:`.

To store conversations somewhere else, register an `AgentSessionStore` keyed by the
agent name, or without a key; Tracon uses yours. To name the caller differently,
register an `IsolationKeyProvider` (namespace `Microsoft.Agents.AI.Hosting`; it was
`AgentIsolationKeyProvider` before Microsoft Agent Framework 1.29). Both types come from
Microsoft Agent Framework and are marked experimental there. A store of your own receives
two partitions on the key: `agentId`, the agent's name, and `isolation`, the caller. It must
accept both and keep the callers apart. Tracon's own stores check `agentId` against the agent
and keep it out of the stored identity, so a conversation stored before 1.29 stays addressable.
The framework's `IsolationKeyScopedAgentSessionStore` is internal since 1.29: to put a store
in front of Tracon's, write a `DelegatingAgentSessionStore` that adds the `isolation` partition.

Both surfaces are configured in code, never from the console:
`TraconMcpServerOptions` for the MCP server and `TraconA2AOptions` for A2A.
They do not carry the same settings.

`ExposeAllAgents` and `ToolNamePrefix` are **MCP-server settings only**:
`ExposeAllAgents` opts out of naming published agents one by one, and
`ToolNamePrefix` keeps the published tool names from colliding with another
server's. A2A has neither — its names are fixed at registration, which is why
there is no expose-all switch for it.

`ExposedSkills` and `ExposeAllSkills` are also **MCP-server settings only**.
They opt enabled skills from the tenant's catalog into the MCP Skills extension
(`skills/list`, `skills/get`, and `resources/read`); skill scripts are never
published over MCP. If `ExposedSkills` is empty and `ExposeAllSkills` is off,
no skill is exposed. A Tracon agent reads such a skill through
[`McpSkills`](/concepts/tools/#skills-from-an-mcp-server).

Left unset, `ToolNamePrefix` follows the installation's
[wire identity](/getting-started/security/#the-names-tracon-shows-on-the-wire): `tracon`, or `acme`
for `Tracon:Identity:Name = "acme"`. The same identity names the server in its MCP `serverInfo`
(version `1.0.0`, never the library's), unless your application sets `McpServerOptions.ServerInfo`
itself.

`Budget`, which bounds what an external caller may spend, is on both.

## Decide who may start an exposed agent

An `ExternalInvoke` key says the caller may use the exposed agents at all. A rule of
your own — this user may run this agent, that tenant may not — is your
`IRunAuthorizationHandler` (see
[Embedding: run and session authorization](/guides/embedding/#6--run-and-session-authorization)).
Every A2A message and every MCP `tools/call` that names an exposed agent is put to it
**before the run starts**, with the same question and the same fail-closed handling as
the management run endpoint: the tenant, the agent, the user your `IRunAttributionContext`
names, and `RunAccess.Start`. A refused call starts no run, calls no model and opens no run
row. A handler that throws refuses the call and is logged at `Error` level.

The attribution your `IRunAttributionContext` names is checked first, with or without a handler: a user
identifier over 200 characters, more than 8 labels, a label key over 64 characters or a value over 256 refuses the
call with the same sentence the management API answers with `400`, and the handler is not asked. Over A2A the
sentence reaches the caller as the text of the error; over MCP it is the text of a tool result with `isError` set.

| | The handler is told | A refusal reaches the caller as |
|---|---|---|
| A2A (`SendMessage`, `SendStreamingMessage`) | `SessionId` is the conversation's identity (it starts with `a2a:`) | The opaque `-32603` error every refusal on this surface is. The handler's reason and the cause are in the server log at `Error` level |
| MCP (`tools/call`) | `SessionId` is `null`: a tool call keeps no session | A tool result with `isError` set and the text `Run not authorized: ` followed by your reason, or `The run authorization check failed. Retry the request.` when the handler threw |

A call that asks for an MCP task is refused before the task exists: the caller gets the
error result at once and no task id. An MCP tool name that is not an exposed agent is
not put to the handler, and neither is a call that arrives while the process drains
(the drain refusal comes first).

An A2A refusal can leave an empty session behind: the library saves the conversation
of every call it handles, whatever the call ended in. The session holds no message of
the refused turn.

## Production checklist

- [ ] Expose only names whose input contract is safe for another system.
- [ ] Expect token use to grow with each turn of a `contextId`; decide how a caller starts a new conversation.
- [ ] Create a tenant-bound `ExternalInvoke` key and test revocation and expiry.
- [ ] If a key speaks for several users, bind `IRunAttributionContext` and `IRunAuthorizationHandler`: both protocols ask the handler before a run starts.
- [ ] Keep approval-required and high-impact tools out of exposed definitions.
- [ ] Set `Skills.DisableReadApproval` on every exposed agent that names skills, and keep script
      skills off exposed agents.
- [ ] Give an exposed agent no session workspace, or a read-only one with `Workspace.DisableReadApproval`.
- [ ] Set token, depth, and child-run budgets for externally initiated work.
- [ ] Terminate HTTPS at a trusted proxy and preserve the request path.
- [ ] Alert on external run error rate, token use, latency, and rejected credentials.
- [ ] Test catalog availability when migrations are applied outside the process.

MCP server and A2A routes are protocol surfaces, not management endpoints. They do
not appear in the generated OpenAPI operation count. Their runs still use the normal
recording, tenancy, trace, cost, quota, and audit infrastructure.

## Read next

- [Tools, skills, and MCP](/concepts/tools/) — the other direction: consuming an MCP server rather than publishing one
- [Securing the endpoints](/getting-started/security/) — bind exposed agents to authentication, tenant scopes, and execution limits
- [Compatibility matrices](/reference/compatibility/) — which protocol revisions and transports are supported
