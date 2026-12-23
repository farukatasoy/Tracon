---
title: The console
description: Tour the embedded Tracon console by task, understand its security model, and know which features remain code or HTTP only.
slug: ui
---

The console ships inside `Tracon.UI` as a pre-built, Brotli-compressed
single-page application. There is no `node_modules` in your project and no JavaScript
build in your pipeline.

```csharp
builder.AddTracon()
       .UseOpenAI(apiKey)
       .UseUI();

app.MapTracon("/tracon");
```

There is no separate mapping call. `MapTracon` finds the registration and binds
the console under the same prefix, so the prefix is written once.

:::note[Screenshots]
Every image on this page is produced by the end-to-end test run, in a real browser,
against a real server. The same run asserts each screen's landmark element, so a
screen that stops rendering fails the build instead of leaving a stale picture here.
:::

## How it is laid out

The console is built for an operator who leaves it open, not for a visitor who
reads it once. Dark is the default palette, the base text size is 13 px, and a
table row is about 32 px tall.

Navigation is split by the job you are doing. **Operate** holds what the airspace
is doing right now — dashboard, playground, runs, sessions, approvals, jobs,
evaluations, audit, privacy, diagnostics. **Configure** holds what is allowed to fly —
agents, workflows, tools, skills, models, knowledge, MCP servers, triggers, transfer,
tenants, settings.

There is one accent colour. Everything else that is coloured is a status, and the
same status is the same colour on every screen:

| Reads as | Means |
|---|---|
| Accent | In flight now — a run streaming, the row you are on |
| Green | Cleared — completed, healthy, approved |
| Amber | Holding — queued, waiting on a person, degraded |
| Red | Denied — failed, rejected, unhealthy |
| Blue | Contact — something started or was attached |
| Grey | Standby — cancelled, idle, structural |

Colour is never the only signal: every status also carries its own word, and
charts use a separate series palette so a line is never mistaken for a verdict.
Both palettes are measured against WCAG AA on every build — text at 5.2:1 or
better, borders and graphics at 3.5:1 or better, in both themes.

Every identifier — a run, a session, a tenant, a span, an API key prefix — is
monospace at one size, so two of them can be compared by shape. The ones worth
moving into a query or a ticket carry a copy control.

### Looking at another tenant

While [cross-tenant access](/getting-started/security/#looking-at-another-tenant) is on and you
have platform authority, the top bar shows a **Tenant** switcher. It lists the tenants the server's
tenant directory names, with your own first, filters by name or id, and accepts a typed id the list
does not hold. Nothing changes in a single-tenant console or while the feature is off. On an
installation that [renames its wire identity](/getting-started/security/#the-names-tracon-shows-on-the-wire),
the console learns the target tenant header and the voice subprotocols from `/api/meta` once you have
signed in, so it needs no setting of its own.

Once you pick another tenant, every screen and every event stream shows that tenant, and an amber
band above the screen names it, says whether the access is **Read-only** or **Read and write**, and
offers **Return to my tenant**. In read-only mode the buttons that would write are hidden; the server
refuses those writes anyway. The playground is not offered while you look at another tenant: it
talks through routes that always run in your own tenant. The choice lives in the browser tab's
session storage, so a reload keeps it and a new tab starts in your own tenant. If the server refuses
the tenant (your authority was withdrawn, the tenant left the allow list), the band turns red with
the server's reason and keeps the way back.

## Dashboard

<a class="ui-shot" href="/screenshots/dashboard.png"><img src="/screenshots/dashboard.png" alt="The dashboard: run counts, error rate, tokens, cost, and a runs-over-time chart" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Runs, errors, tokens, and cost across every agent, over a window you choose: the last
hour, 24 hours, 7 days or 30 days. The chart, the model, token and agent panels, the error
breakdown and the feedback panel all count the runs that started in that window. The
**alerts** are not bound to it: a run that has waited for input for days stays visible. Cost
appears only when pricing is configured; models with no pricing are counted
separately rather than silently written as zero.

When runs finished without a price, the alerts offer an administrator **Fill in missing
costs**. It prices those runs at the rates configured now and reports how many it checked,
priced, still could not price and left unchanged. A run that already has a cost
[keeps it](/reference/pricing/#price-runs-that-have-no-price). A run without a price that
also spent on another model is left unchanged too, and the alert keeps counting it.

The **error breakdown** leads to the runs behind each number. An error class opens the run
list filtered to the failed runs of that class in the same window, child runs included, and
the sample message opens that run. Eval runs are left out of the dashboard's counts but not
out of the list, so the list can be longer; an eval run carries a badge there.

A **token breakdown** bar shows where the tokens actually went: prompt-cache hits,
fresh input, reasoning, and plain output. The four slices are disjoint — cache hits
and reasoning are re-cut out of the input and output totals rather than added
beside them, so the bar is never longer than the tokens that were spent. Each slice
is named with its own count underneath, so colour is never the only signal.

The footer states which storage is active. In the screenshot above it says
in-memory — a reminder that this data ends with the process. The server reports its
stores only to a caller it would let in; when it reports none, the note is absent.

## Agents

<a class="ui-shot" href="/screenshots/agents.png"><img src="/screenshots/agents.png" alt="The agent list, showing code-defined and database-defined agents" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Code-defined and database-defined agents in one list. The origin is on each entry,
because it decides what you can do: a code agent can be run and read but not edited,
and the console hides the edit form rather than offering one that would fail.

<a class="ui-shot" href="/screenshots/agent-detail.png"><img src="/screenshots/agent-detail.png" alt="An agent's detail screen with its model binding, tools, and version history" width="2880" height="1800" loading="lazy" decoding="async" /></a>

The detail screen carries the model binding, tools, skills, callable agents, and — for
a database agent — the version history with a diff between any two versions and a
one-click rollback.

For an agent with file memory, an administrator also sees its **File memory** panel: the
paths and sizes of the files of the agent's directory, and **Erase file
memory**, which deletes all of them after a confirmation. The content of a file, and the file
memory of a deleted agent, are read over HTTP
([manage an agent's file memory](/guides/context-and-memory/#manage-an-agents-file-memory)).

The editor validates as you save, using the same rules the compiler applies. An
unknown tool, skill, or extension name is refused at write time, not on the first run.
The Skills panel has one box, *Read skills without approval*. Check it for an agent that runs where
nobody can answer an approval, such as one you expose over A2A or MCP; a script
keeps its approval ([approval of the skill tools](/concepts/tools/#approval-of-the-skill-tools)).
The same panel takes your own [skill instruction](/concepts/tools/#the-instruction-that-lists-the-skills).
The Context panel sets the two thresholds of the `ContextWindow`
[compaction](/guides/context-and-memory/), and whether the file text search runs
[before each turn or on demand](/guides/context-and-memory/#search-files-before-each-turn-or-on-demand).
It also turns on [knowledge search](/guides/knowledge/#give-an-agent-access-to-one-collection)
and picks the collection; an empty choice means the collection named after the agent.
With harness features on, it also takes your own
[operating modes](/guides/context-and-memory/#name-your-own-modes).
The MCP skills panel names [skills of an MCP server](/concepts/tools/#skills-from-an-mcp-server):
one row per skill, with the server, the skill name and an optional content pin of its `SKILL.md`.
The name is picked from the skills the server publishes, and picking one pins the content it
publishes now; **Pin current version** moves a stored pin forward. When the server does not
answer, you type the name. Saving refuses such a row together with *Read skills without approval*. The approval card of
such a skill names the server and has no *do not ask again* box.
The Extensions panel lists the extensions the host registered. It keeps a name the host
no longer registers, with a mark, so you can remove it. The Callable agents panel picks the
agents this one may call and the [call mode](/concepts/agents/#one-tool-for-each-agent):
background tasks, or one tool for each agent. Under a checked agent that is stored in the
database, a select pins the call to one of the agent's versions
([Pin a callable agent to a version](/concepts/agents/#pin-a-callable-agent-to-a-version)); the
default is its current version. The version compare shows a change of mode and a change of pin.

<a class="ui-shot" href="/screenshots/agent-editor-loop.png"><img src="/screenshots/agent-editor-loop.png" alt="The agent editor's Loop panel with a marker criterion, a criterion registered in code, the iteration ceiling and the outcome selectors" width="2880" height="1800" loading="lazy" decoding="async" /></a>

With harness features on, the editor shows a **Loop** panel for the agent's
[run-until-done loop](/concepts/agent-loops/). It adds,
removes and reorders criteria, and sets the iteration ceiling, the fresh context
switch and the two outcomes. The kind list comes from the host: the five
built-in kinds and every kind registered in code, with its description. An
`aiJudge` criterion shows the host's judge model, or says that none is
configured. An `agentReview` criterion shows a list of the catalog's agents, without
the agent being edited, and a field for the reviewer's version. A few things the
panel does on purpose:

- A kind the host does not list stays in the definition, marked **Not
  registered**. It also stays when the list cannot load.
- A reviewer the agent list does not carry stays selected as written, and the panel
  says it is not in the catalog. **Validate** reports one that does not exist.
- Changing a criterion's kind clears the fields the new kind does not read.
  Opening and saving a definition keeps every field as it is.
- Turning harness features off drops the loop from the request, and the harness
  panel says so before you save.
- **Validate** reports each loop problem with its code and the path of the field,
  for example `harness.loop.criteria[1].marker`.
- The version diff shows the loop as its own table, so a changed ceiling or
  criterion is highlighted.

The instructions panel also holds a culture-keyed section: add a culture tag
(`tr`, `de`, ...) with its own instructions text, and a run requesting that
culture picks it up (see [Culture-keyed instructions](/concepts/agents/#culture-keyed-instructions)).
The version diff screen shows each culture's text as its own section. With harness features
on, the harness panel also takes your own harness instructions.

The **Advanced** group at the end holds the settings most agents do not use. It is closed
until the definition has one of them:

- **Run parameters.** One row each: the name, the type (`Text`, `Number` or `Boolean`),
  whether a run must supply it, a description and a default. A box says whether the row has
  a default, because an empty default and no default differ: without one, a required value
  has to come from the run. The playground asks for the values. Once the agent declares a
  parameter, **Validate** and **Save** refuse a `{{name}}` that no row declares.
- **Shared instructions block.** A list of the stored agents that use no block of their own
  ([Shared instructions blocks](/concepts/agents/#shared-instructions-blocks)).
- **MCP resources.** A server and a resource URI per row, the URI picked from what the server
  publishes. When the server does not answer, you type the URI. Save waits while a row you added
  or changed lacks one of the two.
- **Additional provider settings.** A JSON object. Save, Validate and Retry wait while the
  text is not one. A key the provider does not read is refused when the agent is saved, and
  the message lists the keys it does.
- **Response cache.** On or off, with a lifetime in seconds or `hh:mm:ss`.
- **Metadata.** Key and value rows. A value is text unless its **JSON** box is ticked.

A setting that the definition holds and that no control shows, such as a sub-agent wait limit,
is named above the form.

## Playground

<a class="ui-shot" href="/screenshots/playground.png"><img src="/screenshots/playground.png" alt="The playground, with a streaming reply and tool calls rendered as cards" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Talk to an agent. The reply streams token by token and tool calls appear as cards with
their arguments and their results, so you can see *why* an answer came out the way it
did rather than just reading the answer.

Attachments can be added to a message, and with the voice layer enabled there is a
live conversation mode. A file belongs to the chat's session, also one attached before the
first message, so the session lists it.

A message longer than 2,000 characters gets a token estimate under the box once you stop
typing for a second, set against the room the agent's model leaves for a prompt. It is an
estimate of the message alone, without the history or the instructions, and it calls no
model provider.

When the selected agent declares a parameter schema, the playground renders a form
for it above the message box — one field per parameter, generated from the schema.
The Run button is disabled while a required field that has no default is empty or only spaces, so a run
with a missing required value is caught before the round trip. The console is stricter than the server:
the server accepts an empty string as a value, so a required parameter given `""` over HTTP or
from code starts the run.

When the agent runs a [loop](/concepts/agent-loops/), the reply
holds every iteration. The playground draws a divider after each iteration the loop
evaluated. The divider names the iteration and what the loop decided: another iteration
and the criterion that asked for it, the iteration ceiling, a criterion that failed to
evaluate, or a stop. The feedback the loop gave the model back is not in the divider: it
shows under the divider as a muted note labelled "Feedback to the model", apart from the
next answer. The transcript of a recorded run on the Runs screen shows the same note when
the run kept the payload of its iteration events (`RunRecording:RecordToolPayloads`, on by
default); without that payload the feedback reads as part of the reply.

A tool call that needs a human decision stops the stream and renders as an approval
card instead of a result — the entity name and message from a registered
[approval presenter](/concepts/governance/#approvals) when there is one, the raw
call arguments otherwise. Approving or rejecting resumes the run as a new turn.

The transcript, in the playground and on a recorded run, also shows what the run records about an answer:

<a class="ui-shot" href="/screenshots/run-sources.png"><img src="/screenshots/run-sources.png" alt="A recorded run with cards for a web search, its two sources and the context the model saw" width="2880" height="1800" loading="lazy" decoding="async" /></a>

- **Sources.** Each citation is a card with its title, its host, the cited passage and the tool that found it. The
  address is a link only when it is an absolute `http` or `https` address; it opens in a new tab and sends no
  referrer. A run keeps the host alone unless `RunRecording:RecordCitationUrls` is on.
- **Hosted tools.** A web search, code interpreter or hosted MCP call shows as its own card. A live turn also shows
  the queries, the code and the arguments; the record keeps the kind of call and whether a result came.
- **Context.** A note says how many messages the model saw and where they came from.
- **Progress.** A running MCP tool shows its server's last report on the tool card, as a bar when the server gave a
  total.
- **Notices.** An answer cut off at the output limit or the context window, one a content filter stopped, and a
  crossed quota threshold show as badges. On the recorded run of a workflow, the badge of a
  [cut or filtered step](/concepts/run-errors/#a-cut-or-filtered-step-of-a-workflow) also names the step.

With `RunRecording:RecordToolPayloads` off, a recorded citation or hosted call keeps its summary and says that the
payload is not recorded.

An MCP server can also ask the user for information in the middle of a tool call. The
stream stops and the playground renders an input card: the server's question, one field
for each value it asks for (text, number, yes or no, or a choice), and a note that says
which server the answer goes to. Send answers as a new turn and the tool call runs again
with the values. Decline and Dismiss answer the server with a refusal. A required field
that is empty keeps Send disabled. See
[A server asks the user for input](/concepts/tools/#a-server-asks-the-user-for-input).

## Runs

<a class="ui-shot" href="/screenshots/runs.png"><img src="/screenshots/runs.png" alt="The run list with status, duration, token counts, and event counts" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Every execution, filterable by agent, status, kind, error class and start time — and, once
your application binds `IRunAttributionContext`, by **user** and by **label** (`key:value`,
or a bare key to match any value of it). The filters are part of the address: a reload, a
new tab and the back button keep them, and the plain **Runs** link opens the list without
them. Only root runs are shown by default — otherwise a single question that fanned out to
four agents would fill the list with rows nobody started.

A run's detail header names the user it belongs to and shows its labels as badges. A **step
run** your own code opened ([Step runs](/guides/step-runs/)) is named by the host's step name, with
no link to an agent page, and offers no "Promote to eval case": it keeps no input to build one from.

Opening a run gives the summary and the full event stream in order: message deltas,
tool calls with arguments and results, errors with their class. The summary names
the provider that actually answered, next to the model, and — when pricing is
configured — the unit price applied for input, output, any cached input, and any
cache write (a separate price for the short and for the long time to live, shown only
for a class the run priced); that price is a snapshot of what was in effect when the run ended, unaffected by a later
catalog or configuration change. A run priced at more than one model — a
summarizer or a loop judge on a model of its own — shows `—` there, because one
rate cannot describe its cost. When a reasoning
model's thinking is recorded, it renders as its own collapsible block, separate from
the answer. A run that called other agents shows the whole tree, and each agent's
tokens and duration are attributed separately. A sub-agent call that passed its
wait limit shows a distinct timeline entry naming which layer cut it — see
[Agents calling agents](/concepts/agents/#agents-calling-agents). A tool that writes its own custom
event — see [Writing your own event](/concepts/runs/#writing-your-own-event) —
renders as a generic card named after that event's own type, with no console
change required to show up.

What a run spent that is not tokens appears in two places. A tool call's row shows the
measurement the tool reported: the quantity and its unit, the amount (or **unpriced**
when none was reported, which means unknown, not free), an **estimated** badge when the
quantity rests on an estimate, and the provider and model that did the work. A finished run
that reported anything also gets a **Non-token usage** panel: one row per item a workflow
function node or a media service call reported, with the node's name (none for a media call)
and the same measurement line, ending in
**Reported in this run** and, on a root with runs below it, **Reported in the whole tree**.
A badge such as **1 not added** counts the items left out of the total because they carry no
amount or are in another currency than the configured one. A run that reported nothing
shows no panel. See
[Report what a node spent beyond tokens](/concepts/workflow-function-nodes/#report-what-a-node-spent-beyond-tokens)
for what adds up and what does not.

Two runs can be compared side by side, with one cost per run that adds every cost term
(input, output, cache read and cache write), and any run can be scored. The thumbs on the
run screen write one named score — `overall` — as the person looking at it. Every
other score on that run, whether a second name someone wrote through the API or one
an automatic judge produced, is listed beside them read-only, with its name and its
value.

A run that continues one interrupted by a process crash names the run it continues,
right next to the session and parent-run links, as a clickable id that opens the
source run.

A workflow run that ended **failed** or **canceled** has a **Resume** panel for a caller
with the Operator role. **Resume** continues from the run's latest checkpoint;
**Resume from another point** lists its checkpoints, newest first, and, for a stored
workflow, lets you pick another definition version — a version whose graph differs from
the checkpoint's fails the new run. The confirmation says that the steps after the
checkpoint run again, so a tool's side effect can happen a second time. The resume is
[queued](/concepts/workflows/#checkpoints): the screen opens the new run and follows it, and
the old run keeps its record. A double click or a retried confirmation starts one run.
The panel only resumes this way, so on a host with `Tracon:AsyncRun:Enabled` or
`Tracon:Idempotency:Enabled` set to `false` every resume from the console is refused with
`501`, and the panel shows the server's answer.
A run that wrote no checkpoint, or whose checkpoints retention removed, says so instead of
offering the button. A resumed run that failed again before it finished a step has none of
its own: its panel links to the run it continued, which is the one to resume.

When an active agent run belongs to a definition with **Allow injecting user messages**
enabled (under **Context** in the agent editor), the run detail screen shows a
**Steer running turn** box and lists recorded injections with their status badge
(`pending`, `delivered`, or `expired`).

## Sessions

<a class="ui-shot" href="/screenshots/sessions.png"><img src="/screenshots/sessions.png" alt="The session list with message counts and last activity" width="2880" height="1800" loading="lazy" decoding="async" /></a>

A session is a durable conversation. The list shows every session the active store
knows about, with its agent, message count, and last activity; opening one reads the
conversation back turn by turn, exactly as the model saw it.

A session can be **branched** from any addressable item, which forks the conversation
without touching the original — the fork opens as a new session with its own id.

The **Attachments** tab lists the files of the session with their type, size and upload
time, 50 to a page. **Download** saves one; an operator can also delete one, after a
confirmation, because the bytes go at once. A **Voice** tab appears for a session that had
a live voice conversation: each connection with its duration, turns, failed turns, audio
heard, characters spoken and how it ended. A voice record holds no audio.

A session's **Workspace** tab lists the files its agents wrote with their
[session workspace](/guides/context-and-memory/#give-an-agent-files-in-each-session),
grouped by agent, 100 to a page. Three tiles show the session quota used, the tenant
quota used and the largest file a write may make. The tenant tile stays empty for a user
who does not manage sessions when session ownership is on, because it counts what other
users keep. Opening a file shows its text as plain text, never rendered, since a file is
model output and may hold HTML; **Download** saves it. The tab only reads: a file goes when
its session is deleted. A workflow's session opens here too.

In-memory storage keeps sessions only for the life of the process. Reading a
conversation back, and branching it, need a SQL store.

## Jobs

<a class="ui-shot" href="/screenshots/jobs.png"><img src="/screenshots/jobs.png" alt="The job queue with handler key, status, attempt count, and next run time" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Everything Tracon runs in the background, in one queue: queued agent runs,
scheduled runs, workflow executions, evaluation runs, online-evaluation scoring, and
webhook deliveries. Each row carries its handler key, status, attempt count, and —
for a failure — the classified error. The handler key is what decides which code
runs the job, so it is also the most useful thing to filter the queue by.

A job's target links to the screen that shows it: the agent, the workflow, the webhook
subscription or the retention panel. A job under a handler key of your own shows its target
as text. A finished job is never put back in the queue, so a failed or canceled job that a
worker had attempted says where to do its work again: **Trigger** on its schedule,
**Replay** or **Resume** on its run, **Redeliver** on its webhook (a failed delivery job
only), the eval suite, or retention in Settings. The note shows only to a role that can get
there: an operator for a replay, a resume or an eval run, and an administrator for a
schedule, a webhook or retention.

Schedules live on the same screen. A schedule is a cron expression, a handler key,
and the payload to run; leaving the expression empty makes it manual-only, which is
the honest way to park one. Triggering a schedule by hand queues the job the
timer would have, with one difference: its runs belong to you, the user who pressed
the button, and not to the user who last saved the schedule. The handler dropdown lists only the keys this server accepts over
HTTP, so a schedule the form lets you save is one the server will take.

Every job and schedule shows its lane — a plain text tag that keeps unrelated kinds
of work from blocking each other in the same queue. Filter the job list by lane to
find work a worker is not currently scoped to pick up.

The queue drains in any process whose worker is running. That is the default:
`TraconSchedulingOptions.Enabled` and `RunWorker` are both `true`, so calling
`UseScheduling()` is about configuring the worker, not switching it on. A queue
that never moves is almost always a deployment where every process sets
`RunWorker` to `false` — see [Jobs, schedules, and queues](/guides/background-work/).

## Workflows

<a class="ui-shot" href="/screenshots/workflows.png"><img src="/screenshots/workflows.png" alt="The workflow list and a compiled workflow graph" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Workflows defined in code and in the database. Opening one draws the compiled graph,
and the node ids are the same executor ids that appear in run events — which is how
nodes light up live while a workflow runs.

When the workflow declares parameters, the run panel renders the same form the
playground does — one field per parameter, Run disabled while a required one is empty —
and sends the values with the message. Declare and change them in the editor's **Advanced**
group, with the same rows as an agent's parameters.

When a run waits for a person, a card under the run panel asks for the answer the request
needs: a yes or no, text, JSON, or a plan to approve or send back. A tool call that waits
for approval shows the tool and what your approval presenter says about the call; the card
has **Approve** and **Reject**, a reason the agent reads, and *Do not ask again for this
agent and tool*, which saves a rule when you approve (see [A tool that asks for
approval](/concepts/workflow-answers/#a-tool-that-asks-for-approval)). The tenant-wide list of
waiting requests is the *Workflow requests* panel of the Approvals screen.

<a class="ui-shot" href="/screenshots/workflow-editor.png"><img src="/screenshots/workflow-editor.png" alt="The workflow editor with an agent step, a function step and the function's settings field" width="2880" height="1800" loading="lazy" decoding="async" /></a>

The editor builds the chain. *Add an agent* and *Add a function* pick from the agents in
the catalog and the functions registered in code; the arrows reorder the steps and ✕
removes one. The function picker appears for `Sequential` only, and the pattern stays
`Sequential` while the chain holds a function. A function step has a **Settings** field
that takes the JSON for the function's settings type, with the fields it takes listed
under it. Save is disabled while that text is not JSON; whether the object fits the
function is the server's answer, which names the node and the member and shows above the
form. Settings are stored with the workflow and shown to everyone who can read it, so
the field says not to put a secret there. The server also refuses a chain whose step
cannot take what the step before it passes on (see
[Function nodes](/concepts/workflow-function-nodes/)); that answer names both steps.

<a class="ui-shot" href="/screenshots/workflow-handoff-editor.png"><img src="/screenshots/workflow-handoff-editor.png" alt="The workflow editor of a Handoff workflow with three agents, the table of who hands off to whom, and the handoff limit" width="2880" height="1800" loading="lazy" decoding="async" /></a>

For a `Handoff` workflow the editor adds **Who hands off to whom**: one row for each edge,
with the agent that hands off, the agent that receives the conversation, and a reason the
model reads. An empty table is the star the pattern always had, and the screen says so;
the first row you add replaces it, so only the rows in the table exist. Removing an agent
from the chain removes its rows. **Max handoffs** bounds the handoffs of one run (10 when
empty; see [Who hands off to whom](/concepts/workflows/#who-hands-off-to-whom)). A
`Magentic` workflow has **Max stalled rounds** and **Max replans** in the same place. Save
waits while a row has an end left to choose; every other rule is the server's answer and
names the row. Adding or removing a row is a different graph, so the screen shows the same
notice it shows for a changed step, and a new reason or limit does not. The version
compare lists the edges of two versions line by line.

An agent step of a stored agent has an **Agent version** field. *Current version* runs the
agent's latest version each time the step runs; picking a version pins the step to it, so
the agent can be edited while the workflow keeps running the text that was tested (see
[Versions, rollback and pinning an agent step](/concepts/workflows/#versions-rollback-and-pinning-an-agent-step)).
The field is absent for an agent defined in code, which keeps no versions, and for every
pattern except `Sequential`. A version the agent no longer lists stays selectable as
*Version N (not found)*, so a save never drops a pin silently; the server's answer says
whether it can still run.

Before a save that changes the chain, the editor says what it is about to do. It stores a
chain that holds a function step or a pinned agent version as a node list and any other
chain as a plain agent list, and tells you when the save changes the form. It also warns
when the pattern, the steps or their order change: a run that is waiting for input keeps
resuming the version it recorded, and resuming it with the new version fails, because its
saved state belongs to the old graph. Editing a step's settings, a timeout, a pinned
version or the description does not change the graph. Pinning the first step of a chain
that was a plain agent list does, because the form changes.

In a chain saved as a node list, each step has a **timeout** field, in seconds (`90`,
`2.5`) or as `hh:mm:ss`. Empty uses the step's default, which the placeholder names: the
timeout the function was registered with, or the installation's sub-agent deadline. A
plain agent list has no node to keep a timeout on, so its steps show no field. If a step
still carries one there — its chain lost its last function step or pin, or it was written
over HTTP — Save stays disabled with a note until you clear it, add a function step or pin
an agent version. The
**Run timeout** field sets the workflow's own run timeout; empty uses the installation's,
and a longer value is accepted only up to `Tracon:Workflows:MaxRunTimeout` (see
[Bound a node with a timeout](/concepts/workflow-function-nodes/#bound-a-node-with-a-timeout)).

A workflow defined in the database also has a **Versions** section on its screen: every
save is a version, with the time it was saved and which one is current. Tick two versions
to compare them (the display name, the description, the pattern, the steps with their pins,
timeouts and settings, the parameters, the run timeout and the answers per request), or press **Rollback** on an
older one. A rollback deletes nothing: it writes that version's content as a new version,
and every run started after it uses the restored definition. A run that is waiting keeps the
version it recorded. A rollback an administrator presses on content that no longer passes the
save checks — a function that is no longer registered, or an agent version that no longer
exists — is refused with the reason and writes nothing. A workflow defined in code has no
Versions section: it has no stored definition.

A workflow waiting on human input shows the pending request as a card; answering it
resumes execution from the checkpoint as a new run. The card opens for any waiting
run, wherever it started — over HTTP, from a job, or in another tab: follow the
**workflow screen** link on its run page, or open `workflows/<name>?runId=<run id>`.
The answered run keeps its *awaiting input* status and its request. In the default
mode, answering it a second time starts a separate branch. A request that already has an
answer shows an *answered* badge and a *continued in run* link to the run the answer
started. In a workflow that takes one answer per request, the same answer given again
follows that run, and a different answer is refused: the card says the request was
already answered with a different answer (see
[One answer per request](/concepts/workflow-answers/#one-answer-per-request)). An answer that
does not fit the request — a `Json` request's text that does not read into the port's
type, for example — is refused before anything runs, and the screen shows the server's
reason.

A run that failed or was canceled is not answered but resumed, from its own run page
(see [Runs](#runs)).

The editor's **One answer per request** switch sets that mode for a stored workflow, and
the version comparison lists it as *Answers per request*. A run started by an answer shows
an *answers a request of run* link in its timeline, back to the run it answered. The
**Answer time limit** field sets how long a request may wait before its run is closed (see
[Workflow requests and time limits](/concepts/workflow-requests/)); the comparison lists it
too, and an empty field means no limit.

## Evals and experiments

<a class="ui-shot" href="/screenshots/evals.png"><img src="/screenshots/evals.png" alt="The eval suite list" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Suites, their cases, and their past runs. A case can be promoted straight from a real
run, which is the fastest path from "this conversation went wrong" to "this is a
regression test". A case lists the tool calls it expects: each call takes a tool name and,
optionally, a JSON object of the arguments it must carry (see
[Checking which tool was called with which arguments](/concepts/evaluation/#checking-which-tool-was-called-with-which-arguments)).
An argument text that is not a JSON object stays marked and the cases cannot be saved
until it is fixed. A case can continue the conversation with follow-up turns, added,
removed and reordered in the same editor; each turn has its own query, expected output
and expected tool calls, and the eval run page shows every turn with its outcome and its
own run (see [Multi-turn cases](/concepts/evaluation/#multi-turn-cases)).

**Run now** runs the suite as its agent is. **Run options** runs it on another model of the
agent's provider, on an older version of a stored agent, or several times over, and states how
many times the agent is called before you start it (see
[Measuring another model](/concepts/evaluation/#measuring-another-model)). An agent registered
with a factory offers no model choice. An agent from a custom source keeps the model field; when
the source builds the agent itself (an `IAgentSource`), the run is refused and the screen shows
why. To compare two runs, tick two completed runs in the list: **Compare the two runs** opens the newer one with the older one as
its baseline (see [Comparing two runs](/concepts/evaluation/#comparing-two-runs)).

<a class="ui-shot" href="/screenshots/experiments.png"><img src="/screenshots/experiments.png" alt="The experiment list with per-arm results" width="2880" height="1800" loading="lazy" decoding="async" /></a>

An experiment splits live traffic between two versions of the same agent. The results
show per-arm counts, error rates, tokens, and durations — and make no claim about a
winner. The numbers are yours to judge.

## Approvals

<a class="ui-shot" href="/screenshots/approvals.png"><img src="/screenshots/approvals.png" alt="Pending tool approvals awaiting a decision" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Tool calls waiting on a human, with the arguments as they were recorded and an expiry.
When a registered [approval presenter](/concepts/governance/#approvals) resolves an
entity name and message for the call, the table shows that instead of the raw
arguments; a call the presenter could not resolve still shows the arguments, since
the presenter fails open. Approving or rejecting both resume the run — the model has
to see a result or a refusal and carry on.

Both answers ask once more before they are sent, and the second step spells out what
that answer sets in motion. It is here for a reason particular to approvals: the run
that asked the question never continues under its own id. It stays `AwaitingApproval`
for good and the decision opens a new run, so there is no second request to answer if
the first was answered by accident.

Below the tool calls, a **Workflow requests** panel lists the human requests that the
tenant's workflow runs wait on, across every workflow: the start of the request, when it
was asked, when it expires, and whether it is waiting or already answered. The filters show
the requests that wait for an answer (the default), the answered ones whose run still waits,
or both, for all workflows or one. A row opens the run's card, where the whole request is
read and answered. The panel is a separate record from the tool approvals above it, with its
own filters and its own pages. See [Workflow requests and time
limits](/concepts/workflow-requests/).

Standing "don't ask again" rules live under Governance, where they can be reviewed,
revoked, or written by hand with an argument condition (for example `amount <= 100`)
instead of an exact-argument fingerprint. The condition editor is a closed set of
comparisons, not a free-text expression box.

## Catalog

### Tools

<a class="ui-shot" href="/screenshots/tools.png"><img src="/screenshots/tools.png" alt="The tool list with each tool's JSON schema" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Tools with their generated JSON schemas — read-only, and permanently so. This screen
is where the code-only rule is most visible: you can see every tool an agent may use,
and there is no way to add one from here. A tool registered with `AddClientTool(...)`
carries a "client-side" badge: its declaration is still code-only, but its body runs
on the caller instead of the server. See
[Client-side tools and the embeddable widget](/guides/client-side-tools/).
A destructive tool carries a red badge, one that sends data outside the process an
orange one, and a tool with a declared permission or a non-default timeout shows both
next to it — see [Tools: authorization and timeout](/concepts/tools/#authorization-validation-and-timeout).

### Skills

<a class="ui-shot" href="/screenshots/skills.png"><img src="/screenshots/skills.png" alt="The skill list with its source, status and update columns, above the script grants panel" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Skills sit beside the tools. A skill is markdown instructions plus read-only resources
that an agent loads at run time, with approval. The editor shows the frontmatter, the
compatibility and license fields, the allowed-tool list, and the resources; the
markdown is stored as source text and the console does not render it.

This is the second place the code-only boundary is visible. A skill may carry
**scripts**, and the editor writes their content, but saving a script never lets it
run. The script grants panel below the list is where an administrator allows one: the
form shows the content that will run — the script, its argument schema, and the hash
— and grants exactly that content. A grant whose content changed afterwards is marked
stale, and its scripts do not run until it is granted again. A grant can carry an expiry,
which must be in the future; without one it has no end. The list shows when each grant
expires and marks an expired one, which no longer allows a run.

The list shows every skill an agent can name, with a **Source** column and filter:
**code** for a skill registered with `AddSkill`, **stored** for the tenant's own, and
**disk** for one read from a skill root. Only a stored skill is edited here. A code or
disk skill opens read only from **View**, with no delete; it ships with the deployment,
and its row has no update time. A grant for a disk skill pins no content, and the
review says so. The agent editor's skill picker lists the same three sources and marks
the code and disk ones.

### Models

<a class="ui-shot" href="/screenshots/models.png"><img src="/screenshots/models.png" alt="Registered model providers and their catalogues" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Providers and their configured models, with a health status served from cache.
A provider that implements no health check reports `Unknown`, which is not an error.
When a speech provider is configured, one more line says whether it answers, how many
voices it lists and how long the check took. The check reads the voice list; it generates
no speech.

### Knowledge

<a class="ui-shot" href="/screenshots/knowledge.png"><img src="/screenshots/knowledge.png" alt="The knowledge screen: the collections with their source counts, and the sources of the selected collection" width="2880" height="1800" loading="lazy" decoding="async" /></a>

The collections of the tenant with their source counts, and the sources of the one you
select. The selected collection is in the address, so a link keeps it. An operator
uploads a text, or reads a `.txt`, `.md`, `.csv` or `.json` file into the form: the
source ID is filled from the file name and can be changed, and the form says so before
an upload replaces a source that is already there. A new collection is created by its
first upload. A PDF or a DOCX is refused, because the server extracts no text. Deleting
a source asks first: the console keeps no copy of the text.

**Search** runs one query and shows each chunk's source, its position, its distance, its
score in hybrid mode, and its text — what an agent bound to the collection would get.
It runs only when you ask, because every query is an embedding call. When the tenant's
egress policy refuses the embedding provider, the screen shows the server's reason.

A reader sees the collections and can search, with no upload or delete. On a server
without a vector search store or an embedding generator the screen says how to register
one. [Knowledge and RAG](/guides/knowledge/) covers the setup.
### MCP

<a class="ui-shot" href="/screenshots/mcp.png"><img src="/screenshots/mcp.png" alt="Registered MCP servers and the tools discovered from them" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Remote MCP servers and the tools discovered from each. A server is a definition — an
endpoint, a transport and its headers. A credential header holds the **name** of the
configuration key its value is read from (`headerConfigurationKeys`), so the console never
holds a credential. Discovered tools carry the same
approval badges as code-defined ones, and refreshing a server re-reads its catalog
without a restart.

An administrator adds a server, edits it, and turns it on or off from its row. The name
of a stored server does not change, and a new server under a name that exists is refused.
[The header fields](#headers-of-a-webhook-or-an-mcp-server) work as they do for a webhook.
Turning **Require approval** off with an API key needs the `SecurityAdmin` scope too; a
refused save shows the server's own words.

## Governance

### Audit

<a class="ui-shot" href="/screenshots/audit.png"><img src="/screenshots/audit.png" alt="The audit trail, filterable by actor, action, and entity" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Who changed what, when, and from what to what — filterable by actor, action, entity,
and date range. Secret-looking fields are masked before anything is stored.

Quotas, retention policies, API keys, tenants, and tenant provider bindings and egress
policy (BYOK) have their own screens in the same area. The provider choices there are
the model providers and the speech providers together, each by the provider name a
policy uses; a name saved in a policy that no provider reports any more stays listed
until you remove it. The tenant panel also edits the tenant's tool policy and its quota rules:
the quota section reads and writes the rules of the tenant typed in the panel through
`/api/tenants/{tenantId}/quotas`, as the operator's own tenant, so a platform operator sets another
tenant's limit even while the console visits a tenant read-only. Skill script grants sit on the
Skills screen, next to the content they allow.

### Privacy

<a class="ui-shot" href="/screenshots/privacy.png"><img src="/screenshots/privacy.png" alt="The Privacy screen: a data subject id with Export, Preview erasure and Delete" width="2880" height="1800" loading="lazy" decoding="async" /></a>

For the administrator role. **Export** downloads one data subject's content as one JSON
document and says for how many sessions the conversation could not be read. Erasure is
three steps: type the id, **Preview erasure** for the row counts per table, then
**Delete** and type the id once more. **Delete** stays closed until the id on the screen
was previewed. The preview links the subject's runs that are still in progress; the
server refuses to erase while one is, and only then does a separate **Delete anyway**
box appear. It is for a run row that a crashed process left behind. The answer stays on
the screen and downloads as JSON: keep it, because the same request again counts 0.

While you [look at another tenant](#looking-at-another-tenant), the confirmation names
that tenant, and in a read-only view only **Export** works. Erasure does not reach the
knowledge base or an agent's [file memory](/guides/context-and-memory/). Both endpoints
need a registered `IDataSubjectResolver`; see
[Data subject rights](/concepts/data-subject-rights/).

### Tenants

<a class="ui-shot" href="/screenshots/tenants.png"><img src="/screenshots/tenants.png" alt="The Tenants screen: a form that adds a record above two tenant records" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Shown only to a caller with
[platform authority](/getting-started/security/#looking-at-another-tenant) on top of the
administrator role. It adds, renames and removes the tenant records of `/api/tenants`.
A record gives a tenant key its display name and puts the tenant on the list that remote
MCP tool discovery, the built-in retention fan-out and the quota usage metric read.
Adding one creates no tenant. Removing one keeps the tenant and its data, but discovery
no longer includes it, the metric stops reporting it, and retention sweeps it only if it
has a policy of its own; the screen says so above the list. Discovery and retention
always include the default tenant.
Each row links to the tenant panel in [Settings](#settings) with the key filled in, for
that tenant's provider bindings, egress and tool policy, and quota rules. A read-only view
of another tenant offers no such link.

### Triggers

<a class="ui-shot" href="/screenshots/triggers.png"><img src="/screenshots/triggers.png" alt="Inbound triggers with their target, payload mode, and signed-request URL" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Inbound triggers let an external system start a queued run with one signed request and
no API key. A trigger's editor shows the exact URL to configure in that system, the
target agent or workflow, and the name of the configuration key holding its signing
secret — see [Inbound triggers](/guides/inbound-triggers/).

### Transfer

<a class="ui-shot" href="/screenshots/transfer.png"><img src="/screenshots/transfer.png" alt="The Transfer screen: an export panel with the agents and workflows to choose from, and an import panel with a file picker" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Moves agents, workflows, stored skills and MCP servers between installations as one
`tracon.definitions` file. The **Export** panel lists your agents and workflows; leave
both lists empty to export everything, or tick some to start from them. *Prepare the
file* asks the server for the file and shows what it will hold, including the skills,
agents and MCP servers the chosen definitions need, and any warning, before *Download*
saves it. The **Import** panel takes a file and checks it first: the report lists every
item with what the import would do (*Create*, *New version*, *Update*, *Unchanged*,
*Refused*, *Blocked*, *Skipped*), the version an agent had in the source and the version
it will have here (`v4 → v7`), and the findings. Opening a row puts the definition the
target holds beside the one the file would write. *Apply* is lit only while a valid report
is on the screen and only for the administrator role; an operator can check a file and
cannot write it. The server enforces both. Nothing is written for a file with any refused
item. See [Move definitions between installations](/guides/move-definitions/).

### Diagnostics

<a class="ui-shot" href="/screenshots/diagnostics.png"><img src="/screenshots/diagnostics.png" alt="The diagnostics screen showing storage, migrations, and configuration" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Diagnostics answers "is this deployment actually wired up the way I think": which
stores are active, whether migrations are up to date, and what is pending.

It is opt-in because setup details are sensitive. Enable the Admin endpoint before
the screen can load it:

```csharp
app.MapTracon("/tracon", options =>
{
    options.EnableDiagnosticsEndpoint = true;
});
```

## Settings

<a class="ui-shot" href="/screenshots/settings.png"><img src="/screenshots/settings.png" alt="Settings: version, prefix, authentication method, active stores, theme, language" width="2880" height="1800" loading="lazy" decoding="async" /></a>

Version, prefix, authentication method, active stores, theme, and language.

The server tells its version and its stores only to a caller the other endpoints would
let in. The console reads them again once a token is accepted, so they appear after
sign-in. When the server still does not report them, Settings shows the version as
*not reported* and says the stores are reported only to a signed-in caller, and the top
bar shows no version.

### Webhooks

An administrator adds a [webhook subscription](/concepts/webhooks/), edits it, and turns
it on or off from its row. Turning it on or off saves the subscription as it is stored,
with that one switch changed, so it also sets its failure count back to zero. The name of
a stored subscription does not change, and a new one under a name that exists is refused.

**Deliveries** on a row lists the latest 20 deliveries with their status, response code,
attempt count and last error, and filters them by status. A `Failed` or `Dropped` delivery
has a **Redeliver** button, which [sends the same delivery again](/concepts/webhooks/#send-a-delivery-again).

### Headers of a webhook or an MCP server

Both forms edit the two header maps of the record:

- **Headers read from configuration** show each header name with the name of its
  configuration key. Add, change or remove rows. While OAuth is on for an MCP server,
  `Authorization` is not saved, because OAuth writes that header.
- **Plain headers** show their names only, because a read never returns a stored value.
  A save keeps them. **Rewrite all** replaces the whole map with the rows you type; with
  no row, the save removes every plain header.

When the address moves to another host, the form names the stored headers that will be
sent to the new host. Check the list before you save.

## Embeddable chat widget

`Tracon.UI` also builds a second, much smaller bundle: a floating chat widget
meant for a **different** page — your own product's site, not the console. It ships
from a separate Vite entry, with its own budget gate (30 KB gzip; current size:
2.7 KB), so console code cannot leak into it. `UseUI()` serves both; no separate
registration is needed.

```html
<script src="https://your-tracon-host/tracon/embed/embed.js"
  data-server="https://your-tracon-host"
  data-agent="support"
  data-api-key="sk_..."></script>
```

The widget calls the run endpoint directly from the embedding page's origin, so
[`AllowedOrigins`](/reference/configuration/) must list that origin —
empty by default, so a page you have not explicitly allowed is blocked by the
browser. See
[Client-side tools and the embeddable widget](/guides/client-side-tools/)
for the full walkthrough, including how the widget runs a client-side tool.

## Things worth knowing

- The console works under **any** prefix and learns it at run time
- Dark and light themes. A fresh console opens dark; Settings also offers
  "follow system", which then tracks the operating system
- English and Turkish; the default follows the browser. Server messages are shown as
  they are and never translated — the same failure has to read the same way in a log,
  a test, and a support ticket
- A command palette on `⌘K` / `Ctrl+K` reaches every screen, every recent run and
  session, and the few actions that are not a navigation
- The first `Tab` on any screen is "Skip to content". Every layer closes with
  `Esc` and hands focus back to whatever opened it
- Buttons the caller has no role for are hidden, based on what `/api/meta` reports.
  A screen your role cannot open says so — it does not show you an empty one
- Every list carries a labelled filter strip, and its "clear" appears only while
  something is actually narrowed. Empty lists say how to create the first entry,
  except where an empty list is the state you want: no approval waiting, no
  standing quota, no script grant, no auto-rollback rule
- Every failed request shows the server's own words and offers a retry in place,
  so a 500 is not a dead end that only a page reload escapes
- Loading is a skeleton sized to the rows that are coming, so arriving data does
  not move the page under the pointer
- Descriptions ride in tooltips that appear on hover **and** on keyboard focus and
  dismiss with `Esc`. The `title` attribute is used only for the full value behind
  something abbreviated — a relative time, a shortened identifier
- The token is kept in `sessionStorage` and is gone when the tab closes; theme and
  language live in `localStorage`
- An action that destroys something you cannot type back — an agent and its version
  history, a session's messages, an eval suite and its scores, an experiment's
  variant map, a skill and its scripts — asks once more before it runs. An action
  that is merely irreversible does not: deleting a schedule, a trigger, an MCP
  server or an approval rule stays one click, because the form beside it puts the
  same thing back. Both kinds say what they will do before you press them.
  Confirming everything is the same as confirming nothing
- The JavaScript budget is 300 KB gzip and is enforced by the build. The build
  prints the current measured size; documentation does not duplicate that value.
- Four run-time JavaScript dependencies, and the build fails on a fifth. Dialogs,
  menus, tooltips and the command palette are written against the platform rather
  than pulled from a component library. The browser's own `confirm()` is not used
  anywhere: it arrives in the browser's language rather than yours, and its default
  button is the one that says yes

### Editor boundaries

Every editor saves with a full replace, so each one sends back every field it
loaded, including the fields it has no control for. Saving without a change leaves
the record as it was; the agent and workflow editors send a text field nobody changed
back with its spaces and line ends. The header maps of a webhook or an MCP server are the
one case where the console leaves a field out: the API keeps a map that a save does not
send.

- The agent editor has no control for a few settings: the wait limits of sub-agents,
  the harness output token limit, the harness switches that turn off its skill and mode
  providers, the search limit of conversation memory, and a `todoCompletion` criterion's
  `modes`. It keeps them as they are and names them above the form; change them through
  code or the management HTTP API. The one thing it can do with `modes` is clear them all,
  which applies the criterion in every mode.
- A whole number beyond 2^53 in the provider settings or the metadata is rounded by the
  browser before it is sent, and the form says so. Set such a number through code or the
  management HTTP API.
- The seed field takes a whole number from -9007199254740991 to 9007199254740991, the range a
  browser number holds exactly. A larger seed is refused in the form, never rounded and sent.
  The API stores a 64-bit seed, so a stored seed beyond the range is read rounded: the field
  shows the error, and the agent cannot be saved until you replace the seed or clear it.
  Set a larger seed through code or the management HTTP API.
- A quota's agent and period identify the rule, so they are locked while you edit
  it. To move a rule, delete it and add a new one.

## Read next

- [Securing the endpoints](/getting-started/security/) — why the shell is
  exempt from the bearer layer
- [The HTTP API](/http-api/) — everything the console does, as requests
- [Client-side tools and the embeddable widget](/guides/client-side-tools/) — let a client execute approved tools through the widget contract.
  — a tool whose body runs in the browser, and the chat widget that runs it
