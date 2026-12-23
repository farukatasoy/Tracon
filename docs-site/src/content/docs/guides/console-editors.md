---
title: Console editors
description: "The console's agent and workflow editors, and the settings they have no control for."
---

The console creates and edits the agents and workflows that live in the database; a definition
from code is read-only. This page says what the two editors do, what they check before a save,
and which settings they have no control for. The screens around them are on
[The console](/ui/).

## Agent editor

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

### The Loop panel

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

### Instructions

The instructions panel also holds a culture-keyed section: add a culture tag
(`tr`, `de`, ...) with its own instructions text, and a run requesting that
culture picks it up (see [Culture-keyed instructions](/concepts/agents/#culture-keyed-instructions)).
The version diff screen shows each culture's text as its own section. With harness features
on, the harness panel also takes your own harness instructions.

### Advanced settings

The **Advanced** group at the end holds the settings most agents do not use. It is closed
until the definition has one of them. While a field in it keeps **Save** disabled, the
heading of the group says *Has an error*, so you see it with the group closed too:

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
is named above the form. Of a summarization model the editor shows the provider and the
name, and a save keeps its other settings. If you change the provider, the save drops its
additional provider settings: their keys belong to the old provider.

## Workflow editor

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

### What a save changes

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

### Versions and rollback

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

### Answers and time limits

The editor's **One answer per request** switch sets that mode for a stored workflow, and
the version comparison lists it as *Answers per request*. A run started by an answer shows
an *answers a request of run* link in its timeline, back to the run it answered. The
**Answer time limit** field sets how long a request may wait before its run is closed (see
[Workflow requests and time limits](/concepts/workflow-requests/)); the comparison lists it
too, and an empty field means no limit.

## Editor boundaries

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

- [The console](/ui/) — every screen, by the job you are doing.
- [Agents and definitions](/concepts/agents/) — what an agent definition holds, and how its versions work.
- [Workflows](/concepts/workflows/) — the patterns, functions and versions a workflow is built from.
