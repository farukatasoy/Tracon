# Tracon.AGUI

The AG-UI endpoint for Tracon. It connects a front end that speaks the [AG-UI protocol](https://docs.ag-ui.com)
(CopilotKit and others) to a Tracon agent.

An AG-UI request is a Tracon run: it is recorded, the tenant is resolved, the roles are enforced, the quota is counted
and the cost is written. Session ownership applies when `Tracon:SessionOwnership` is on (it is off by default); until
then a `threadId` is whatever the front end chooses, and any operator of the tenant can continue it. Only the dialect on
the wire is different.

## Installation

```bash
dotnet add package Tracon.AGUI --prerelease
```

```csharp
builder.AddTracon()
       .UseOpenAI(apiKey)
       .AddClientTool("open_page", "Opens a page in the user's browser.", schema)
       .AddAgent(new AgentDefinition
       {
           Name = "assistant",
           Instructions = "You help the user.",
           Model = new ModelBinding { Provider = "openai", Model = "gpt-4o-mini" },
           ToolNames = ["open_page"],
       });

app.MapTracon();
app.MapTraconAGUI();
```

`MapTraconAGUI` needs `MapTracon` first. It inherits the access protection from there: loopback by default, the bearer token,
your authorization policy and the `Operator` role. An API key needs the `ChatRun` or the `RunsWrite` scope; a key that holds
only `ChatRun` opens this endpoint and no other, so it is the key to give a browser front end.

The endpoint is `POST /tracon/agui/{agentName}`. The body is an AG-UI `RunAgentInput` and the answer is
`text/event-stream`, one `data:` frame per AG-UI event.

```bash
curl -N -X POST http://localhost:5081/tracon/agui/assistant \
  -H 'Content-Type: application/json' \
  -d '{"threadId":"t1","runId":"r1","messages":[{"id":"m1","role":"user","content":"hello"}],
       "tools":[{"name":"open_page","description":"Opens a page in the browser.","parameters":{"type":"object","properties":{"url":{"type":"string"}}}}],
       "context":[]}'
```

## How a request is read

| AG-UI field | What Tracon does |
|---|---|
| `threadId` | The session. One to 200 characters with no whitespace at either end; dots, colons and every other character are allowed, and it is not the narrower rule of a workflow execution id. It belongs to the tenant that opened it, and with `Tracon:SessionOwnership` on also to the user. |
| `messages` | Only the messages after the last assistant message are new. A user message is the run's message; a tool message answers a pending client-side tool call. Everything before is already in the session. System and developer messages are not read. |
| `tools` | Must name every client-side tool the agent carries. The schema is always the code's. A tool the agent does not carry is ignored. |
| `resume` | Answers a tool approval (`{ "approved": true, "reason": "...", "remember": false }`) or a request for user input (the requested fields). |
| `context` | Becomes documents of this turn, never stored in the conversation, at most `MaxContextBytes` and 256 items. |
| `state` | With `AcceptState`, a document of this turn, at most `MaxStateBytes`, never stored; otherwise not used. |
| `forwardedProps.parameters` | The values of the agent's run parameters, an object of strings. Read only when the host turned on `AcceptForwardedParameters` or set `ResolveParameters`, which reads it as untrusted input (see below). |
| The rest of `forwardedProps` | Not used. |

## Run parameters

An agent can declare parameters its instructions fill with values a run supplies. An AG-UI request cannot supply them
unless the host allows it, because a value becomes part of the agent's instructions, which the content guard does not read:

```csharp
app.MapTraconAGUI("/tracon/agui", options => options.AcceptForwardedParameters = true);
```

With the option on, the values are checked like the `parameters` of `POST /api/agents/{name}/run`: a name the schema does not
declare, a missing required value and a value over `MaxParameterValueLength` are each a `400`, and so is a value that is not a
string. The values are recorded with the run, so a replay repeats them. The tenant, the session and the agent are never read
from `forwardedProps`. Turn the option on only when the host accepts that the browser writes part of an agent's instructions,
and declare only the parameters the front end needs.

A host that can produce the values on its own server sets `ResolveParameters` instead, which replaces the option:

```csharp
app.MapTraconAGUI("/tracon/agui", options =>
    options.ResolveParameters = async (request, cancellationToken) =>
        new Dictionary<string, string> { ["articleId"] = await LookupAsync(request.ThreadId, request.User, cancellationToken) });
```

It is called once per request, after the gates, with the agent, the thread, the caller and what the front end sent
(untrusted). Only what it returns reaches the run, checked like any other values, and a tool of the run reads them from
`TraconRunContext.Current.Parameters` with the source `ParameterValueSource.Host`. A resolver that throws ends the request
with `500` and the error type `parameter_resolution_failed`, and no run starts.

A host that opens a conversation with a sentence of its own sets `ResolveGreeting`:

```csharp
app.MapTraconAGUI("/tracon/agui", options =>
    options.ResolveGreeting = (request, cancellationToken) =>
        ValueTask.FromResult<string?>($"Hello {request.User.Identity?.Name}! Are you ready to start?"));
```

A request with no new input (no message, no tool result and no answer) is then an opening request: after the gates, when the
thread has no history, the text is written to the history as an assistant message and streamed back as `RUN_STARTED`, one text
message and `RUN_FINISHED`, with no model call and no run. The greeting is said once; a thread that has a history is answered with
`RUN_STARTED` and `RUN_FINISHED` alone, or with its conversation when `SendMessagesSnapshot` is on. A resolver that
throws ends the request with `500` and the error type `greeting_resolution_failed`. Without either setting such a request
is still a `400`.

## Shared state and reload

```csharp
app.MapTraconAGUI("/tracon/agui", options =>
{
    options.AcceptState = true;                     // the front end's state reaches the model for its turn
    options.StateSnapshotTools.Add("add_to_cart");  // a code tool's JSON result becomes STATE_SNAPSHOT
    options.SendMessagesSnapshot = true;            // a request with no input returns the conversation
});
```

`StateDeltaTools` names tools that return a JSON Patch, sent as `STATE_DELTA`. A result that is not a state sends no event.
An agent that brings its own model client, or a host with run recording off, cannot take a `state`: it is a `400`.

With `SendMessagesSnapshot`, a request with no new input returns `RUN_STARTED`, `MESSAGES_SNAPSHOT` and `RUN_FINISHED`,
after the same gates as a run and the session read authorization: the user's and the assistant's text, the tool calls and
their results, masked by the content guards, at most `MaxSnapshotMessages`. Documents, context provider messages,
approvals and reasoning are left out. The list ends with an assistant message. With session ownership off, a caller who
knows a thread's id reads it. A conversation whose history does not record which messages a context provider added (a
`ChatHistoryProvider` of your own, or an agent with its own model client and history) is not returned: the answer carries
a `CUSTOM` event named `tracon.snapshot_unavailable`.

## Mapping more than one pattern

The endpoint can be mapped under more than one pattern (`app.MapTraconAGUI("/partner/agui")`). The patterns share one
rate-limit window. Mapping one pattern twice fails when it is mapped, with a message that names the pattern.

## What comes back

The first event after `RUN_STARTED` is a `CUSTOM` event named `tracon.run` that carries the Tracon run id. A tool that waits for
approval, and an MCP server that asks the user for input, end the run with an interrupt in `RUN_FINISHED`. A failure after the
stream began is a `RUN_ERROR` event: its `code` is the failure's stable error type (`content_blocked`, `upstream_error`), or
`internal_error` for a failure Tracon does not recognize, and its `message` is Tracon's text, which names the provider binding
of a model failure and reads `An internal error occurred. (ref: <id>)` for a failure Tracon does not recognize. The exception's
.NET type stays in the server log under that id. A host that writes the event itself for its users sets `ResolveRunError`: it is given the exception, its stable error
type and the correlation id, and returns the `code` and the `message` (a blank field keeps Tracon's). No event carries `rawEvent`: the provider's
raw update does not reach the browser. When the model asks for a server tool and a client-side tool in one answer, Tracon
holds the client call back and the stream carries a `CUSTOM` event named `tracon.client_call_withheld` with the call's
`toolCallId` and `toolName`, before `RUN_FINISHED`; a server tool that waits for approval ends the run at the approval and
the held client call does not run in that turn.

While the run goes on, the stream also carries what the run records, each as a `CUSTOM` event whose value is
`{ toolName, toolCallId, text, payload }`: `tracon.citation`, `tracon.content` (a hosted tool call or its result, and
no other content: an error message, attached data or content Tracon does not know never reach the browser),
`tracon.context` (counts by source type, no source identifiers) and `tracon.tool.progress` (an MCP tool's progress,
sent before the call ends). `payload` is the recorded JSON, or `null` when the run does not record payloads. At most
256 of them wait for a front end that has stopped reading; past that the oldest are dropped.

The `CUSTOM` event names are wire names. They take the installation's identity: with `Tracon:Identity:Name` set to
`acme` they are `acme.run`, `acme.client_call_withheld`, `acme.snapshot_unavailable`, `acme.citation` and so on. The run's own record keeps the
custom types `tracon.client_call_withheld`, `tracon.citation` and so on.

## Notes

- A tool is defined only in code. An AG-UI request cannot add a tool or change a schema.
- The package takes `AGUI.Server` and `AGUI.Abstractions` (MIT, published by the AG-UI protocol project). It is not part of the
  `Tracon` meta package, so an application whose front end does not speak AG-UI carries neither.
- It does not support Native AOT.

License: MIT. The text ships in the package as LICENSE.md.
Details: <https://tracon.dev/reference/licensing/>
