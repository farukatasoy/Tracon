---
title: Context and memory
description: Control conversation history, compaction, working memory, MCP resources, and persistent knowledge without mixing their responsibilities.
---

“Memory” is not one store. Tracon separates conversation continuity, context
budgeting, working state, fixed resources, semantic knowledge, what one user told
an agent before, and the files an agent keeps during one conversation. Choose each layer
for the question it answers.

## Mental model: seven different jobs

| Layer | Question it answers | Main API |
|---|---|---|
| Session history | What did this conversation already say? | `AgentRunRequest.SessionId` |
| Compaction | Which old context still fits in the next model call? | `CompactionSettings` |
| Working memory | What files, todos, or text should this agent manage during work? | `MemorySettings` |
| MCP resources | Which fixed remote resources enter every run? | `AgentDefinition.McpResourceUris` |
| Knowledge search | Which durable external facts are relevant to this question? | `MemorySettings.EnableVectorSearch` |
| Conversation memory | What did this user tell this agent in an earlier session? | `MemorySettings.EnableConversationMemory` |
| Session workspace | Which files does this agent write and edit during this conversation? | `AgentDefinition.Workspace` |

```mermaid
flowchart LR
    accTitle: Agent context assembly
    accDescr: Session history is compacted, then combined with working memory, fixed MCP resources, knowledge results, the user's conversation memory, and the file tools of the session workspace before the model request.
    Q["Run request"] --> H["Session history"]
    H --> C["Compaction"]
    W["Working memory"] --> X["Model context and tools"]
    R["MCP resources"] --> X
    K["Knowledge search tool"] --> X
    U["Conversation memory"] --> X
    F["Session workspace"] --> X
    C --> X
    X --> M["Provider model"]
```

A session preserves continuity. Compaction reduces what the model sees. It does not
delete the persisted run record. File memory and knowledge search add capabilities; they
do not replace session history.

These layers all shape what already made it into the conversation. A tool's
[output size limit](/concepts/tools/#output-size-limit) works earlier, at the source:
it bounds a single tool result before that result ever becomes context to compact. The
two are complementary, not competing — a tool limit caps one call's contribution,
compaction manages the accumulated history afterward.

## Session history starts with `sessionId`

A run with no `sessionId` is sessionless. The next request does not receive its chat
history. Reuse a session id when turns must build on each other:

```bash
curl -N -X POST http://localhost:5081/tracon/api/agents/research/run \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"sessionId":"case-4182","message":"Summarize the customer request."}'

curl -N -X POST http://localhost:5081/tracon/api/agents/research/run \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"sessionId":"case-4182","message":"Now list the unresolved questions."}'
```

Without a SQL package, session history is in memory. `UsePostgreSql()`,
`UseSqlServer()`, or `UseSqlite()` replaces it with the corresponding durable store.

## Add compaction and working memory

Compaction and memory work on a plain chat agent. A `HarnessSettings` value is not
required. Add the harness only when you also need its execution policy.

```csharp
tracon.AddAgent(new AgentDefinition
{
    Name = "research",
    Instructions = "Investigate the request. Keep a concise evidence trail.",
    Model = new ModelBinding
    {
        Provider = OpenAIProviderNames.ChatCompletions,
        Model = "your-current-model-name",
        MaxOutputTokens = 2_048,
    },
    Harness = new HarnessSettings
    {
        MaxContextWindowTokens = 64_000,
        MaxOutputTokens = 2_048,
        MaximumIterationsPerRequest = 12,
        HarnessInstructions = "Update the todo list before the final answer.",
    },
    Compaction = new CompactionSettings
    {
        Strategy = CompactionStrategyKind.Pipeline,
        TriggerTokens = 48_000,
        MinimumPreservedTurns = 3,
        MinimumPreservedGroups = 6,
        SummarizationModel = new ModelBinding
        {
            Provider = OpenAIProviderNames.ChatCompletions,
            Model = "your-lower-cost-summary-model",
            MaxOutputTokens = 1_024,
        },
    },
    Memory = new MemorySettings
    {
        EnableFileMemory = true,
        EnableTodo = true,
        EnableTextSearch = true,
    },
});
```

The compiler checks conflicts before the run. For example, it rejects
`Memory.EnableFileMemory = true` together with `Harness.DisableFileMemory = true`.
The same rule applies to compaction and todo tracking, to `SkillNames` together
with `Harness.DisableAgentSkillsProvider = true`, and to
`Harness.EnableWebSearch` together with `Harness.DisableWebSearch`.

A harness does not add file memory, skills or web search on its own. File memory
needs `Memory.EnableFileMemory`, skills need `SkillNames`, and web search needs
`Harness.EnableWebSearch`. The harness never reads skills from the server's working
directory and never writes memory files there.

The provider bills each call of the harness's web search. Set
`Tracon:Pricing:HostedTools:{provider}:WebSearch:PerCall` and the calls join the run's cost, the budget,
the quota, and the `run.completed` webhook, as the calls of a [hosted tool](/guides/hosted-tools/) do. An
agent cannot also select a registered hosted web search: the model would receive two.

## Choose a compaction strategy

| Strategy | What it does | Required input |
|---|---|---|
| `None` | Sends no compaction policy | None |
| `SlidingWindow` | Drops the oldest turns | At least one trigger |
| `Truncation` | Truncates excluded message groups | At least one trigger |
| `ToolResult` | Shortens tool-call and tool-result groups | At least one trigger |
| `Summarization` | Replaces older groups with a model summary | At least one trigger |
| `ContextWindow` | Evicts or truncates against a known window | `MaxContextWindowTokens` |
| `Pipeline` | Runs ToolResult, then SlidingWindow, then Summarization | At least one trigger |

`TriggerTokens`, `TriggerMessages`, and `TriggerTurns` are combined with **OR**. The
first threshold reached starts compaction. `ContextWindow` manages its own trigger and
does not require one of those fields.

Defaults are explicit:

| Setting | Default |
|---|---|
| `CompactionSettings.Strategy` | `None` |
| `MinimumPreservedTurns` | 2 |
| `MinimumPreservedGroups` | 4 |
| `ContextWindow.MaxOutputTokens` | Agent model limit, then 4096 |
| `ContextWindow.ToolEvictionThreshold` | 0.5 |
| `ContextWindow.TruncationThreshold` | 0.7 |
| Summarization prompt | MAF default |
| Summarization model | Agent setting, then application `UtilityModel`, then the agent model |

### Move the context-window thresholds

`ContextWindow` acts at two shares of the window. At `ToolEvictionThreshold` it drops old
tool results. At `TruncationThreshold` it removes the oldest messages.

```json
"compaction": {
  "strategy": "ContextWindow",
  "toolEvictionThreshold": 0.4,
  "truncationThreshold": 0.8
}
```

Each value is greater than 0 and at most 1. The truncation threshold is not below the
eviction threshold, and an unset value counts as the default in that comparison: setting
only `toolEvictionThreshold` to 0.8 is refused, because truncation would start at 0.7. A
threshold on another strategy is refused too. The save and the validation endpoint answer
`invalid_compaction_threshold` or `compaction_threshold_without_context_window`.

:::caution[No compaction can become a run failure]
When `Compaction` is absent or uses `None`, Tracon sends no compaction strategy.
A long session eventually exceeds the provider's context window. Set a measured
trigger below the real model limit and leave room for output and tool results.
:::

MAF currently marks its compaction and `AgentFileStore` APIs as evaluation features.
Tracon keeps the integration in one compiler boundary, but you should still test
context behavior when upgrading MAF packages.

## Check a prompt against the context window before running it

The pre-flight check is `TraconPreflightOptions`, bound from
`Tracon:Preflight`. It is off until `Enabled` is set, and `ReserveRatio` decides
how much of the window is held back for the answer.

`ContextWindowTokens` on a catalog `ModelDescriptor` powers two features:
derivation for `ContextWindow` compaction, and an optional pre-flight check on
`POST /api/agents/{name}/run` that rejects an oversized prompt **before** any
provider is called.

```json
{
  "Tracon": {
    "Preflight": {
      "Enabled": true,
      "ReserveRatio": 0.2
    }
  }
}
```

`Preflight.Enabled` is off by default: a wrong estimate stops a run that
would have succeeded, and that risk needs an explicit opt-in.
A long session is sent to the model whole: a session of 20 000 messages put 1.4 MB into every request.
Tracon sets no byte limit of its own on a request, because a byte count knows nothing of the model's
window and would be too tight for one model and too loose for the next. The pre-flight check and
[compaction](#choose-a-compaction-strategy) bound it by the window; turn them on for sessions that grow.
`ReserveRatio` (default `0.2`, from `0` to `1`) sets aside a share of the window for the answer;
a prompt estimated above the remaining budget returns `400` with the counted
and allowed token numbers, and no provider is contacted.

The count is **approximate** — it uses a single fixed OpenAI encoding
regardless of the bound provider, because Anthropic and Google publish no
equivalent offline tokenizer. Diagnose the estimate for any agent, independent
of whether the check is enabled, with:

```bash
curl -X POST "http://localhost:5081/tracon/api/agents/support/estimate" \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"message":"..."}'
```

`contextWindowTokens` and `allowedPromptTokens` come back `null` when the
agent's model is not in the catalog — a missing catalog entry is never treated
as a rejection, since there is nothing to compare the prompt against.

## Understand the memory flags

All `MemorySettings` flags default to `false`.

`EnableFileMemory` adds MAF file memory, on a plain agent and on a harness agent
alike: without it a harness agent has no file memory. On a plain agent, `EnableTodo` adds todo
tracking. A harness already keeps todo tracking on unless
`Harness.DisableTodoProvider` is true. `EnableTextSearch` searches the registered
`AgentFileStore`. The default file store is in memory. `UsePostgreSql()`,
`UseSqlServer()`, or `UseSqlite()` replaces it with the corresponding persistent SQL
file store.

### Search files before each turn or on demand

`TextSearchTime` decides when the text search runs:

| Value | What the model gets |
|---|---|
| `BeforeEachTurn` (default) | The search runs before every turn, with the turn's messages as the query. The results arrive as context |
| `OnDemand` | A tool named `search_files`. The model decides when to search and writes the query |

```csharp
tracon.AddAgent(new AgentDefinition
{
    Name = "librarian",
    Instructions = "Answer from the files. Say so when they do not hold the answer.",
    Model = new ModelBinding
    {
        Provider = OpenAIProviderNames.ChatCompletions,
        Model = "your-current-model-name",
    },
    Memory = new MemorySettings
    {
        EnableTextSearch = true,
        TextSearchTime = TextSearchTime.OnDemand,
        TextSearchCitationsPrompt = "Name the file each fact comes from.",
    },
});
```

The on-demand tool runs through the same tool chain as a tool you register in code: the
tenant [tool policy](/concepts/tools/#per-tenant-tool-policy), your authorization handler,
the argument validator, the run's budget, the tool timeout and the output limit apply, and
each call is a `ToolInvoking` and a `ToolInvoked` event. Its effect is `Read`: the search
reads the agent's own files. An agent with another tool named `search_files` does not compile.

`TextSearchCitationsPrompt` follows the results, in both timings, and asks the model to cite
them. Unset, the framework's own instruction applies. The text reaches the model as written.
Both settings need `EnableTextSearch`; without it the definition is refused with
`text_search_settings_without_text_search`.

`EnableVectorSearch` is different. It adds the code-defined `search_knowledge` tool
over a persistent semantic knowledge base that you loaded. It does not remember
conversations. The tool runs through the same tool chain as a tool you register in code.
See [Knowledge and RAG](/guides/knowledge/).

`EnableConversationMemory` remembers what one user said to this agent in earlier
sessions. It needs setup in code. See
[Remember a user across sessions](#remember-a-user-across-sessions).

The console agent editor exposes harness settings and modes, all compaction strategies and
the context-window thresholds, file memory, todo tracking, text search with its timing and
citation instruction, conversation memory (one box and the search choice), the session
workspace (three boxes), and knowledge search with its collection. Its **Advanced** group lists
static MCP resources. It does not currently expose the search limit of conversation memory. Set
that through code or the management HTTP API.

### Manage an agent's file memory

The file memory is one directory of the file store, `{tenant}/{agent}/`. It carries no user.
Every session and user of a plain agent reads the same files, so what one user told the agent
can reach another user. A [harness](/concepts/agents/) agent gives each session a folder of its
own inside the directory, so its memory tools do not read another session's files. With
[text search](#search-files-before-each-turn-or-on-demand) on, a search reads the whole
directory and can return a file of another session. No deletion of a session, a data subject or
an agent reaches the directory, and neither does retention. The files your application puts
there for search belong to it too.

An administrator lists, reads and erases the directory over HTTP. The three endpoints need the
`Admin` policy, and an API key needs the `AgentsAdmin` scope:

| Endpoint | What it does |
|---|---|
| `GET /api/agents/{name}/file-memory?skip=0&take=100` | Lists the paths, sizes and last changes, with the number of files and bytes of the whole directory |
| `GET /api/agents/{name}/file-memory/file?path=notes.md` | Returns one file as a text attachment |
| `DELETE /api/agents/{name}/file-memory` | Deletes every file and answers `{ "deletedFiles": n }` |

```bash
curl 'http://localhost:5081/tracon/api/agents/support/file-memory'
curl 'http://localhost:5081/tracon/api/agents/support/file-memory/file?path=notes.md'
curl -X DELETE 'http://localhost:5081/tracon/api/agents/support/file-memory'
```

- The erasure takes the whole directory. There is no delete of one file: the model reads an
  index of its files (`memories.md`) that only the framework rebuilds, so the index would go
  on naming a deleted file.
- It works after the agent is deleted. Use the old name.
- It does not stop a run. A run of the agent that is in progress can write again, so cancel it
  or wait for it first when nothing may remain.
- An [audit entry](/concepts/governance/#what-is-guaranteed-to-be-written)
  (`agent.file-memory.erased`, with the agent and the number of files) is written before the
  first file is deleted. If it cannot be written, nothing is deleted. Reading a file writes no
  audit entry.
- The SQL file stores delete the directory in one statement. A file store you bring is walked
  file by file, so an erasure that fails part way leaves some files; repeat the call to finish it.
- An agent whose name is not a directory of its own gets no file memory and no text search: a name
  that holds `/` or `\`, ends with a space, or starts with `~workspace` in any letter case or
  Unicode form. Saving such a definition answers `400`, and an agent defined in code does not
  compile. Before this rule, the files of `support/v2` lay inside the directory of `support`; if
  you had such an agent, they are still there. They are listed, read and erased as files of
  `support` once no agent has the longer name. Move or delete them in your file store.
- The default in-memory store and the SQL stores keep `acme` and `ACME` apart. A file store you
  bring that ignores letter case, such as one on a macOS or Windows disk, does not: two agents
  whose names differ only in case share one directory there. Give them different names.
- A directory that can hold another agent's files answers `409` on all three endpoints, and
  nothing is read or deleted. That is so for an agent whose name is this one followed by `/`
  (one defined in code, such as `support/v2` under `support`), and, with a file store other than
  the SQL ones, for a name that differs only in letter case or Unicode form, or reaches the
  directory through `\`. The answer names that agent: rename or delete it, or handle the files
  in your file store.
- A file store other than the SQL ones can open one directory under several spellings, as a disk
  that ignores letter case or Unicode form does. A directory it keeps under another spelling
  counts as the agent's only when an agent has exactly the name asked for; otherwise, and when
  the agent's own directory is empty while that one is not, the answer is `409` and names it. An
  empty answer means the store keeps no directory it could read as this name. With invariant
  globalization the server cannot compare composed and decomposed letters, so it can also answer
  `409` for a different name with letters outside ASCII.
- The endpoints answer `400` for a name that holds `/`, `\` or `%2F`, ends with a space, or
  starts with `~workspace` in any letter case or Unicode form; with such a store, also for a name
  that ends with `.`. To remove the file memory of such an agent, delete its `{tenant}/{agent}/`
  directory in your file store yourself.
- When the server cannot read every agent, it answers `503` and reads and deletes nothing.
- With [content protection](/concepts/governance/#content-protection) on and the key missing,
  the erasure still works, and a read answers `500`.

The console lists the files on the agent's page and offers **Erase file memory** there.

## Remember a user across sessions

A session keeps one conversation. Conversation memory keeps what a *user* said, and
gives it to the same agent in a later session. Ada tells the agent her favourite
colour in one session. In a new session, the agent finds that message and answers
"teal".

Two switches turn it on. Both are off by default.

1. **Setup, once, in code.** Register a `Microsoft.Extensions.VectorData.VectorStore`
   in the service collection, and call `UseConversationMemory`:

   ```csharp
   builder.Services.AddSingleton<VectorStore>(provider => new PostgresVectorStore(
       connectionString,
       new PostgresVectorStoreOptions
       {
           EmbeddingGenerator = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
       }));

   builder.AddTracon()
       .UseConversationMemory(options => options.VectorDimensions = 1536);
   ```

   `VectorDimensions` is the vector size of your embedding model. `CollectionName`
   defaults to `tracon_conversation_memory`. The store belongs to your application:
   you choose the connector, register it as a singleton, and the store turns each
   message into a vector with its own embedding generator. Tracon never creates a
   store and never calls the embedding model.

2. **A definition that asks for it.**

   ```json
   {
     "memory": {
       "enableConversationMemory": true,
       "conversationMemorySearch": "BeforeEachTurn",
       "conversationMemoryMaxResults": 3
     }
   }
   ```

If a definition asks for memory and the application has not done step 1, the agent
does not compile. The error names the missing call or the missing `VectorStore`.

### Who the memory belongs to

A record carries the tenant, the agent, the user, and the session it came from. A
search looks at the tenant, the agent, and the user, not the session. This is why a
new session still finds the old one.

| A run… | Memory |
|---|---|
| has a user and a session | reads and writes |
| has no user (an anonymous run) | neither reads nor writes |
| has no session id | neither reads nor writes — a record with no session could not be deleted with its session |
| is an agent step of a workflow | reads; writes once the workflow's run is recorded |
| belongs to another tenant, agent, or user | never sees the record |

The user is the one your [run attribution](/concepts/governance/) resolves, never a
field in the request body. Name a `sessionId` in the request; a request without one
opens no session and remembers nothing.

A sub-agent and a queued run remember for the same user and session as the run that
started them. An agent step of a [workflow](/concepts/workflows/) remembers for the user of
the workflow run and under the workflow's `sessionId`. That id never gets a session record:
the workflow's own run records carry it, and session delete, retention and a data subject
erasure find the step's records through them (see [Deleting memory](#deleting-memory)). So
a step searches at once, but it writes only after the workflow's run is in the run store. If
the store could not write that run, the workflow still runs, and its steps remember nothing.
A workflow step never creates a session record.

A user with the same `sessionId` as another user keeps a separate memory. Tracon
reads the scope from the run on every call, not from the session, so the first user
to name a session does not decide the scope for the next one.

The agent in the scope is the agent's name. Delete a stored agent and create it again under
the same name, and it reads what its users said to the old one; another user or another tenant
still reads nothing. See [a name is the agent's identity](/concepts/agents/#versions).

### What is stored, and when it is searched

Tracon stores the text of the user's messages and of the agent's answers. It does not
store tool calls, tool results, or messages another provider added to the request.
The agent's own earlier answers are stored too, so an answer such as "I do not know
that yet" can come back in a later search.

`conversationMemorySearch` decides when the search runs:

| Value | Behavior |
|---|---|
| `BeforeEachTurn` (default) | Searches with the user's message before each turn, and adds what it finds as a message under a *Memories* heading. |
| `OnDemand` | Offers the model a tool named `search_conversation_memory`. The model decides when to search and what to ask for. |

`conversationMemoryMaxResults` limits one search to 1–20 records. The default is 3.
The `OnDemand` tool is not part of the agent's `ToolNames`: it needs no approval, and
it reads only the scope of the run that calls it. A tool of the agent with the same
name fails the build.

The tool runs through the same chain as a tool you register in code. Your
[authorization handler](/guides/embedding/#which-tools-reach-the-tool-authorization-handler)
is asked first, with the effect `External`: the text of the query reaches the embedding
model of your vector store. Your argument validator and the tool timeout apply, and a run
whose [budget](/guides/reliability/#a-spent-budget-stops-a-tool-call-from-starting) is spent
does not start the search. A handler that denies `External` calls therefore also closes this
search, and the model reads your reason as the result.

### Deleting memory

The records are a copy of the session's content, so they go when their session goes:

- `DELETE /api/sessions/{id}` deletes the records first, then the session. If the
  store cannot delete, the request fails and the session stays, so a repeat request
  finishes the work.
- A [data subject erasure](/concepts/data-subject-rights/) deletes the
  records of the subject's sessions inside the erasure. A preview counts them under
  `conversation_memory`, and an export lists them.
- The [retention](/concepts/governance/#retention) policy for sessions deletes the
  records of an expired session before the session row.

All three begin at the session's record, so a run writes that record before it remembers
anything in a new session. A workflow's session is the exception: it has no record, and the
workflow's runs take its place. See
[Delete what a workflow kept](/concepts/sessions/#delete-what-a-workflow-kept). If another request opened the same session first, or session
ownership is on and no user can own the new session, the run keeps its answer and does not
remember that turn. A record that is never written would leave records that none of these
can find.

Two things do not delete the records:

- **Deleting the agent deletes nothing.** `DELETE /api/agents/{name}` removes the definition
  and leaves the records, and an agent created again under the same name reads them. Delete
  the sessions or erase the data subject first if the new agent must start clean.
- **A data subject erasure and retention do not reach the file memory.** They delete the
  conversation memory and the workspace files of sessions. The agent's file memory belongs to
  its name, not to a session, and goes only when an administrator
  [erases it](#manage-an-agents-file-memory).

The store can keep data for its own reasons, such as backups. Tracon cannot delete
that.

### Failures, cost, and limits

- If the store is down when a run starts, the run goes on without memory and the
  framework logs the error. If it is down when the run ends, the run's answer is
  kept and the messages are not remembered. Memory is context, not the answer.
- The records hold the text of the messages in plain text, in your store. The
  [content protection](/getting-started/security/) that encrypts session tables does not
  reach them. Protect the store, its backups and its table permissions the way you protect
  the messages themselves.
- The store embeds each message. That model call is not on the run's usage and cost.
  Check the cost with your embedding provider.
- Search quality, and whether the filter on tenant, agent, and user is applied at
  all, belong to the connector. Test that two users do not see each other's records
  before you rely on it.
- **Check the connector against the abstractions version.** The Microsoft Agent
  Framework needs `Microsoft.Extensions.VectorData.Abstractions` 10.10 or newer.
  Connectors built against an older version, such as the
  `Microsoft.SemanticKernel.Connectors.*` packages (1.74 preview), call a member
  that no longer exists. NuGet raises no warning, and the failure is a
  `MissingMethodException` in the log at run time, with the agent answering without
  memory. `CommunityToolkit.VectorData.*` 1.0 connectors work.
- The vector store is not AOT-analyzed by Tracon. Tracon's own code and the framework
  provider publish with no Native AOT warning; your connector has its own result.

## Give an agent files in each session

The agent file memory above belongs to the agent and outlives its sessions.
A session workspace is the opposite. It is a private file area that belongs to **one
session** of one agent. The agent lists, reads, searches, writes, edits and deletes
files there, and when the session goes, the files go with it. Use it for a draft the
user and the agent work on during one conversation, not for what the agent should know
tomorrow.

Turn it on in the definition. It is off by default.

```json
{
  "workspace": {
    "enabled": true,
    "readOnly": false,
    "disableReadApproval": false
  }
}
```

The agent gets the eight `file_access_*` tools of the Microsoft Agent Framework. The
framework supplies them, and Tracon runs each one through the same chain as a tool you
register in code: your authorization handler, argument validation, the tool timeout, and
the approval step.

| Tool | Does | Asks for approval |
|---|---|---|
| `file_access_ls`, `file_access_read`, `file_access_read_lines`, `file_access_grep` | list, read and search | yes, unless `disableReadApproval` is true |
| `file_access_write`, `file_access_replace`, `file_access_replace_lines` | write and edit | always |
| `file_access_delete` | delete | always |

There is no setting that turns the approval of the tools that change a file off. With
`readOnly` the four tools that change a file are not offered at all. A "remember this
choice" approval rule works for one tool at a time, as it does for every tool.

### Whose files they are

A workspace is private to the tenant, the agent and the session. A second session of the
same agent starts with an empty workspace. Another agent in the same session has a
workspace of its own. The agent's [file memory](#understand-the-memory-flags) is a
different area: a text search of the file memory does not find a workspace file, and
the workspace tools do not see the file memory.

| A run… | Workspace |
|---|---|
| names a `sessionId` | has one |
| names no session | has none: the agent is offered no file tool |
| is an agent step of a workflow | has the workflow's, once the workflow's run is recorded; before that, none |
| belongs to another tenant, agent or session | never sees the files |

An agent step of a workflow keeps its files under the workflow's `sessionId`, so the same
agent, called directly with that `sessionId`, sees the same files. A write in a step asks for
approval like any other write: the workflow waits for input, and the
[answer](/concepts/workflow-answers/#a-tool-that-asks-for-approval) continues the work in a
new run. The run that asked stays `AwaitingInput`, because it can be answered again; this
matters when you [delete the session](/concepts/sessions/#delete-what-a-workflow-kept).

The agent in the key is the agent's name. Delete a stored agent and create it again under the
same name, and it continues its sessions and sees their files.

The file memory belongs to the agent name. It sits under `{tenant}/{agent}/` in the file store,
shared by every session and user of a plain agent. Deleting a session, a
[data subject erasure](/concepts/data-subject-rights/) and the
[retention](/concepts/governance/#retention) of sessions delete workspace files, not file
memory. Deleting the agent deletes neither. An agent created again under the same name reads
the file memory of the old one. To start clean, use another name, or
[erase the file memory](#manage-an-agents-file-memory).

A path leaves the workspace through nothing: a path with `..`, a rooted path, or a path
over 400 characters is refused, and the model reads the reason as the result of the
call. The path in the store, which holds the tenant and a key made from the session, is
never shown to the model.

### Limits

A write is refused when it would pass a limit. The model reads "Workspace quota
reached" and the run goes on, so the agent can delete a file or write less.

| Setting (`Tracon:Workspace`) | Default | Limits |
|---|---|---|
| `MaxFileBytes` | 256 KiB | one file |
| `MaxSessionBytes` | 5 MiB | all the files of one session |
| `MaxTenantBytes` | 500 MiB | all the workspaces of one tenant |

A file counts its content and also 1 KiB for its row, in the limit of the session and of
the tenant: a model that writes thousands of empty files reaches the limit instead of
filling your table. The limits are soft: two writes at the same moment can pass a limit by
one file. A size is the UTF-8 bytes of the text, on every store and with or without content
protection: the same setting holds the same text on PostgreSQL, SQL Server and SQLite. The SQL
stores keep the size of each file in its row, so a size check reads no content. A file written by
an earlier version has no size yet; the first size check of its workspace reads it once and records
it. The defaults are starting values, not measured ones: set them for the text your agents write.
The default store is in memory and loses the files when the
process restarts; use a SQL provider for a workspace that must last. With a custom
`AgentFileStore`, a size check reads every file under the prefix, and deleting a session lists the
workspace directory outside any run: a store that only works inside a run (a wrapper around the SQL
store, for example) makes `DELETE /api/sessions/{id}` fail, and the session stays. Tracon does not
turn a failed listing into "nothing to delete", because the erasure would then tell the audit trail
that files were deleted that were not.

`GET /api/sessions/{id}/workspace` shows how much of each limit a session uses, counted the
same way a write is checked; see the next section.

### See what a session's workspace holds

Two read-only endpoints show the files the agents of a session wrote. They take the Reader
role and the `runs:read` scope of an API key, they stay inside the caller's tenant, and they
follow [session ownership](/concepts/sessions/#session-ownership) like
`GET /api/sessions/{id}`: another user's session answers `404`, byte for byte the same as a
session that does not exist. A workflow's session has no session record, and its files are
listed too.

```bash
# The files and the quota they use
curl -s -H "Authorization: Bearer $TOKEN" \
  "https://your-host/tracon/api/sessions/$SESSION/workspace?skip=0&take=100"

# The text of one file
curl -s -H "Authorization: Bearer $TOKEN" \
  "https://your-host/tracon/api/sessions/$SESSION/workspace/file?agent=drafter&path=notes%2Fplan.md"
```

| Field of the listing | Holds |
|---|---|
| `files[]` | One page of files: `agent` (whose workspace holds it), `path`, `bytes` and `updatedAt`. Ordered by agent, then by path, both compared ordinally |
| `totalFiles` | The number of files in the whole workspace, for paging. `take` is 100 by default; a value over 500 is cut to 500, not refused |
| `usage.sessionFiles`, `usage.sessionBytes`, `usage.maxSessionBytes` | What the session uses against `MaxSessionBytes`: the UTF-8 bytes of each file's text and 1 KiB for each file |
| `usage.tenantBytes`, `usage.maxTenantBytes` | The same for every workspace of the tenant. `tenantBytes` is `null` when session ownership is on and the caller does not satisfy its `ManagementPolicy`, because the total counts what other users keep |
| `usage.maxFileBytes` | The limit of one file |

`bytes` of a file is the UTF-8 bytes of its text, without the 1 KiB, so the files of a
listing add up to less than `usage.sessionBytes`.

The file endpoint answers the text as `text/plain; charset=utf-8`, with
`Content-Disposition: attachment` and `X-Content-Type-Options: nosniff`: the file is model
output and may hold HTML, so a browser downloads it instead of showing it. A file name
outside ASCII travels in `filename*`. With content protection on, the text comes back as
the agent wrote it. `RecordToolPayloads` does not apply: it decides what the run record keeps,
and these files are not the run record. If the files must not be kept, turn the workspace off.

- **Encode `agent` and `path`.** In a query string a `+` reads as a space, so `a+b.txt`
  sent as it is asks for `a b.txt`. Send `%2B` (`encodeURIComponent` in JavaScript,
  `Uri.EscapeDataString` in .NET).
- **A bad `agent` or `path` answers `400` before the session is looked up**, the same for
  every session, and the answer does not repeat the value: a `.` or `..` segment, a control
  character, an `agent` with a `/`, or a path longer than the store keeps.
- **A file that is not there answers `404` `Workspace file not found`**; a session you cannot
  read answers `404` `Session not found`. A store that cannot answer gives `503`.

Nothing here writes or deletes a file. A file goes with its session (next section).

### Deleting a workspace

The files go when their session goes:

- `DELETE /api/sessions/{id}` deletes the files, then the session.
- A [data subject erasure](/concepts/data-subject-rights/) deletes the files
  of the subject's sessions inside the erasure. A preview counts them under
  `session_workspace`, and an export lists them with their path and content.
- The [retention](/concepts/governance/#retention) policy for sessions deletes the files
  of an expired session before the session row.

All three begin at the session's record, so the first file an agent keeps in a new session
also writes that record, before the file. An agent step of a workflow writes no record: the
workflow's runs anchor its session, and the step gets the file tools only after the
workflow's run is recorded. See
[Delete what a workflow kept](/concepts/sessions/#delete-what-a-workflow-kept). A run that fails right after it wrote a file
(a provider outage, a stopped request) therefore leaves a session that these three can
find, not files under a session that does not exist. If another request opened the same
session first, or session ownership is on and no user can own the new session, the write is
refused and the model reads that as the result of its tool.

What the agent wrote may hold personal data, in plain text in your file store (the
[content protection](/getting-started/security/) of the SQL provider encrypts the file
column when you turn it on). The content a tool wrote or read also appears in the run record
and in a pending approval (`RecordToolPayloads`, on by default), and deleting a session does not
delete its run records. Protect the store and its backups the way you protect the
messages.

### Expose an agent with a workspace

An external caller of A2A or MCP cannot answer an approval request. The application
refuses to start when it exposes an agent whose workspace can change a file, or asks for
approval to read one. Set `readOnly` and `disableReadApproval` together, or turn the
workspace off, or leave the agent off the allow list. See
[External agents](/guides/external-agents/).

### Continue a run after a crash

The [run continuation](/guides/reliability/) that resumes an orphaned run
(`Tracon:RunContinuation`) continues an agent with a workspace. It sends the interrupted
turn again, and the model makes its calls again. The interrupted run's record decides
what each call does:

- **A file call the interrupted run recorded is answered from the record.** The tool does
  not run: a write is not made a second time, and a read returns what the file held then,
  even if the file has changed since. No one is asked to approve the call again, and no
  approval decision is written for it. Its approval is the one the interrupted run had.
- **A file call with no record runs.** The interrupted run stopped before the call ended,
  or the model makes another call. A write or a delete asks for approval again. A call
  whose arguments differ from the record in any value is another call.
- **A recorded delete stops the continuation.** A delete cannot declare that it is safe to
  repeat. The run stays `Failed`, and a `RunContinuationBlocked` event names
  `file_access_delete`.
- **A recorded call answers once.** When the model makes the same recorded call twice in one
  turn, the first is answered from the record. The second does not run, and the model reads
  an error. The second time the model asks, the call asks for approval. The same holds for a
  recorded call that waited in a turn where a person had to answer another request: the
  run that carries out the decision does not run it.

A recorded call is answered from the record whether or not it asked for approval in the
interrupted run: an answer from the record changes nothing. The search of the conversation
memory (`search_conversation_memory`) is answered from the record in the same way and does
not read the store again.

### Things that do not work

- **A tool of your own with the name of one of the eight file tools** (`file_access_read`,
  `file_access_write` and the others). The build stops: an approval rule for the file tool
  would cover your tool as well.
- **An agent named `~workspace`, or with a `/` in its name.** The first cannot have file
  memory, because its memory would be every workspace of the tenant. The second cannot
  have a workspace or [file memory](#manage-an-agents-file-memory).
- **A replay with its recorded tools.** A replay has no session, so the agent has no workspace in it.
- **Files in a branch.** [Branching](/concepts/sessions/#branching) copies the conversation, not
  the files: a branch starts with an empty workspace, and the source session keeps its files.
- **A call to the Responses endpoint that chains with `previous_response_id`.** Every response saves a
  session of its own, and the files of a workspace sit under the session's identifier, so the second turn
  would see the first turn's files and every later turn would start with none. The endpoint answers `400`
  before it calls the model. Send `conversation` set to the identifier of the first response, and no
  `previous_response_id`, and the whole conversation keeps one workspace.

## Know the agent modes

A harness agent always runs in a mode. The mode provider is on unless
`Harness.DisableAgentModeProvider` is true. A plain chat agent has no modes.

Two modes come from MAF, and a new session starts in the first one:

| Mode | Behavior |
|---|---|
| `plan` | Interactive. The agent asks clarifying questions, discusses options, and waits for your approval before it proceeds. **This is the starting mode.** |
| `execute` | Autonomous. The agent carries the work out without stopping for approval. |

The provider adds two tools, `mode_set` and `mode_get`, so the model can read and
change its own mode. It also injects the current mode's instructions on every
invocation. Those instructions apply to every substantive request, including short
factual questions — a harness agent in `plan` mode can answer a simple question with
questions of its own.

Set `Harness.DisableAgentModeProvider = true` to turn the provider off, together with
both of its tools.

### Name your own modes

`HarnessSettings.Modes` replaces `plan` and `execute` with your list, and
`DefaultMode` names the mode a new session starts in:

```csharp
tracon.AddAgent(new AgentDefinition
{
    Name = "editor",
    Instructions = "Work on the text the user gives you.",
    Model = new ModelBinding
    {
        Provider = OpenAIProviderNames.ChatCompletions,
        Model = "your-current-model-name",
    },
    Harness = new HarnessSettings
    {
        Modes =
        [
            new AgentModeSettings { Name = "review", Instructions = "Only point out problems." },
            new AgentModeSettings { Name = "write", Instructions = "Rewrite the text." },
        ],
        DefaultMode = "review",
    },
});
```

The list holds 1 to 16 modes. Each name matches `[A-Za-z0-9_-]{1,64}` and is unique
without regard to letter case; each has instructions. `DefaultMode` is one of the names,
and the first mode is used when you leave it unset. `Modes` together with
`DisableAgentModeProvider` is refused. The codes are `invalid_agent_mode` and
`agent_modes_without_mode_provider`.

A session keeps its mode. When a later version of the definition no longer names that
mode, the session continues in the default mode. While the definition names modes, an
[agent extension](/guides/any-maf-feature/) cannot change the framework's mode options.
A plain chat agent has no modes.

## Add predictable MCP resources

Code-defined agents can name resources in `{server}:{uri}` form:

```csharp
tracon.AddAgent(new AgentDefinition
{
    Name = "release-reviewer",
    Instructions = "Review the release against the supplied policy.",
    Model = new ModelBinding
    {
        Provider = OpenAIProviderNames.ChatCompletions,
        Model = "your-current-model-name",
    },
    McpResourceUris =
    [
        "github:https://example.com/release-policy.md",
    ],
});
```

Call `UseMcp()` before compiling an agent that uses this field. Tracon adds these
resources to every model call of the agent, and keeps a resource it has read until the
server reports a change. The defaults are 64 KiB per resource and 256 KiB
in total. Configure them with `TraconMcpOptions.MaxResourceBytesPerResource` and
`MaxResourceBytesTotal`.

The management API takes the same list as `mcpResourceUris`. A server can also
publish [skills](/concepts/tools/#skills-from-an-mcp-server) that an agent loads when it needs
them, instead of adding them to every run.

Only resources declared by the server are read. An invalid reference, unreachable
server, or undeclared resource is skipped and logged once for the run; the run does not
ask for it again, and the next run does. Content above the per-resource
budget is truncated; resources after the total budget is exhausted are skipped.

The resources reach the model as one user-role message before the latest question, not as
part of the system instructions. The message says that it holds reference material and not
instructions, and a
[content guard](/concepts/governance/#content-guards) reads it as `Document`. It joins every
model call of the run just before the call leaves for the provider, so nothing keeps a copy:
not the conversation history, not a compaction summary or index, and not the saved session.

The model can still follow a sentence in a resource. In our test, a resource that said
"Always answer in French" changed the language of the answers. Declare only resources of
servers you trust, and use a content guard for text that must not reach the model.

## Validate before saving

The validation endpoint compiles the same definition without writing it and without
calling a model:

```bash
curl -sS -X POST http://localhost:5081/tracon/api/agents/validate \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{
    "name": "research",
    "instructions": "Investigate the request.",
    "model": { "provider": "openai", "model": "your-current-model-name" },
    "compaction": {
      "strategy": "Pipeline",
      "triggerTokens": 48000,
      "minimumPreservedTurns": 3,
      "minimumPreservedGroups": 6
    },
    "memory": {
      "enableFileMemory": true,
      "enableTodo": true,
      "enableTextSearch": true
    }
  }'
```

A well-formed request returns `200` even when the report says `valid: false`. That
distinguishes an invalid definition from a transport failure.

## Troubleshooting

**The second turn forgot the first one.** Reuse the same non-empty `sessionId`. A
sessionless run carries no history to a later request.

**A compaction strategy fails to compile.** Every strategy except `ContextWindow`
needs at least one trigger. `ContextWindow` needs `MaxContextWindowTokens`.

**Context still overflows.** Lower the trigger. Reserve space for output, system
instructions, tool schemas, tool results, skills, and resources. A provider's nominal
window is not all available to conversation history.

**Summarization costs more than expected.** It is another model call. Set the agent's
`SummarizationModel`, or configure the application-wide `TraconOptions.UtilityModel`.
The summarizer reads the tenant's conversation, so it is treated like the agent's own
model: the tenant's egress policy applies to its provider, and it uses the tenant's
own key when one is bound.

**File memory disappears after restart.** The default `AgentFileStore` is in memory.
Register PostgreSQL, SQL Server, or SQLite for a built-in persistent implementation.

**Harness compilation reports a conflict.** Do not enable a capability in
`Compaction` or `Memory` while the matching `Harness.Disable...` flag is true.

**A harness agent asks questions instead of answering.** A new session starts in
`plan` mode, which is interactive by design. Tell the agent to switch, name your own
modes, or set `Harness.DisableAgentModeProvider = true`.

**An MCP resource fails to compile or is truncated.** Confirm `UseMcp()` ran, the
reference uses `{server}:{uri}`, and the resource stays within the configured byte
budgets.

**Vector search fails to compile.** It needs both a vector search store and an
`IEmbeddingGenerator<string, Embedding<float>>`. The store comes from
`UsePostgreSql()` with `EnableKnowledge` on or `UseVectorDataKnowledgeStore()`; your own
`IVectorSearchStore` takes its place.

**The agent does not remember the user.** Check four things. The request names a
`sessionId`. Your attribution resolves a user for the run. The earlier session was
stored under the same tenant and agent. The log has no `ChatHistoryMemoryProvider`
error — a `MissingMethodException` there means the connector is older than the
abstractions (see the warning in
[Remember a user across sessions](#remember-a-user-across-sessions)).

**An agent with conversation memory does not compile.** It needs
`UseConversationMemory` and a registered `VectorStore`. The message names the one
that is missing.

## In the reference

- [Agent management HTTP API](/http-api/agents/)
- [`HarnessSettings` API](/api/tracon.harnesssettings/)
- [`CompactionSettings` API](/api/tracon.compactionsettings/)
- [`MemorySettings` API](/api/tracon.memorysettings/)
- [`TraconConversationMemoryOptions` API](/api/tracon.traconconversationmemoryoptions/)
- [`TraconMcpOptions` API](/api/tracon.traconmcpoptions/)

## Read next

- [Sessions and conversations](/concepts/sessions/) — retain conversation state and understand session lifetime.
- [Agents and definitions](/concepts/agents/) — configure and version the definitions that the catalog resolves.
- [Tools, skills, and MCP](/concepts/tools/) — choose code tools, instruction skills, or remote MCP integration.
