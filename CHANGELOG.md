# Changelog

All notable changes to Tracon are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

- **Every route finds a name that holds `/`.** An agent or a workflow defined in code as `support/v2` answered `404` on `/api/agents/support%2Fv2`, on its `run` and on the AG-UI endpoint, because the server does not decode `%2F` in a path. A `PUT` of a workflow, an eval suite, an experiment, a schedule, a trigger or a webhook stored the name still encoded, as `support%2Fv2`. All routes of Tracon now act on the name you encoded. The management API still refuses a new agent whose name holds `/`.
  What to do:
  - **If you saved a record through a path with `%2F`, its stored name holds the three characters `%2F`.** Save it again under the name you want, and delete the old one with `%252F` in the path (`DELETE /api/workflows/support%252Fv2`). A script that reads it with `%2F` now gets `404` until you do.
- **The call graph check follows a pinned version of an agent from a definition source.** It read pinned versions from the store only, so a cycle through version 1 of an agent of your own `IVersionedAgentDefinitionSource` was saved, and the run then spent tokens up to the depth limit. The check now reads the definition from the source the catalog runs. The pins of an agent defined in code are followed too.
  What to do:
  - Nothing. A definition with such a cycle that you already saved keeps running to the depth limit; its next save answers `400` with the code `cycle`.
- **The dashboard alert for waiting workflows goes away when the last request is answered.** It counted the runs with the status `AwaitingInput`, which an answered run keeps. It now counts the requests nobody has answered and opens the Approvals screen.
  What to do:
  - Nothing. `awaitingInputRuns` of `GET /api/stats` still counts the runs by status. An agent run that stopped at a question of an MCP server is not in the alert: only the next message of its session can answer it.
- **Changing the compaction strategy in the console keeps the other settings.** Choosing another strategy emptied the whole block, so the summarization model lost its temperature, limits and fallbacks, which no field shows. The editor now sends the stored settings back and names those the new strategy does not show. A trigger is left out when you change to `ContextWindow`, and a threshold when you leave it.
  What to do:
  - Nothing.
- **Breaking: an MCP server registration records its authorization server, and a client secret is not sent to another one after a restart.** The check compared with the stored token only, so with the `Memory` token store every restart removed it, and the next **Authorize** sent the client secret to whichever authorization server the MCP server named. The first authorization that succeeds now records the address in the registration (`oauthIssuer`, a new column of `mcp_servers`), and every later one is compared with it. You can also set `oauthIssuer` yourself, over `PUT /api/mcp-servers/{name}` or in the console, before the first authorization. A recorded address writes `mcp.oauth.issuer-recorded` to the audit trail. A registration with a client secret no longer has to be deleted when its authorization server moves: save it with the new client id, secret and `oauthIssuer`, then authorize. See [When a server names another authorization server](https://tracon.dev/guides/mcp-across-instances/#when-a-server-names-another-authorization-server).
  What to do:
  - **Apply the migrations** (`0083_mcp_oauth_issuer` on PostgreSQL, `0078` on SQL Server, `0071` on SQLite).
  - **For a registration with a client secret that was authorized before this version, set `oauthIssuer` now**, or authorize it once: until then nothing is recorded, and the first authorization still trusts the server the MCP server names.
  - **Breaking: if you implement `IMcpServerStore`, add `TrySetOAuthIssuerAsync`, store `McpServerDefinition.OAuthIssuer`, and keep the stored value when a save carries `null`.** Then run the new contract cases: `McpServerStoreContract.A_save_without_an_issuer_keeps_the_recorded_one` and `McpServerStoreContract.An_issuer_is_recorded_only_over_the_value_the_caller_read`.
- **Breaking: two agents no longer share one file memory.** The default in-memory file store ignored letter case, so `acme` and `ACME` read and overwrote each other's files; it now keeps them apart, as the SQL stores do. The files of an agent named `support/v2` lay inside the directory of `support`, on every store. File memory and text search are now refused for a name that holds `/` or `\`, or ends with a blank, and for `~workspace` in any letter case or Unicode form: saving such a definition answers `400`, and an agent defined in code does not compile. The in-memory store now also gives the time of a file's last change.
  What to do:
  - **Breaking: if an agent with `EnableFileMemory` or `EnableTextSearch` has such a name, rename it, or turn both off.** Its old files stay in the store under the old path; move or delete them there.
  - **If you register your own `AgentFileStore` and it ignores letter case, do not give two agents names that differ only in case.** Tracon cannot see that from the outside.
- **File memory of a name with letters outside ASCII is not reported as empty with invariant globalization.** The runtime cannot compare composed and decomposed letters there, so a directory a disk kept in the other form was missed and the answer was "0 files". With a file store of your own the file memory endpoints now answer `409` when such a directory could be the agent's.
  What to do:
  - Nothing.
- **A session, a conversation, an audited entity and an MCP prompt whose id holds `/` are found.** `GET` and `DELETE /api/sessions/{id}`, its `branch` and `workspace` routes, `/v1/conversations/{id}`, `GET /api/audit/{entity}` and `POST /api/mcp-servers/{name}/prompts/{prompt}` used `%2F` as it was sent, because the server does not decode it in a path: they answered `404`, an empty list or an encoded id. They now act on the id you encoded.
  What to do:
  - Nothing. If you deleted a session with such an id before, delete it again.
- **`Tracon.Client` sends a date parameter with its offset.** `startedAfter`, `from`, `before` and the other date parameters were written without an offset and without fractions of a second. The server reads such a value as UTC, so a `DateTimeOffset` with another offset moved the window by that offset.
  What to do:
  - **If you added the offset yourself to work around this, for example with `ToUniversalTime()`, you can keep it: the instant is the same.**
- **Breaking: a data subject export or erasure on a server that stores nothing answers `409`.** Without a SQL provider, `GET /api/data-subjects/{id}/export` returned an empty document and `DELETE /api/data-subjects/{id}` counted 0, which reads as "this person has no data". Both now answer `409` "No data subject storage". Content you keep outside SQL is still exported and erased: the copy of conversation memory in your vector store, and workspace files in a file store of your own.
  What to do:
  - **If a test or a script calls these endpoints on an in-memory server, expect `409` or register a SQL provider.**
- **Authorize on an MCP server whose token still works answers `409` "Already authorized".** It waited for an authorization address that never came, and then answered `502` "Could not connect to server".
  What to do:
  - Nothing.
- **`POST /v1/responses` lists its `409`, and three small corrections.** The document now describes the conflict answer both `/v1` endpoints give for a repeated `Idempotency-Key`. A redelivery whose job ran although the queue reported an error is written to the audit trail. `GET /api/meta` no longer reports roles that need a known caller, such as `canAdministerPlatform`, for an identity whose tenant is not in `AllowedTenants`.
  What to do:
  - Nothing.
- **A harness agent with compaction receives every new message and every tool approval.** The framework's compaction took a turn for one it had already seen when its last message was the same as before. A harness agent adds its todo list to every turn, and a text search before each turn can find the same text twice, so from the second turn on the model got the conversation of the turn before and never saw the user's new message. In an agent of either kind with compaction, a second tool approval in the same conversation failed the run or was answered as refused. The compaction is now told which messages it has seen.
  What to do:
  - Nothing. The first turn of an existing session after the update builds its compaction again, so a summarizing strategy can make one more summary call.
- **A harness agent sends an approved tool's call together with its result.** After a tool approval, the request of a harness agent held the tool's result without the call it answers, which a provider refuses with `400`. The call is now in its place.
  What to do:
  - Nothing.
- **Breaking: the Anthropic provider refuses a file it cannot send, as the OpenAI providers do.** The Anthropic client library left audio, video, JSON and other types out of the request without an error, and the model answered about a file it never saw. A file of the turn that the library has no part for now fails the run with `attachment_unsupported` (`422`) before anything is sent, or goes to a fallback link that can read it; a file of an earlier turn is a short note. The Google provider does the same with a reference to a hosted file, the one kind its library leaves out. See [What each provider sends](https://tracon.dev/guides/multimodal/#what-each-provider-sends).
  What to do:
  - **Breaking: if an agent on Claude gets audio, video or JSON files, add a fallback to a model that reads them, or send the content as text.**
- **Breaking: a file a tool returned no longer goes to the model as base64 text.** Chat Completions has no part for a file in a tool result, so the client library wrote its bytes into the request as base64. The model now gets a short note with the file's name, type and size, which says that it did not see the file. The same holds for the types the Anthropic library (audio, video, JSON) and the Google library (for example GIF, CSV and audio) have no part for, and for a file in a stored tool result of an earlier turn on every provider. A file that goes as a file still does.
  What to do:
  - **Breaking: if an agent on Chat Completions reads a text file that a tool returns, return the text itself from the tool.**
- **Every model call of a turn treats the turn's file alike.** With a fallback for a file the agent's own model cannot read, the call after a tool approval and a later iteration of a loop went back to the agent's own model, which answered with a note in the file's place. Both now go to the link that reads the file. In a sequential workflow, an agent after the one that answered about the file no longer fails with `attachment_unsupported`: it gets the answer and a note.
  What to do:
  - Nothing. If you gave a later agent of a workflow a fallback only for this, you can remove it.
- **A workflow request that a resume published again can be answered.** The run a resume started had no checkpoint until it made progress. An answer to it opened a stream that failed with "has no checkpoint", and in a `SingleAnswer` workflow it kept the request, so the first run answered `409` to any other answer. The resumed run now takes over the checkpoint it was resumed from. An answer that has no checkpoint to continue from, or names one the session does not have, is refused with `400` before anything is recorded.
  What to do:
  - **If a request is held by such a failed answer from before the update, release it with `POST /api/workflows/runs/{runId}/responses/{responseRunId}/abandon`.** An answer to a tool approval cannot be released: cancel the waiting run instead.
- **An answer stays closed while an older continuation of its run still works.** When a worker lost its lease while it was alive, two runs can continue one run. The release of an answer, a repeat of it and a resume looked at the newest only: when that one had failed, they went on although the older one was running or had completed. They now look at every continuation.
  What to do:
  - Nothing.
- **A run whose parameter value was masked can be replayed, resumed and approved.** `MaxParameterValueLength` was measured again on the recorded value, so a value that a content guard's mask made longer than the limit, or a schema default longer than the limit, refused the replay, the approval, the workflow step and the resume. The limit is now measured only on what the caller sends.
  What to do:
  - Nothing.
- **Breaking: every `tracon` command refuses an argument it does not take.** `health`, `eval`, `export`, `import` and `agent-skill` skipped an unknown option, so `tracon eval --min-pas-rate 0.9` ran the suite without its quality gate and exited `0`. They now follow the rule of the database commands: an unknown option, a word that belongs to no option, an option given twice, an option without its value and the `--name=value` form are argument errors (exit `1`), reported before a request is sent or a file is written. `--agent` and `--workflow` of `export` still repeat. `--help` after any command prints the usage and does nothing else; `tracon agent-skill --help` wrote the skill file before.
  What to do:
  - **Breaking: if a script passes an option a command does not take, remove it or correct its name.** The message names the option. For `tracon eval`, check first which gate your pipeline really had: a misspelled `--min-pass-rate` or `--max-failures` was never applied.
- **Breaking: a `todoCompletion` or `backgroundTaskCompletion` loop criterion that can never work is refused when the definition is saved.** `todoCompletion` reads the todo list, which `DisableTodoProvider` turns off; `backgroundTaskCompletion` reads background tasks, which an agent without callable agents, or with `SubAgents.CallMode` set to `Tool`, never starts. The criterion then failed on every iteration and the loop stopped after its first answer without a word. Saving, validating and importing such a definition now reports `loop_criterion_unavailable` (`400` on a save). A definition that is already stored, or written in code, still compiles and logs a warning. When the definition names an agent extension, which may add the provider, the report warns instead of refusing. The same now holds for the modes of `todoCompletion`: with `DisableAgentModeProvider` on, a mode provider an extension adds is seen, and the save is no longer refused.
  What to do:
  - **Breaking: if a save answers `loop_criterion_unavailable`, turn the todo list on, give the agent a callable agent that runs in the background, or remove the criterion.** Look for the same code in the log to find stored definitions.
- **An eval run and an experiment take a version of an agent that comes from a versioned definition source.** `POST /api/evals/{name}/run` with `agentVersion`, an eval schedule and `PUT /api/experiments/{name}` looked a version up in the definition store alone and answered `400` "has no version" for an agent of an `IVersionedAgentDefinitionSource`, although a run could use it. They now ask the source that serves the agent. An agent of a source that keeps no history is refused with that reason. An AG-UI run of such an experiment arm is checked against the client tools of the arm's version, not of the current one. An eval job whose pinned version was deleted after the start fails on its first attempt with `eval-run.version-not-found`.
  What to do:
  - Nothing.
- **An agent source that fails once no longer ends an eval run.** A source whose listing failed was read as "this agent has no definition". An eval run with `modelId` then failed for good on its first attempt, and one with case parameters failed every case. The attempt now fails and the job is tried again. The same mistake is corrected where a request got the wrong reason: an eval start, an eval schedule trigger, an experiment save and `POST /api/runs/{runId}/inject` answer `400` with `Agent source failed` (`Trigger failed` for the trigger), and a run with `parameters` and a replay answer `400` with `Agent compilation failed`; before, they said that the model could not be changed, the parameter was unknown, injection was not enabled or the agent had no definition. A workflow step, and a run that resumes after an approval, fail instead of dropping the parameter values and running on the defaults. `IRunInjectionService.InjectAsync` throws `TraconAgentSourceException` in this case.
  What to do:
  - If you call `IRunInjectionService` from your own code and register an `IAgentSource`, handle `TraconAgentSourceException`.
- **The `eval.completed` webhook names the model and the agent version on the first attempt.** `modelId` and `agentVersion` were `null` unless the job had been retried. The event is now built from the eval run as it was closed.
  What to do:
  - Nothing.
- **A step below a run takes the run's culture.** A step (`ITraconStepRunner`) with a `ParentRunId` recorded no culture, and the agents below it read their default instructions in a run requested with `culture: "tr"`. The step, its record and the agent runs below it now carry the parent's culture. An agent you resolve yourself inside the step reads the culture you resolve it with: pass `new AgentResolveOptions { Culture = TraconRunContext.Current?.Culture }`.
  What to do:
  - Nothing, unless your step resolves an agent itself and should follow the run's culture.
- **Breaking: `Tracon:Knowledge:Dimensions` above 2000 is refused at startup while `EnableKnowledge` is on for PostgreSQL.** The pgvector index of the knowledge tables takes at most 2,000 dimensions, and a larger value failed inside the migration `0001_vector` with the database's own words. The host, `tracon migrate` and `tracon migrate status` now name the setting and the limit before they connect. SQL Server and SQLite have no knowledge tables, and a `VectorData` store keeps the limit of its own index.
  What to do:
  - If your embedding model gives more than 2,000 dimensions, ask it for fewer, or keep the knowledge base in another store with `UseVectorDataKnowledgeStore` and turn `EnableKnowledge` off.
  - **Breaking: if you altered the `embedding` column to a larger size yourself, the host no longer starts with that setting; move the knowledge base to a `VectorData` store.**
- **A pending optional migration set is named with the option that applies it.** With `AutoApplyMigrations` off, the startup warning and the `503` "Database schema is not current" answer told you to run `tracon migrate`, which applies only the core set and answered `0 applied` when the read views or the knowledge tables were pending. They now name the set and give the command, for example `tracon migrate --read-views`. `tracon migrate` against a PostgreSQL server that does not answer waits for one connection timeout instead of two.
  What to do:
  - Nothing.
- **The dashboard says "Nothing needs attention." only when it knows.** The alerts ignored a provider health check that could not be read, and did not count tool calls that wait for an approval. They now show the error, count the requests that wait on the Approvals screen and link there. A role that cannot decide approvals reads that they are not counted. The models screen also shows why the health of the providers cannot be read; before, every badge said "unknown". An approval of a run that was not queued is answered in its own stream and is not in this count.
  What to do:
  - Nothing. The HTTP API did not change.
- **The console keeps the settings of a summarization model when you change its provider or name.** The agent editor shows only those two fields, and a change to either one removed the others (temperature, output limit, fallback models, provider settings) on the next save. They now stay. A new provider drops only the additional provider settings, because their keys belong to the old provider and the server refuses them.
  What to do:
  - **If you changed the summarization provider or model of an agent in the console, compare its versions and set the lost settings again over HTTP.**
- **A run page and its replay panel stop loading when the server fails.** A `5xx` on the trace, the recorded input or the agent's version list was requested again without end. The console now tries twice more and then shows the error with **Try again**. A trace or a list of tool calls that cannot be read no longer reads as "No span is recorded" or "No tool call".
  What to do:
  - Nothing.
- **A `Boolean` run parameter with no default shows that nothing is chosen.** The playground and the workflow run panel drew an unticked box, which looks like `false`, while no value was sent; a required one kept **Run** disabled for no visible reason. It is now a list: *Choose true or false* for a required parameter, *Not set* for an optional one, and the default's own text when the default is another word than `true` or `false`. A parameter whose default is `true` or `false` stays a box.
  What to do:
  - Nothing.
- **A closed settings group that keeps Save disabled says so.** The **Advanced** group of the agent and workflow editors and the **Sampling and tool use** group show *Has an error* on their heading while a field in them is not valid.
  What to do:
  - Nothing.
- **Two small console corrections.** A confirmation dialog could show an enabled button that did nothing after an action that ended at once. The run options of an eval suite no longer state "Agent calls: 0" while the cases load.
  What to do:
  - Nothing.

- **The console's name fields apply their rule before they send.** The rule of five fields (the name of an MCP server, a schedule, an eval suite and an experiment, and the lane of a schedule) was a `pattern` the browser could not compile, so it was ignored and the form sent any value. The browser now stops such a value, a name with a space for example, with its own message. The schedule, eval suite and experiment forms state the rule under the name: letters a-z or A-Z, digits, `_` and `-`. The API accepts other names, such as `support.v2`; only the console's form refuses them, and existing records are not affected.
  What to do:
  - Nothing. A record that already has such a name can still be opened and saved; the name field of a stored record is not checked.
- **A data subject id that holds `/` is exported and erased.** `GET /api/data-subjects/{id}/export` and `DELETE /api/data-subjects/{id}` passed `%2F` to your `IDataSubjectResolver` still encoded, because the server does not decode it in a path: the resolver found nothing, the answer was `200` with no rows and the subject's data stayed. The resolver, the audit entry and the erasure now get the id as you encoded it; a literal `%2F` sent as `%252F` stays literal.
  What to do:
  - **If an erasure of such an id counted 0, run it again.**
  - If your resolver decodes `%2F` itself, remove that.

- **Breaking: the typed clients read the free-form members of messages, content and tool calls by key.** The published OpenAPI document described 30 dictionaries as a bare `type: object`: the `additionalProperties` of the message, content and annotation types, and the `arguments` of a tool call. `@tracon/client` typed them `Record<string, never>`, so no key could be read or written, and `Tracon.Client` typed them `object`. The document now gives each a value schema. In `@tracon/client` they are `{ [key: string]: unknown }`; in `Tracon.Client` they are `IDictionary<string, object>`, where each value is a `JsonElement` and a JSON `null` is a `null` reference. The changed members are `AIAnnotationBase.additionalProperties`, `AIAnnotationCitationAnnotation.additionalProperties`, `AIContentBase.additionalProperties`, `AIContentCodeInterpreterToolResultContent.additionalProperties`, `AIContentDataContent.additionalProperties`, `AIContentErrorContent.additionalProperties`, `AIContentFunctionCallContent.additionalProperties`, `AIContentFunctionResultContent.additionalProperties`, `AIContentHostedFileContent.additionalProperties`, `AIContentHostedVectorStoreContent.additionalProperties`, `AIContentImageGenerationToolResultContent.additionalProperties`, `AIContentInputRequestContent.additionalProperties`, `AIContentInputResponseContent.additionalProperties`, `AIContentMcpServerToolResultContent.additionalProperties`, `AIContentTextContent.additionalProperties`, `AIContentTextReasoningContent.additionalProperties`, `AIContentToolApprovalRequestContent.additionalProperties`, `AIContentToolApprovalResponseContent.additionalProperties`, `AIContentToolCallContent.additionalProperties`, `AIContentToolResultContent.additionalProperties`, `AIContentUriContent.additionalProperties`, `AIContentUsageContent.additionalProperties`, `AIContentWebSearchToolResultContent.additionalProperties`, `ChatMessage.additionalProperties`, `ToolCallContentCodeInterpreterToolCallContent.additionalProperties`, `ToolCallContentImageGenerationToolCallContent.additionalProperties`, `ToolCallContentMcpServerToolCallContent.additionalProperties`, `ToolCallContentWebSearchToolCallContent.additionalProperties`, `AIContentFunctionCallContent.arguments` and `ToolCallContentMcpServerToolCallContent.arguments`. The JSON the server sends did not change.
  What to do:
  - **Breaking: if you use `Tracon.Client` and read one of these members as a `JsonElement`, read it as a dictionary.** Where the member was `((JsonElement)message.AdditionalProperties!).GetProperty("source")`, it is `message.AdditionalProperties!["source"] is JsonElement source`. Keep that test: a JSON `null` value is a `null` reference, and a cast of it to `JsonElement` throws.
  - In TypeScript, code that wrote to one of these members did not compile before. Code that handed a value on as a narrower type, which `never` allowed, needs a check now.

- **`POST /v1/responses` and `POST /v1/chat/completions` list their `501`.** Both answer `501` when a request carries `Idempotency-Key` while idempotency support is disabled, and the OpenAPI document did not say so. `Tracon.Client` now throws `TraconApiException<OpenAIErrorEnvelope>` for it.
  What to do:
  - Nothing. The server answered this way before.
- **A file attached before the first message of a playground chat now belongs to that chat's session.** The console uploaded it without a session id, so the session did not list it, and the `attachments` retention target treated it as orphaned. The console now reserves the conversation id before the first upload and sends the message in the same session; a chat that is never sent leaves no session. A file still uploading when you start a new chat or switch agents no longer lands in the new one.
  What to do:
  - Nothing. A file attached this way before the change stays without a session.
- **The console has a way to six operations it could only reach over HTTP.** The dashboard alerts offer an administrator **Fill in missing costs** for runs without a price. A session shows its **Attachments** (download, and delete for an operator) and, after a live voice conversation, its **Voice** records. The models screen says whether the configured speech provider answers. A skill script grant takes an optional expiry. The playground estimates the tokens of a message longer than 2,000 characters. A job now links to its own target: before, every job linked its target to an agent page, which was wrong for workflow, webhook and retention jobs. A failed or canceled job that a worker attempted says where to start its work again, to a role that can get there, and `settings?webhook=<name>` and `settings?section=retention` open that part of the Settings screen.
  What to do:
  - Nothing. The HTTP API did not change.
- **Breaking: the console resumes a failed or canceled workflow run, and the checkpoint list carries only what names a checkpoint.** The run page of a workflow run that ended `Failed` or `Canceled` offers an operator **Resume**: from its latest checkpoint, or from another checkpoint and definition version they pick. The resume is queued, carries an `Idempotency-Key`, asks first because the steps after the checkpoint run again, and opens the new run; the old run is not changed. `GET /api/workflows/runs/{runId}/checkpoints` now returns `checkpointId`, `parentCheckpointId`, `createdAt` and `stateMafVersion` for each checkpoint. It no longer sends `id`, `tenantId`, `sessionId`, `runId`, `stateSchemaVersion` or `state`; `state` was always an empty object, because the list never read the workflow's saved state. In both generated clients the type `WorkflowCheckpointRecord` is replaced by `WorkflowCheckpointSummary`. `IWorkflowCheckpointStore` and its `WorkflowCheckpointRecord` did not change.
  What to do:
  - **Breaking: if you read one of the removed fields from the checkpoint list, drop it; `checkpointId` is what a resume takes. If your code names the generated type `WorkflowCheckpointRecord`, rename it to `WorkflowCheckpointSummary`.**
- **An eval run with `modelId` now runs that model.** `POST /api/evals/{name}/run` recorded `modelId` on the eval run and on nothing else: every case ran on the agent's own model, so a result could say a model had passed that was never called. Each case run now calls and records `modelId`, the agent's fallback models do not run in such a run, and the agents it calls keep their own models. An agent without a definition Tracon compiles (a factory agent or an agent source's own) now answers `400`, and a schedule that names a model for one is skipped with a warning. The console offers **Run options** (model, version and repetitions) on a suite, and two completed runs of the list can be compared.
  What to do:
  - **Do not trust the pass rate of an earlier run whose model is not the agent's own: it was measured on the agent's own model. Run it again.**
  - **If you pass `modelId` for a factory agent or an agent source's agent, remove it; the request is refused now.**
- **The dashboard counts the range you select, and an error row opens the runs it counted.** The model, token, agent, error and feedback panels counted every run whatever range was selected; they now count the selected range, and the alerts still count every run; the alerts also show the error when their statistics cannot be read, instead of "Nothing needs attention.". An error class opens the run list on the failed runs of that class in the same window, child runs included, and its sample message opens that run. The run list keeps its filters in the address, so a reload, a new tab and the back button keep them, and it filters by kind, error class and start time; an eval run carries a badge. `GET /api/runs` takes `errorClass` (`Unknown` also returns failed runs without a class) and `startedBefore` (exclusive), and `RunQuery` has `ErrorClass` and `StartedBefore`. The in-memory store now counts a failed run that carries no error as `Unknown`, as the SQL stores do.
  What to do:
  - **If you implement `IRunStore`, apply `RunQuery.ErrorClass` and `RunQuery.StartedBefore` in `QueryRunsAsync`**: a store that ignores them answers the filtered request with every run. `RunStoreContract` checks both: the new cases `RunStoreContract.Query_filters_by_error_class` and `RunStoreContract.Error_class_filter_does_not_return_another_tenants_runs`, and `RunStoreContract.Query_filters_by_start_time`, which now also sets the exclusive upper bound.
  - **Breaking for a generated C# client: `TraconApiClient.TraconListRunsAsync` takes `errorClass` and `startedBefore` before `cancellationToken`.** A call that passes the token by position must name it.
- **The console edits the settings its agent and workflow editors kept without a control.** An **Advanced** group of the agent editor holds run parameters, the shared instructions block, static MCP resources, provider settings, the response cache and metadata; the workflow editor declares run parameters with the same rows, and the harness panel takes harness instructions. MCP skills and resources are picked from what the server publishes, and picking a skill pins its content. A stored setting that has no control is named above the form. A save without a change also sends text fields back as stored: the editors trimmed names, descriptions, instructions and handoff reasons on every save. A required parameter whose default is empty no longer keeps **Run** disabled in the playground and the workflow run panel.
  What to do:
  - Nothing. The HTTP API did not change.
- **Authorize works again after an MCP server moves to another authorization server, and a registration with a client secret stops instead of following it.** The server's **Authorize** answered `502` "Could not connect to server", because the MCP SDK refuses a changed authorization server for a configured client id. For a registration without a client secret (a public client, or a client ID metadata document), **Authorize** now starts a new authorization at the new server; the old token stays stored until the new one arrives. A registration with a client secret gets `409` with both server addresses, and that request sends nothing to the new server. The check compares with the server of the stored token. With no token to read (a new registration, a restart or a second instance with the `Memory` token store, a cache entry that ended or cannot be read) nothing is compared, and **Authorize** sends the client secret to whichever server the MCP server names. Both outcomes of a seen change write `mcp.oauth.authorization-server-changed` to the audit trail. The background connection does not follow the change: it fails as before, and the log names both servers. See [When a server names another authorization server](https://tracon.dev/guides/mcp-across-instances/#when-a-server-names-another-authorization-server).
  What to do:
  - **If a server with a client secret answers `409`, check the new authorization server, then delete the MCP server and add it again with a client id and secret registered there.**
  - **With the `Memory` token store, check which authorization server an MCP server names before you authorize it again after a restart or on another instance.**

- **The same refusal of a remote MCP skill is written to the audit trail once an hour, and every refusal is counted.** A content pin that no longer matched wrote one `mcp.skill.rejected` entry on every run of the agent. The entry is now written once an hour for the same tenant, server, skill and reason, by each instance; an entry whose write failed does not start the hour. The warning in the log is written for every refusal, and the new counter `tracon.mcp.skill.rejections` (`TraconDiagnostics.McpSkillRejectionCounterName`, tagged `tracon.mcp.server.name`) counts every one.
  What to do:
  - **If you count `mcp.skill.rejected` audit entries to notice a stale pin, alert on `tracon.mcp.skill.rejections` instead.**
- **Breaking: the console has a knowledge screen, and `IVectorSearchStore` has a new member, `ListCollectionsAsync`.** The screen (*Configure* → *Knowledge*) lists the tenant's collections and their sources, uploads a text or a `.txt`, `.md`, `.csv` or `.json` file, deletes a source after a confirmation, and runs a search that shows which chunks an agent gets. The agent editor turns knowledge search on and picks the collection. The new `GET /api/knowledge` lists the collections with their source counts (`KnowledgeRead`), as `KnowledgeCollectionSummary`. An upload, and a delete that removes something, now writes an audit entry, `knowledge.upload` or `knowledge.delete`, with the collection and the source and never the text. Both stores Tracon ships implement the member.
  What to do:
  - **Breaking: if you register your own `IVectorSearchStore`, add `ListCollectionsAsync`.** Return the tenant's collections ordered by name (ordinal), each source counted once, and no collection without a source. Then run the new contract cases: `VectorSearchStoreContract.A_collection_whose_last_source_is_gone_is_no_longer_listed`, `VectorSearchStoreContract.A_source_of_many_chunks_is_counted_once`, `VectorSearchStoreContract.Another_tenant_does_not_see_the_collections`, `VectorSearchStoreContract.Collections_of_tenant_identifiers_that_differ_only_in_case_are_listed_together` and `VectorSearchStoreContract.The_collections_of_a_tenant_are_listed_in_ordinal_order_with_their_source_counts`.

- **A knowledge source whose id holds `/` can be deleted.** `DELETE /api/knowledge/{collection}/documents/{sourceId}` answered `204` for an id such as `guides/refunds.md` and left the source in place, because the server does not decode `%2F` in a path. A collection name the server does not accept now answers `400` on the list and delete endpoints instead of `500`.
  What to do:
  - Nothing. If you deleted a source with such an id before, delete it again.
- **Breaking: a `todoCompletion` loop criterion that names a mode the agent does not have is refused when the definition is saved.** The criterion compares the current mode with `modes` with exact case, so a misspelled name (`exeucte`, or `Execute`) never matched and nothing said so. Saving, validating and importing such a definition now reports `loop_criterion_mode_unknown` (`400` on a save). The names are those of `HarnessSettings.Modes`, or the framework's `plan` and `execute` when the definition names none; with `DisableAgentModeProvider` the agent has no mode and every name is refused. A definition that is already stored, or written in code, still compiles and logs a warning. An agent extension can set the modes of a definition that names none: such a definition is not refused, the validation report warns for a name other than `plan` and `execute`, and the compiled agent logs a warning for a name that is not one of its modes.
  What to do:
  - **Breaking: correct the names in `modes` before you save such a definition again, or leave `modes` empty to apply the criterion in every mode.** The console does not edit the names; its new **Clear modes** button on the criterion empties the list.

- **Breaking: `POST /api/skill-script-grants` refuses `expectedContentHash` for a name that no stored or code skill carries.** Such a grant covers only scripts on disk, which are never pinned: the hash was ignored and an unpinned grant was written. It is now `400`, and neither a grant nor a `script.grant` audit entry is written. A request without the hash is granted as before (`201`); the console sends none for such a name.
  What to do:
  - **Breaking: if your automation sends `expectedContentHash` for a skill that exists only on disk, or for a name that does not exist yet, remove it.** If you meant to pin a stored or code skill, check the name.

- **A `DescribeTool` declaration that matches no tool is reported.** A declaration is matched by name, so a misspelled one left the real tool with the defaults: an `External` effect and no approval, and nothing said so. After the first completed run of a compiled agent, Tracon now logs one warning, once per compilation, that names the extension, the declared name and the tools of the agent's extensions that the run offered. An agent that is compiled for every run, such as a run with parameter values or a run of a tenant with its own provider key, logs it on every run. The run is not affected.
  What to do:
  - If you see the warning, correct the name in `DescribeTool`. A tool that only some runs offer can cause it; the declaration still applies when the tool is offered.
- **Breaking: a webhook delivery that failed or was dropped can be sent again.** A receiver that was down longer than the attempts last did not get a queued event: the history kept the payload and nothing sent it. An event raised while a subscription is off still creates no delivery. `POST /api/webhooks/{name}/deliveries/{id}/redeliver` (role `Admin`, scope `PlatformAdmin`) makes a `Failed` or `Dropped` delivery `Pending` and queues it again with the same delivery id and body; the address, headers and signature are taken anew. It answers `202`, `409` for a `Pending` or `Delivered` delivery, for the second of two requests and while publishing is off, `400` for a disabled subscription and `404` for another subscription's delivery. It is audited as `webhook.redelivered`. In the console the delivery history now shows each error, filters by status and has a **Redeliver** button. New in both clients: `TraconRedeliverWebhook`.
  What to do:
  - **Breaking: if you implement `IWebhookStore`, add `TryReopenDeliveryAsync`.** It is one conditional write: a `Failed` or `Dropped` delivery of the given tenant becomes `Pending`, and exactly one of several concurrent callers gets `true`. Then run the new contract cases: `WebhookStoreContract.A_canceled_token_stops_a_reopen_and_leaves_the_delivery`, `WebhookStoreContract.A_delivery_is_reopened_only_for_its_own_tenant`, `WebhookStoreContract.A_delivery_that_ended_without_success_is_reopened_as_pending`, `WebhookStoreContract.A_delivery_that_is_waiting_or_was_accepted_is_not_reopened` and `WebhookStoreContract.Concurrent_reopens_of_one_delivery_let_exactly_one_win`.
  - Nothing else. Deduplicate on the delivery id, as for any retry.
- **A run keeps the culture it was requested with.** A run started with `culture` went to its culture's instructions, but the continuation after an approval decision, an automatic continuation after a crash and a replay ran on the default instructions, so a conversation could change language after an approval. The run record now holds the requested text (`RunRecord.Culture`, `culture` on `GET /api/runs` and `GET /api/runs/{id}`, and a `culture` column of `runs_v1`), these three paths use it, a sub-agent's run records the culture it inherited, and the console shows it on the run. A `culture` longer than 85 characters in a request is now refused with `400`; in a job payload written by hand it still runs, and the record holds no culture. A custom `IRunStore` must write `RunStartInfo.Culture`, keep it when a second write of the same run carries none, and return it, including from `ClaimOrphanedRunsAsync`; the `RunStoreContract` cases check this.
  What to do:
  - **Apply the new migration set before you start the new version.** It adds one nullable column to `runs`; runs written before it have no culture and continue on the default instructions, as before.
  - If you store runs in your own `IRunStore`, add the column and run the new contract case `RunStoreContract.A_run_keeps_its_requested_culture`.
- **The console exports and erases a data subject's content and manages tenant records.** An administrator gets a **Privacy** screen: it previews the row counts per table, then erases after the id is typed again, asks separately before erasing over a run in progress, and saves the answer and the export as JSON. A platform administrator gets a **Tenants** screen that adds, renames and removes the records of `/api/tenants`, says on the screen what a removal stops for that tenant (MCP tool discovery, the built-in retention sweep, the quota usage metric), and links each to the tenant panel in Settings. `GET /api/meta` reports `roles.canAdministerPlatform` (the Admin level and platform authority, by the rule the tenant routes apply) and `protocol.unresolvedConversationsHeader` (the export count header under a renamed identity). The discovery answer also no longer reports the version, the stores or the protocol names to a request that presents an unknown or revoked key beside an authorization policy, which the other endpoints refuse with `401`.
  What to do:
  - Nothing. Export and erasure still need SQL storage and a registered `IDataSubjectResolver`.
- **An administrator can list, read and erase an agent's file memory.** A plain agent shares it among all its sessions and users (a harness agent keeps a folder per session), and no deletion of a session, a data subject or the agent reaches it. `GET /api/agents/{name}/file-memory` lists the files, `…/file-memory/file?path=` returns one as a text attachment, and `DELETE /api/agents/{name}/file-memory` erases the whole directory, also for a deleted agent. The endpoints need the `Admin` policy and the `AgentsAdmin` scope, and the console shows the list with an **Erase file memory** button on the agent's page. The erasure writes the audit entry `agent.file-memory.erased` (the agent and the number of files) first and deletes nothing when it cannot be written, so the fail-closed audit operations are ten. The endpoints answer `409` for a name whose directory can hold another agent's files: an agent named below it, and, with a file store other than the SQL ones, a name that differs only in letter case or Unicode form. A directory such a store keeps under another spelling counts as the agent's only when an agent has exactly the name; otherwise the answer is `409`.
  What to do:
  - Nothing to keep the current behaviour: no deletion calls the new endpoint on its own. To answer a data subject request, check the file memory of the agents the person used.
  - If your `IAuditLog` or your alerts name the fail-closed actions, add `agent.file-memory.erased`.

- **A workflow that ends while an agent step waits for a tool approval closes that step again with tool payloads off or cut.** When the request expired unanswered, or the run was canceled, the workflow run closed and the step's run stayed `AwaitingApproval`: with `RecordToolPayloads` off its closing event named no request, and a payload that an approval presenter's text took past `MaxPayloadLength` could not be read. With the option off, the step's `run.awaiting-input` event now holds the `requestId` of each call and nothing else; the tool's name and the presenter's text stay out.
  What to do:
  - Nothing for new runs. A step that is already stuck stays `AwaitingApproval`; cancel its run to close it.

- **A workflow run says when the answer of one of its agent steps is cut off or filtered.** A step whose model stopped at its output token limit or its context window, or whose text the provider's content filter stopped, said so in the step's own run only: the workflow completed, and nothing in its run or its stream said that an answer was incomplete. The workflow run now writes a `Custom` event of type `tracon.workflow.step-incomplete` (`RunEventCustomTypes.WorkflowStepIncomplete`) with `executorId` and `reason` (`output_limit`, `context_window` or `content_filter`), for the agents of a pattern and for the agent steps of a node list or a graph built in code. The workflow stream sends it as an `event` frame, and the console names the step on the run's transcript. The workflow does not fail because of it.
  What to do:
  - Nothing. A client that reads the first `Custom` event of a workflow run as its own must select by `customType`.

- **`workflow.request.pending` is recorded before an event sink hears that the run waits.** The webhook was published after the sinks, so a sink that answered at once could start the run of the answer before the notice of the request was queued. The delivery is now recorded after the request is pending and before the first sink hears `RunAwaitingInput`. The order in which HTTP deliveries reach a receiver is still not promised, and a client that polls the waiting requests can answer before the webhook arrives.
  What to do:
  - Nothing.

- **The `run.awaiting-input` event of a waiting workflow names its requests with `RecordToolPayloads` off.** Its payload was `null` with the option off, so a client that follows the stream could not name the request to answer. It holds `requestId` and `portId` only. The same event of an agent run that waits for an approval or an input is `null` as before.
  What to do:
  - Nothing. The option does not keep what a workflow request asks out of the store: the `WorkflowRequest` event carries the prompt or data, as before.

- **Breaking: a content guard that cannot inspect content fails the run as `content_guard_failed`, not as a model provider failure.** When a guard's service answered with an error or did not answer, the run was recorded as a failure of the model provider (`ProviderError` with the Azure guard), and when the failing inspection was of a tool result or of the answer, the model fallback chain tried the next link and could return its answer as a success. Such a failure is now `TraconContentGuardException` with error type `content_guard_failed` and the new class `ContentGuardFailed`: no fallback link is tried and the circuit breaker does not count it, a non-streaming run and the `/v1` endpoints answer `503` instead of `502`, and the job queue and a workflow node retry treat it as transient. The text of a third-party guard's exception is left out of the run record, the response, the span and the log, because it can quote the content; `InnerException` names its type and keeps its stack trace, and is not the object the guard threw. In a live voice session, text a guard cannot read is now not spoken and the delegated run keeps its own end; a failed inspection there could record the run `Canceled`. `Tracon.Azure.ContentSafety` gets `Audience` for the Microsoft Entra token scope of a sovereign cloud.
  What to do:
  - **Breaking: if you alert on `ProviderError` or `502` to notice a moderation outage, alert on `ContentGuardFailed`, `content_guard_failed` or `503`.**
  - **Breaking: if your code catches the exception type your guard throws around an agent run, catch `TraconContentGuardException`. Its `InnerException` is not that object; log what you need inside the guard.**
  - **Update a generated C# client together with the server: an older one cannot read a run with the new class and fails the call.**
  - In a sovereign cloud with `CredentialFactory`, set `Tracon:ContentGuard:AzureContentSafety:Audience`.

- **Breaking: a file the OpenAI client library cannot send fails the run instead of being left out.** A turn with Ogg audio or a video on an OpenAI, Azure OpenAI or compatible model, WAV or MP3 audio on the Responses API, or a PDF address on Chat Completions went out without the file, the model answered as if it had read it, and the run was `Completed`. Such a turn is now refused before anything is sent, with error type `attachment_unsupported` (`TraconAttachmentUnsupportedException`); run endpoints that have not started their answer reply `422`, and the job queue and the workflow node retry do not repeat it. A model fallback link that can read the file takes the turn, with the reason `attachment_unsupported` on `ModelFallbackUsed`. A file of an earlier turn, or of a message a context provider added, goes to the model as a short note with its name and type, so a conversation that once held such a file keeps working; so does a file a loop judge or the compaction summarizer quotes.
  What to do:
  - **If your client keeps the history itself, remove a refused message before the next request.** A refused turn got no answer, so it is refused again.
  - **Breaking: if users attach audio or video to an agent on an OpenAI model, add a fallback to a provider that reads it, or transcribe the file before the run.**
  - Nothing for images, inline PDFs and text files: they are sent as before.

- **Breaking: `tracon migrate`, `migrate status` and `state-check` take the storage settings your application runs with, and refuse an argument they do not take.** The tool knew the defaults only: it applied and listed the core set, and for an application with its own `SchemaName` or `TablePrefix` it created or read the default `tracon` schema (`tracon_` tables). The three commands now take `--schema` (PostgreSQL, SQL Server) and `--table-prefix` (SQLite); `migrate` and `migrate status` also take `--read-views` and, on PostgreSQL, `--knowledge --dimensions <n>`, which creates the knowledge tables of this release too. `--knowledge` without `--dimensions` is refused, because the vector column is created with that size and is never altered; a column that already has another size is refused before anything is written, and one that another run creates in the meantime is reported after the migrations (exit `2`). The three commands skipped what they did not know: a misspelled `--table-prefix`, `--help` or a stray word ran the command on the defaults. An unknown option, an option the provider does not take, a word that belongs to no option, an option given twice, a missing value, an invalid name and a connection string the driver cannot read are now argument errors (exit `1`), reported before a connection is opened and without repeating a value; `--help` prints the usage and runs nothing. A connection string with an unquoted `;` in its password ended in an unhandled exception that printed the rest of the password. A migration the database refuses now prints one line and exits `2` instead of ending in an unhandled exception.
  What to do:
  - **If your application sets its own schema name or table prefix and your deployment runs `tracon migrate`, add `--schema` or `--table-prefix`.** Without it the tool prepared the default schema; a `tracon` schema nothing reads may be left in your database.
  - **If you enable the knowledge base or the read views, add `--knowledge --dimensions <n>` or `--read-views` to the step.** Without them the tool warns on standard error when the database already has the set.
  - **Breaking: if a script passes these three commands an argument they do not take (`migrate --json`, for example), remove it.** `state-check` still takes `--json`.

- **The console edits a webhook subscription and an MCP server, and turns each one on and off from its row.** Both forms only added records before: turning a paused subscription on or changing an address meant typing the record again under its name, and extra headers could not be entered. Both forms now edit the headers. A header read from configuration shows its key name; a plain header shows its name only, and a save keeps the stored values unless you rewrite them all. A new record under a name that exists is refused in the form instead of replacing the stored one.
  What to do:
  - Nothing. The HTTP API did not change.

- **Breaking: the content of an agent's MCP resources is no longer part of its instructions.** It reaches the model as one user message before the latest question, which says it is reference material; the content guards read it as `Document`, and it joins each model call, so neither the conversation history, a compaction nor the saved session keeps it. Before, the resource text joined the system instructions and no guard read it.
  What to do:
  - **Breaking: if your agent relied on a resource to give it orders, move that text into `Instructions`. A registered guard can now block or mask a resource, and the run ends with `content_blocked` on a block.**

- **A content guard reads the parameter values a caller supplies and the name and description of a remote MCP skill.** Both are written into the instructions, which no guard reads. A masked value is what the model, the run record and the tools of the run get; a blocked value ends the run with `content_blocked` before the model is called; a skill a guard masks or blocks is not offered. A value equal to the parameter's default is not read. A workflow run reads its own values too, before any step: a masked value is what its record, its function nodes and its steps get, and a blocked one ends the run and its stream with `content_blocked`.
  What to do:
  - **If your guard must not judge these texts, check `ContentGuardContext.Source`: a parameter value is `UserMessage`, a skill's name and description are `Document`.**

- **An administrator can release a workflow answer that keeps its request locked.** A single-answer request stayed closed when the run its answer started failed after it received the answer, or was removed: the same answer only followed it or could not start it again, and any other answer was `409`. `POST /api/workflows/runs/{runId}/responses/{responseRunId}/abandon` (role `Admin`, scope `RunsWrite`, optional `reason`) records the answer as `Abandoned`, lists the request as unanswered again and lets it take a new answer. The release is written to the audit trail as `workflow.response.abandoned` before anything changes, and a registered `IRunAuthorizationHandler` is asked for `RunAccess.Cancel` on the waiting run. `runId` is the run the answer was given to, or another run of the session that holds the same request. It is refused with `409` while the answer's work runs, waits or completed, when no run can take a new answer to the request, and for a tool approval unless its queued job ended before any worker took it. The console has a **Release answer** button on the waiting run's request card. New in both clients: `TraconAbandonWorkflowResponse`.
  What to do:
  - **Breaking: if you implement `IWorkflowResponseStore` or `IWorkflowRequestStore`, add `AbandonAsync` and `MarkUnansweredAsync`.** Then run the new contract cases: `WorkflowResponseStoreContract.Abandoning_a_record_frees_its_claim_without_a_replacement`, `WorkflowResponseStoreContract.An_abandoned_or_unknown_record_is_not_abandoned_again`, `WorkflowResponseStoreContract.Another_tenant_cannot_abandon_a_record`, `WorkflowResponseStoreContract.Concurrent_releases_of_one_record_let_exactly_one_abandon_it`, `WorkflowResponseStoreContract.An_abandon_that_races_a_replacement_lets_exactly_one_of_them_take_the_record`, `WorkflowRequestStoreContract.Taking_back_an_answer_unmarks_only_the_open_rows_that_still_name_its_run`, `WorkflowRequestStoreContract.A_closed_row_keeps_its_answer_mark_when_the_answer_is_taken_back` and `WorkflowRequestStoreContract.Another_tenant_cannot_take_back_an_answer_mark`.

- **A workflow answer can be given again after its run was erased, when nothing shows that the workflow received it.** After a data subject erasure removed the run an answer started, the same answer was `409` for good. It now starts the work again when the record is still `Accepted`, no job of that run is working and no run continues it; a tool approval stays `409`. A recovery continuation now records its delivery on the answer's record too. That record is best-effort, so an answer that is no tool approval can still be applied a second time: when the record could not be written and the run is gone or has no checkpoint, or when no run of the answer has a checkpoint left (for example, after retention removed them).
  What to do:
  - Nothing.

- **A workflow run whose step failed right after an answer is no longer recorded `Completed`.** When the step failed before the runner had read what the answer set going, the failure was lost: the run closed `Completed` with no output and no error, although the step had thrown or had been refused (by a spent quota, a run time ceiling or a revision limit, for example). The runner now reads those events, and the run closes `Failed` with the error.
  What to do:
  - Nothing.

- **Breaking: a tool approval answer is started again, or released, only when its queued job ended before any worker took it.** A tool approval whose run stopped was started again, so an approved call could run twice: when the run's events or the record of the delivery could not be written, or when the run's checkpoints were gone. The same answer now follows the stopped run unless it was queued and its job ended before any worker took it. A streamed approval is never started again, a queued one whose job is missing is `409` instead of getting a new job, and a queued repeat of a stopped run with no job is `409` instead of `202`. When the job of a queued tool approval cannot be written and reads back as missing, the answer is given up at once and can be given again. This is about a repeated answer and a release: the recovery of an interrupted run still runs its step again.
  What to do:
  - **Breaking: if the run of a tool approval stopped, cancel the waiting run (`POST /api/runs/{runId}/cancel`) and start the workflow again.**
  - If you implement `IJobStore`, keep `JobRecord.StartedAt` from the first lease, in `ReleaseInterruptedAsync` too. `JobStoreContract.Leasing_marks_Leased_and_increments_the_attempt` and `JobStoreContract.ReleaseInterruptedAsync_returns_to_pending_and_gives_the_attempt_back` now check it, and the new `JobStoreContract.A_job_that_ended_is_never_leased_again` checks that a cancelled, completed or failed job is not leased.

- **Breaking: a workflow request whose time limit passed takes no answer.** While a run waited on two requests and one of them expired, an answer to the expired one still started a run. It is now refused with `400` (`This request expired.`) before any run opens. The repeat of an answer given in time still follows its run.
  What to do:
  - **Breaking: if your code answers requests late, treat `400` on an expired request as final.**

- **Breaking: an error that an OpenAI, Azure OpenAI or compatible server puts inside a `200` answer fails the call.** The OpenAI client skipped an `error` event of a stream and an `error` object in a buffered body, so a generation that broke in the middle was recorded `Completed` with a partial or empty answer, and no fallback, circuit breaker or `run.failed` webhook reacted. The call now fails with the server's error, on Chat Completions and on the Responses API. An error that names a status or a known kind (`invalid_request_error`, `rate_limit_exceeded`) is judged by that status; any other one is transient. A stream that ends with neither a finish reason nor `[DONE]`, an empty one included, is an unreadable answer and transient too.
  What to do:
  - **Breaking: if you run a compatible server that ends its streams with neither a `finish_reason` nor `data: [DONE]`, its runs now fail. Make the server send one of the two.**
  - **Expect failed runs, fallbacks and `run.failed` webhooks where a broken answer used to count as a success.**

- **A text file reaches a model behind OpenAI, Azure OpenAI or a compatible server.** The adapter has no part for a `text/*` file and left it out without an error, so the model answered a question about a file it never saw. Its text is now part of the message, with the file name in front, below the content guards: a guard still reads it as a file.
  What to do:
  - Nothing. The text counts as input tokens, so a question about a large text file costs more than before.

- **A tool that a `ChatClientSlot.Turn` ring adds is not run a second time when the model falls back.** The fallback chain kept its list of completed calls above the ring, so a call the first model had made ran again when the next model asked for it with the same arguments. The recorded result is now given back, as for every other tool.
  What to do:
  - Nothing.

- **A delegation of a provider-hosted live voice session asks the tenant's quota.** The run it starts was opened without the question `POST /api/agents/{name}/run` asks. When the quota is spent, no run starts and the caller hears that the usage limit is reached.
  What to do:
  - **If a tenant with a spent quota used live voice, its delegations now stop. Raise the quota if they should go on.**

- **Breaking: a structured response is checked against the format the run asked for.** `agent.RunAsync<T>(…)` and any run whose own options carry a `ResponseFormat` sent that format to the model, but `IStructuredResponseValidator` got the definition's schema and could refuse a correct answer. `StructuredResponseValidationContext` now carries the run's own `Kind`, `Schema` and `SchemaName`.
  What to do:
  - **Breaking: with `Tracon:StructuredResponse:Enabled` on, a run that asks for JSON only in its own options is now checked too. If your validator knows schemas by name, let it accept the ones your code asks for.**

- **`tracon.runs` counts a run that something other than its runner ended.** An approval or a request that expired, a run whose process stopped and a queued run that was canceled closed without being counted. `tracon.run.duration` still holds only the runs their own runner ended.
  What to do:
  - **If an alert compares the counts of `tracon.runs` and `tracon.run.duration`, they can differ now.**

- **Breaking: `Tracon:Images:Model` stops the host at start instead of being ignored.** The key moved to the provider in this version; a host that still set it started without a model and failed at its first image call. The message names the new key, as it does for the two removed scheduling keys.
  What to do:
  - **Breaking: write the model as `Tracon:Images:Providers:{name}:Model` and delete the old key.**

- **A migration that fails with an error that closes the connection reports the database's reason.** The host or `tracon migrate` reported `Connection is not open`, or a failed rollback, instead: after a fatal PostgreSQL error, a SQL Server error of severity 20, or the internal error PostgreSQL 12 raises for a knowledge vector column over 2000 dimensions. A data subject erasure that fails on such a connection keeps its own error too.
  What to do:
  - Nothing.

- **The published list of configuration keys names the chat price keys the host reads.** It named five keys under `Tracon:Pricing:Providers`, and the host has never read a price there: `Tracon:Pricing:Providers:*:*:InputCostPerMillionTokens`, `Tracon:Pricing:Providers:*:*:OutputCostPerMillionTokens`, `Tracon:Pricing:Providers:*:*:CachedInputCostPerMillionTokens`, `Tracon:Pricing:Providers:*:*:CacheWriteCostPerMillionTokens` and `Tracon:Pricing:Providers:*:*:CacheWriteLongCostPerMillionTokens`. The keys it reads are `Tracon:Pricing:{provider}:{model}:Input`, `Output`, `CachedInput`, `CacheWrite` and `CacheWriteLong`.
  What to do:
  - **If your configuration sets a price under `Tracon:Pricing:Providers`, move it to `Tracon:Pricing:{provider}:{model}`.** It never counted toward a run's cost.

- **`AzureOpenAIProviderOptions.MaxRetries` (`Tracon:Providers:AzureOpenAI:MaxRetries`) sets how often the client sends a failed call again, from `0` to `10`.** Left out, the client's own three apply. It works like the option of the OpenAI provider. Google needs none: its client sends a failed call once.
  What to do:
  - Nothing unless you want another count.

- **The parameter dictionaries a tool or a workflow step reads are read-only.** `AgentRunScope.Parameters` and the parameters of a workflow context were the run's live dictionary, so a cast let one tool change what the next one saw. A write through a cast now throws `NotSupportedException`.
  What to do:
  - **If your tool wrote to the dictionary through a cast, copy it first.**

- **An open MCP task is asked once for each poll.** A server that answered `tasks/get` with an `input_required` result was asked eleven times in a row, whatever `TaskMinPollInterval` said, because the MCP client repeats such a request at once. The call now fails at the first such answer, with a message that says what the server did.
  What to do:
  - Nothing.

- **One unreadable entry no longer hides an MCP server's other skills.** A `null` or incomplete entry in a server's skill list failed the whole list with a `502` that gave no reason. The entry is left out and logged, and the other skills are listed.
  What to do:
  - Nothing.

- **A retention rule for `document_embeddings` that cannot work is named at start.** The rule covers the PostgreSQL knowledge tables; with `UseVectorDataKnowledgeStore()` the chunks live in your own collection and the rule deletes nothing. The host now logs a warning.
  What to do:
  - **If you see the warning, delete old chunks in your vector store yourself, or remove the rule.**

- **Breaking: the agent run stream sends citations, hosted content, context and tool progress while the run goes on.** `POST /api/agents/{name}/run` writes a `custom` frame for `tracon.citation`, `tracon.content`, `tracon.context` and `tracon.tool.progress` the moment the run records it, with the same data `GET /api/runs/{id}/events` serves, so with `RecordToolPayloads` off the frame holds no payload either. Before, a `custom` frame came only right before `done`. Every run that calls a model now sends at least the `tracon.context` frame. Only the run the request started sends these. The AG-UI endpoint sends the same four as `CUSTOM` events named `<prefix>.citation`, `.content`, `.context` and `.tool.progress`, also while a tool call is still running, and a `tracon.content` event of a hosted call now carries its `toolCallId`.
  What to do:
  - **Breaking: if your client reads every `custom` frame of the run stream as a notice about the finished answer, select by `customType`.**

- **An MCP tool's progress is recorded and shown.** A tool call that `Tracon.Mcp` makes inside a run now carries a `progressToken`, and the server's `notifications/progress` become `tracon.tool.progress` events of the run. The server is not trusted: at most `MaxEventsPerCall` events (100) for one call, no two closer than `MinInterval` (1 second), and only increasing, finite, non-negative values. With `RecordToolPayloads` off the numbers are recorded and the server's message is not. New public API: `RunEventCustomTypes.ToolProgress`, `TraconMcpOptions.ToolProgress` and `McpToolProgressOptions`. Set `Tracon:Mcp:ToolProgress:Enabled` to `false` to send no token. With `Tracon:Mcp:EnableTasks` on, a server that offers the MCP Tasks extension is not asked for progress, because a task reports none.

- **The console shows what an answer rests on.** In the playground and on a recorded run, each citation is a card with its host, hosted tools (web search, code interpreter, hosted MCP) are cards, a note says how many messages the model saw and from where, a running MCP tool shows its progress, and a cut-off, filtered or quota notice is a badge. A citation's address becomes a link only when it is an absolute `http` or `https` address, opened with `rel="noopener noreferrer"` and no referrer; any other address is plain text.

- **A streamed citation no longer records an "unrecognized content" event beside it.** The OpenAI Responses adapter sends a citation on an otherwise empty content; the run records the citation alone.

- **An MCP server that signs in with OAuth can identify Tracon with a client ID metadata document, so no client has to be registered by hand.** `McpServerDefinition.OAuthClientRegistration` (`oauthClientRegistration` on the request) takes `PreRegistered`, the default and the behaviour as before, or `ClientMetadataDocument`. With a document, the client id is `{OAuthCallbackBaseUri}api/mcp-servers/{name}/oauth/client-metadata`, the client is public, no client secret is sent, and `oauthClientId` and `oauthClientSecretConfigurationKey` must be empty. `TraconEndpointOptions.MapMcpOAuthClientMetadata` (default `false`) publishes that document on an anonymous route that reads no store and takes only the server name and the configured address; `OAuthCallbackBaseUri` must be HTTPS. Tracon never registers a client dynamically (RFC 7591): the MCP SDK is never handed an empty client id, also for a stored OAuth server without one, which is now skipped; before, the SDK registered a client for it and kept the returned secret with the token. A change of the kind, or of the callback base for a document client, gives no token of the old client to the new one. Migration: `mcp_servers.oauth_client_registration` (PostgreSQL `0081`, SQL Server `0076`, SQLite `0069`), `0` for existing rows. New public API: `McpOAuthClientRegistration`, `McpServerDefinition.OAuthClientRegistration`, `McpServerRequest.OAuthClientRegistration` and `TraconEndpointOptions.MapMcpOAuthClientMetadata`.
  What to do:
  - **If you implement `IMcpServerStore`, persist `OAuthClientRegistration` and run `McpServerStoreContract` again.** `McpServerStoreContract.Every_field_of_a_server_survives_a_round_trip` now checks the field, and `McpServerStoreContract.Saving_a_server_again_changes_its_client_registration` is new.
  - **To use a document, set `Tracon:Mcp:OAuthCallbackBaseUri` to an HTTPS address the authorization server can reach, turn `MapMcpOAuthClientMetadata` on, and save the server with `oauthClientRegistration: "ClientMetadataDocument"`.**
  - **Save a document server only after every instance runs this version, and delete or disable such servers before you roll back.** An older instance does not read the kind: it presents a placeholder client id that the provider refuses, and it cannot authorize the server. It never registers a client.

- **An agent can load a skill that a remote MCP server publishes.** Name it by server and skill name in the new `AgentDefinition.McpSkills` (`mcpSkills` in `POST`/`PUT /api/agents`, and "MCP skills" rows in the console's agent editor). With `UseMcp()`, Tracon reads the skill at run time over the tenant's own registration of the server, through the MCP Skills extension; nothing is copied into the skill store. The text is third-party input: `load_skill` and `read_skill_resource` always ask for approval (`Skills.DisableReadApproval` with `McpSkills` is refused with `400`, so such an agent cannot be exposed over A2A or MCP), no standing approval rule and no approval policy approves them and "do not ask again" writes no rule for them, every file is checked against the SHA-256 digest the server declares for it, an optional `ContentSha256` pins the `SKILL.md`, and no script runs. The approval request of such a read is Tracon's own (`entityType` `mcp-skill`, naming the server and whether the skill is pinned), and `WorkflowPendingRequest.ReadsRemoteSkill` marks one that waits in a workflow. A refused skill is in the audit trail as `mcp.skill.rejected`. An unreachable server, or one without the extension, offers nothing and the run goes on. Saving an agent that names more skills than `TraconOptions.Skills.MaxSkillsPerAgent` now answers `400`; before, it was saved and failed at every run. `GET /api/mcp-servers/{name}/skills` lists a server's skills with their digests. New public API: `McpSkillReference`, `WorkflowPendingRequest.ReadsRemoteSkill`, `AgentDefinition.McpSkills`, `AgentDescriptor.McpSkills`, `AgentDefinitionRequest.McpSkills` and `TraconMcpOptions.MaxSkillsPerServer` (100). `Tracon.Mcp` now references `ModelContextProtocol.Extensions.Skills` 2.5.0: one new package for a host that references `Tracon.Mcp` without `Tracon.AspNetCore`.
  What to do:
  - **If you serve a remote skill, review its `SKILL.md` and pin it with `ContentSha256`.** Without a pin, a change on the server reaches the next run.
  - **If you implement `IAgentDefinitionStore`, keep `McpSkills`.** `AgentDefinitionStoreContract.SaveAsync_round_trips_all_definition_fields` checks it.
  - **If you write an `IAgentSource` that builds descriptors, copy `McpSkills`, or an agent with remote skills passes the external-surface check.**

- **Breaking: `/v1/responses` refuses a `file_id`.** An `input_file` or `input_image` part that named a provider file was sent to the model with the server's own provider key, so a caller who knew the identifier of another caller's file, for example a copy Tracon made of another tenant's attachment, could read it. The request is now `400`, as it already was on `/v1/chat/completions`.
  What to do:
  - **Send the content inline:** `file_data` for a file, a `data:` or `http(s)` URL in `image_url` for an image.

- **AG-UI shares the screen's state and reloads a conversation.** `TraconAGUIOptions.AcceptState` gives a request's `state` to the model as a data document of that turn alone, at most `MaxStateBytes`, never stored; an agent that brings its own model client, or a host with run recording off, answers it with a `400`. `StateSnapshotTools` and `StateDeltaTools` name server-side tools whose JSON results become `STATE_SNAPSHOT` and `STATE_DELTA` events. With `SendMessagesSnapshot`, a request with no new input returns the thread's conversation as `MESSAGES_SNAPSHOT`, at most `MaxSnapshotMessages`, after the run gates and the session read authorization, without documents, context provider messages, approvals or reasoning, and masked by the content guards. A conversation whose history does not record which messages a context provider added (a history provider of your own, or a code agent with its own model client and the framework's in-memory history) is not returned: the request answers with a `CUSTOM` event, `tracon.snapshot_unavailable`. All of it is off by default. See [AG-UI front ends](https://tracon.dev/guides/ag-ui/#shared-state).

- **Breaking: AG-UI `context` reaches the model for its turn alone and is limited to `MaxContextBytes` (262144 bytes).** Before, every turn's context was stored in the conversation, so the model read each earlier screen again next to the current one. It is now never stored in the history, on any history provider; the run's recorded input still holds it. An agent that brings its own model client, and a host with run recording off, keep it as before. More than `MaxContextBytes`, or more than 256 items, is a `400`.
  What to do:
  - **Breaking: if the model has to see an earlier turn's context, send it again with each request.**
  - **Breaking: if your front end sends more than 262144 bytes of context, raise `MaxContextBytes`.**
  - **Breaking: context that an earlier version stored stays in the conversation.** The model keeps reading it in those threads; a new thread has none.
  - **Breaking: a run that is approved from the approval inbox continues without the `context`.** It was never stored, and only the front end has it.
  - **Breaking: if a context provider (memory, knowledge, text search) or an agent decorator of yours reads the `context` from the agent's messages, it no longer finds it.** It joins the model request, where chat client rings, content guards and telemetry see it.

- **The knowledge base can live in any `Microsoft.Extensions.VectorData` store: `UseVectorDataKnowledgeStore()`.** Register a `VectorStore` (a `CommunityToolkit.VectorData.*` connector, for example) and an embedding generator, and `search_knowledge` and `/api/knowledge/*` work without the PostgreSQL knowledge tables; `TraconVectorDataKnowledgeOptions` sets the collection name (`tracon_knowledge`) and the distance function (`VectorDataKnowledgeDistance`). Tracon embeds the text itself, so tenant checks, metering and pricing do not change. One physical collection holds every tenant's chunks; every call filters by tenant and collection, and every record read back is checked again, so a connector that drops the filter fails the call instead of returning another tenant's text. It wins over the PostgreSQL knowledge store, and your own `IVectorSearchStore` wins over it. Hybrid search works when the connector's collection implements `IKeywordHybridSearchable`; such a search takes no `MaxDistance` (`NotSupportedException`). It was measured with the PgVector and in-memory connectors; see [Knowledge](https://tracon.dev/guides/knowledge/) for the table and the limits.
  What to do:
  - Nothing unless you want it: without the call, a host behaves as before.

- **`Tracon.Testing.Contracts.Xunit` ships `VectorSearchStoreContract` for `IVectorSearchStore`, in a family of its own, `ContractCoverage.KnowledgeContracts`.** The store coverage check (`StorageContracts`) does not ask for it. Its keyword scenarios run when the store declares `SupportsKeywordSearch`; override `SupportsMaxDistanceWithKeywordSearch` with `false` when the store refuses a maximum distance with a keyword search. Its cases are the three cancellation cases every store contract inherits (`VectorSearchStoreContract.Canceled_token_throws_on_read`, `VectorSearchStoreContract.Canceled_token_throws_on_write_and_leaves_no_trace` and `VectorSearchStoreContract.The_write_this_contract_checks_can_be_read_back`) and `VectorSearchStoreContract.The_store_expects_the_dimensions_it_was_created_with`, `VectorSearchStoreContract.Results_are_ordered_by_ascending_cosine_distance`, `VectorSearchStoreContract.The_distance_does_not_depend_on_the_length_of_the_vectors`, `VectorSearchStoreContract.MaxDistance_leaves_out_farther_chunks`, `VectorSearchStoreContract.Top_limits_the_number_of_hits`, `VectorSearchStoreContract.A_top_below_one_is_refused`, `VectorSearchStoreContract.A_blank_tenant_collection_or_source_is_refused`, `VectorSearchStoreContract.A_chunk_of_the_wrong_length_is_refused_and_nothing_is_written`, `VectorSearchStoreContract.Two_chunks_with_one_index_are_refused_and_nothing_is_written`, `VectorSearchStoreContract.A_chunk_comes_back_as_it_was_written`, `VectorSearchStoreContract.A_rewritten_source_keeps_only_the_new_chunks`, `VectorSearchStoreContract.A_rewrite_with_fewer_chunks_leaves_none_of_the_old_ones`, `VectorSearchStoreContract.A_rewrite_with_no_chunk_removes_the_source`, `VectorSearchStoreContract.A_source_with_many_chunks_is_listed_once_and_deleted_whole`, `VectorSearchStoreContract.A_source_whose_chunk_indices_start_above_zero_is_listed`, `VectorSearchStoreContract.Deleting_a_source_removes_that_source_only`, `VectorSearchStoreContract.The_sources_of_a_collection_are_listed_once_each_in_order`, `VectorSearchStoreContract.A_collection_nobody_wrote_is_empty`, `VectorSearchStoreContract.Another_collection_of_the_same_tenant_is_not_read`, `VectorSearchStoreContract.Another_tenant_sees_nothing_in_a_collection_of_the_same_name`, `VectorSearchStoreContract.Tenant_identifiers_that_differ_only_in_case_name_one_tenant`, `VectorSearchStoreContract.Uploads_of_one_source_at_once_all_succeed_and_leave_one_set_of_chunks`, `VectorSearchStoreContract.A_cancelled_call_leaves_the_store_as_it_was`, `VectorSearchStoreContract.A_keyword_search_finds_a_chunk_the_vector_ranking_leaves_out`, `VectorSearchStoreContract.Keyword_search_results_are_ordered_by_score_then_distance`, `VectorSearchStoreContract.A_keyword_search_does_not_cross_the_tenant_or_the_collection`, `VectorSearchStoreContract.A_query_without_a_word_ranks_like_the_vector_search`, `VectorSearchStoreContract.Characters_of_a_search_syntax_are_read_as_text` and `VectorSearchStoreContract.A_maximum_distance_with_a_keyword_search_limits_the_vector_ranking_or_is_refused`. The PostgreSQL knowledge upload now answers `400` for two chunks with one index; the database refused them before.
  What to do:
  - **If you implement `IVectorSearchStore`, run `VectorSearchStoreContract` against it:** it expects `ArgumentException` for a `Top` below 1 and for two chunks with one index, and nothing written.

- **A workflow run is no longer recorded `Completed` by chance before the framework has run it.** A run reads the framework's events until the framework halts, and a halt could come before the turn that starts or resumes the run was taken. A resume of a run that waits for an answer (`POST /api/workflows/runs/{runId}/resume`, `IWorkflowRunner.ResumeStreamingAsync`) was then recorded `Completed` and listed no request to answer. More rarely, a new run was recorded `Completed` with no output. The run is now read until that turn has run.
  What to do:
  - **Nothing for new runs.** The source run of an affected resume still waits: answer or resume it again. Start an affected new run again.

- **A content guard block answers `422 content_blocked` on the OpenAI-compatible endpoints.** `/v1/chat/completions`, `/v1/responses` and a run replay answered `502` for a block. A `/v1/chat/completions` stream named it `upstream_error`, and a `/v1/responses` stream error carried only its message. A stream now names `content_blocked`, and a stream stopped by the run budget or another stop of Tracon's own names that stop; the Responses stream error event carries it in `code` too.
  What to do:
  - **If your client retries a `502` from these endpoints, a blocked request is now a `422` and will not be retried.**

- **Breaking: content guards read more of a model call, and name its sources.** A system or developer message of the request is now inspected, as `UserMessage`; before, a `system` message was not inspected at all (a caller of `/v1/chat/completions` or `/v1/responses` could put anything there). The agent's instructions (`ChatOptions.Instructions`) are still not inspected, nor are the instructions of the compaction summarizer, the loop judge and an evaluator. A run's `documents`, an AG-UI `context` entry and what a context provider retrieved (text search and conversation memory included) are `Document`; before, they were `UserMessage`. A text guard now reads an attached `text/*` file as a `Document`, and a text file in a tool result as its text instead of base64. An attached text file it cannot read (over 1 MiB, or not UTF-8, or UTF-16 or UTF-32 with a byte order mark) blocks the run as `Tracon.ContentGuard/text-file-not-inspectable`; one inside a tool result replaces that result, like any result that cannot be inspected. A session whose history already holds such a file is blocked on every later turn. An A2A caller's message metadata can no longer set Tracon's own marks. Hosts with no content guard are unaffected.
  What to do:
  - **Breaking: if a guard of yours treats `UserMessage` and `Document` differently, expect documents and retrieved context as `Document`.**
  - **Breaking: if your own code puts its instructions in a system message of a model call, move them to `ChatOptions.Instructions`, or your guards will read them as a user's text.**
  - **Breaking: if a guarded agent takes text files that are larger than 1 MiB or not UTF-8, convert or split them.**

- **A new package, `Tracon.Azure.ContentSafety`, guards the model calls of every provider with Azure AI Content Safety.** `AddAzureContentSafetyGuard()` turns on Prompt Shields (user, system and developer messages as user prompt attacks; tool results, documents, attached text files, retrieved context and earlier model turns as document attacks), text moderation on input and output, and image moderation. It calls the service's REST API (`2024-09-01`) with an API key or a Microsoft Entra `TokenCredential` and takes no Content Safety SDK. It fails closed: a request that fails after its retries or an incomplete answer fails the run, a text past the segment cap (`text/too-large`) and an image the service cannot read (`image/not-inspectable`) are blocked. Allowed verdicts are cached per tenant under a hash of the content. The package is not in the meta package.
  What to do:
  - **Nothing unless you want it: add the package and call `AddAzureContentSafetyGuard()`.** See the Azure AI Content Safety guide.

- **Content guards can inspect binary content.** `IMediaContentGuard`, registered with `AddMediaContentGuard<TGuard>()`, sees the bytes of every `DataContent` of a model call: images and other media in messages (system messages included), in tool results, in hosted tool outputs and in `data:` addresses, in both directions. It allows or blocks; a `Mask` decision blocks. A blocked image of the request is recorded as `[content_blocked]`; an image a tool returned stays in the tool call record and its event, blocked or not. With no media guard registered nothing changes. With one, the text guards read a tool result without the bytes of its images, audio and video. New public API: `IMediaContentGuard`, `MediaGuardContext`, `AddMediaContentGuard<TGuard>()`.
- **An agent definition tunes the file text search, the context-window compaction, the harness modes and the skill instruction.** `MemorySettings.TextSearchTime` (`BeforeEachTurn`, the default, or `OnDemand`) and `TextSearchCitationsPrompt`; `CompactionSettings.ToolEvictionThreshold` and `TruncationThreshold` for the `ContextWindow` strategy (0.5 and 0.7 stay the defaults); `HarnessSettings.Modes` (1 to 16 `AgentModeSettings`) and `DefaultMode`; `SkillSettings.InstructionPrompt`, which must hold `{skills}`. An on-demand search is a tool named `search_files` that runs through the tool chain: tenant tool policy, authorization, validation, budget, timeout, output limit and the call record. A setting that cannot take effect is refused when the definition is written, with its own code: `text_search_settings_without_text_search`, `compaction_threshold_without_context_window`, `invalid_compaction_threshold`, `agent_modes_without_mode_provider`, `invalid_agent_mode`, `invalid_skill_instruction_prompt`. While a definition names modes, an agent extension cannot change `HarnessAgentOptions.AgentModeProviderOptions`. The console agent editor, the OpenAPI document and both clients carry the new fields. A store you write keeps them with the rest of each settings record; `AgentDefinitionStoreContract.SaveAsync_round_trips_all_definition_fields` checks it.

- **A hosted tool search defers function tools on the `openai-responses` provider.** `HostedToolKind.ToolSearch` and `HostedToolKinds.ToolSearch`: register a `HostedToolSearchTool` with `AddHostedTool`, and the model loads the deferred function definitions only when it searches for them. A name in `DeferredTools` that is no function tool of the agent stops the compilation, and so does a tool search with nothing to defer (the API refuses it). The call of a loaded tool runs through the tool chain as any call does. It needs a model with tool search (`gpt-5.4` or later). On a streamed turn Tracon keeps the namespace of a loaded tool's call, which the Microsoft.Extensions.AI adapter drops and the API requires. Azure OpenAI, Anthropic, Google and the Chat Completions surface do not report the kind.

- **Eval cases can be multi-turn, and every turn is judged on its own.** `EvalCase.FollowUpTurns` (`followUpTurns` over HTTP, at most 20 turns in all) adds user messages after `query`. The run sends each turn with the earlier turns' real answers, tool calls included, as history, without a stored session and with one agent run per turn; `EvalCaseResult.TurnResults` (`turnResults`) records each turn's run, outcome and scores. The case passes when every turn ran and passed; a turn whose run fails or stops at an approval ends the conversation, a failed check does not. The console edits the turns and shows each one, and `tracon eval` prints the turns that failed. New public API: `EvalCaseTurn`, `EvalTurnResult`, `EvalCase.FollowUpTurns`, `EvalCase.GetTurns`, `EvalCase.MaxTurns`, `EvalCaseDraft.FollowUpTurns`, `EvalCaseResult.TurnResults`. Migrations PostgreSQL `0079`, SQL Server `0074` and SQLite `0067` add two nullable columns and rewrite no row. A single-turn case keeps its stored row, its request body, its scores and its diff; the answers of the cases and eval-run endpoints now also carry an empty `followUpTurns` and `turnResults`. `toolCalled`, `toolCallsPresent`, `toolCallArgsMatch` and `hasImageContent` read only the response of the turn they judge, which for a single-turn case is what they read before, also when an evaluator of yours copies the items.
  What to do:
  - **If you implement `IEvalStore`, write and read `FollowUpTurns` and `TurnResults`, and run `EvalStoreContract`.** A store that drops them runs a multi-turn case as a single turn. Its new cases are `EvalStoreContract.ReplaceCasesAsync_round_trips_the_follow_up_turns_in_order`, `EvalStoreContract.AddCaseAsync_stores_the_follow_up_turns_of_a_draft`, `EvalStoreContract.RecordCaseResultAsync_round_trips_the_turn_results`, `EvalStoreContract.RecordCaseResultAsync_reads_back_no_turn_result_for_a_single_turn_result`, and, for a store that sets `SupportsRawSql`, `EvalStoreContract.A_single_turn_case_and_result_leave_the_turn_columns_empty` and `EvalStoreContract.Unreadable_follow_up_turns_do_not_read_as_a_single_turn_case` (columns `follow_up_turns` and `turn_results`; `QualifiedEvalCaseResultsTable` names the results table and defaults to the cases table's name with `eval_case_results`).
  - **Upgrade every replica before you write multi-turn cases.** An older replica runs only the first turn.
  - **If a client of yours replaces cases, send each case's `followUpTurns` back.** A case sent without it becomes single-turn.
  - **If your `IAgentEvaluator` rebuilds the items of a multi-turn case, keep each item's `Splitter`.** Otherwise a later turn is split at the last user message of its conversation.

- **Breaking: a response that asks for input Tracon cannot answer now fails the run instead of ending it `Completed`.** Microsoft.Extensions.AI lets a chat client, an agent wrapper or a framework layer ask the caller for input with any subclass of `InputRequestContent`. Tracon carries one of them back and forth, the tool approval request. Every other one, the `InterruptRequestContent` that `AGUIChatClient` reports for a remote AG-UI agent's interrupt included, now ends the run `Failed` with error type `input_request_unsupported` and class `InputRequestUnsupported`, a new `TraconInputRequestException` for code that calls the agent, and a `tracon.content` run event (`type: input_request`, `clrType`, `requestId`; never what it asks). A streaming caller receives the updates before the request and then the error. An agent defined as data, or built by a factory that declares its model, refuses the answer before the agent reads it: the chat history keeps nothing of the turn and an agent loop starts no other turn. A workflow step fails and stops its workflow, a step on your own agent in a code workflow included; a sub-agent's caller is told the call failed, and the job queue does not repeat it. The tokens of the refused answer are still counted. Before, such a run ended `Completed` and its only trace was an `unrecognized` content event, or it failed or was canceled only because the content could not be serialized. The tests are `UnsupportedInputRequestTests.A_run_whose_model_asks_for_input_fails_and_the_session_keeps_nothing_of_the_turn` and `AGUIUnsupportedInputRequestTests.The_stream_ends_with_RUN_ERROR_and_no_interrupt`.
  What to do:
  - **If an agent uses a remote AG-UI agent as its model (`AGUIChatClient`), expect a remote interrupt to fail the run.** Give the remote agent a way that needs no interrupt.
  - **Breaking: if a chat client or agent extension of yours returns its own `InputRequestContent` subclass and reads it from the response itself, ask the user another way** (a tool that uses MCP elicitation, or a workflow request port), or keep that call outside Tracon's agents.
  - **If you switch over `RunErrorClass`, handle `InputRequestUnsupported`.**

- **`Tracon.Mcp` can call a remote tool as an MCP task, so a long tool call survives a proxy with a first-byte limit.** With `TraconMcpOptions.EnableTasks` (default `false`), a server that offers the MCP Tasks extension on the 2026-07-28 protocol revision answers `tools/call` with a task id, and Tracon polls `tasks/get` inside the run until the task ends; the model reads the same result a direct call gives. `TaskTimeout` (10 minutes) bounds the whole call in place of `TraconToolOptions.DefaultTimeout`, which still bounds the request that opens the task, and `TaskMinPollInterval` (1 second) and `TaskMaxPollInterval` (30 seconds) hold the server's `pollIntervalMs`. A cancelled run, a `TaskTimeout`, a call Tracon gives up on and a connection that closes (a changed, disabled or deleted server, or a stopping host) send `tasks/cancel`; a run cancelled while the task is still being opened waits up to 5 seconds for the server's answer to cancel it. A task that asks for input suspends the run as `AwaitingInput`, as a direct call does. While tasks are on, a connection gives the server half of `ConnectionTimeout`, at most 30 seconds, to answer its first request before it falls back to the older handshake, which cannot run tasks. New public API: `TraconMcpOptions.EnableTasks`, `TaskTimeout`, `TaskMinPollInterval` and `TaskMaxPollInterval`. `Tracon.Mcp` now references `ModelContextProtocol.Extensions.Tasks` 2.5.0, which brings `ModelContextProtocol`: two new packages for a host that references `Tracon.Mcp` without `Tracon.AspNetCore`; the `Tracon` package carried both already.
  What to do:
  - **If a proxy between your agents and an MCP server cuts long calls, set `Tracon:Mcp:EnableTasks` to `true`.** A server without the extension is called as before.
  - **Keep it off for a server whose tools ask for input by ending the call with `input_required`.** Inside a task the MCP SDK fails such a tool.

- **Archiving the knowledge base retention target no longer fails.** A retention policy on `document_embeddings` with `archive: true` threw `InvalidCastException` on the first batch, because the PostgreSQL driver cannot read the `vector` column; nothing was archived or deleted. An archived chunk now carries every column, with the embedding as `pgvector` text (`[0.1,0.2,...]`).

- **Uploading text no longer fails when a chunk boundary falls inside an emoji.** Character chunking cut the text every `ChunkSize` characters, also between the two halves of a surrogate pair (an emoji, or a CJK character outside the basic plane). The PostgreSQL store refused the half character, so the upload answered `500`. The boundary now moves so the pair stays whole; text whose boundaries cut no pair is split exactly as before.

- **The PostgreSQL knowledge base can search by keywords and vectors together, and can cut uploaded text by tokens and at Markdown headings.** Both are off by default. With `Tracon:Knowledge:SearchMode=Hybrid` (`TraconKnowledgeOptions.SearchMode`, `KnowledgeSearchMode`), the search endpoint and the `search_knowledge` tool pass the query text to the store: `PgVectorSearchStore` ranks a keyword search over a new keyword table, `document_embedding_terms`, next to the vector search and fuses the two rankings by reciprocal rank, so a chunk that holds an exact code such as `ERR-9042` is found even when its embedding is far. Each hit then carries `score` (`VectorSearchHit.Score`; `null` in vector mode) and `distance` stays the cosine distance. A search request may choose `mode` for one call (`SearchKnowledgeRequest.Mode`). `IVectorSearchStore` gains `SupportsKeywordSearch` (default `false`) and `VectorSearchRequest` gains `QueryText`; with a store that does not support keyword search, hybrid mode answers the search with `501` and an agent with `EnableVectorSearch` does not compile, both naming the setting. Uploaded `text` can be cut by tokens (`ChunkUnit=Tokens`, estimated with `o200k_base`) and first at Markdown headings (`SplitOnMarkdownHeadings`); `ChunkUnit=Characters`, the default, cuts exactly as before. An unreadable `SearchMode`, `ChunkUnit` or `SplitOnMarkdownHeadings` stops the host at start. **The knowledge migration set gets `0002_keyword_search`.** It runs for every host with `EnableKnowledge` on, whatever the search mode. It adds a table, `document_embedding_terms`, with a GIN index, which a trigger fills from each chunk; `document_embeddings` and its indexes are not rewritten. Searches run on while it runs; uploads wait for it. With 20,000 chunks of 1,536 dimensions it took under 3 seconds in a test container, and the table with its index took about 47 MB.
  What to do:
  - **Apply the migration through your host, or with `tracon migrate --knowledge --dimensions <n>`** (add `--schema` if you set `SchemaName`). Without `--knowledge` the tool applies the core set only and does not create the keyword table. In a host, keep `AutoApplyMigrations` on for the upgrade, or call `IMigrationApplier.ApplyAsync()` with `EnableKnowledge` set.
  - **If your application database role has table-by-table grants, run `ALTER DEFAULT PRIVILEGES IN SCHEMA tracon GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO <application role>` as the migration role before you upgrade** (with your `SchemaName` if it is not `tracon`). Without it, every upload on every node fails from the moment the migration commits until you grant the new table, in vector mode too.
  - **If you implement `IVectorSearchStore` and want hybrid search, override `SupportsKeywordSearch` and rank `QueryText` as well.** A store that wraps another forwards the member. A store that does neither compiles and behaves as before.
  - **If you set `ChunkUnit=Tokens`, set `ChunkSize` and `ChunkOverlap` too:** the defaults of 1000 and 100 would mean tokens.

- **A large attachment can be uploaded once to the provider's Files API and named in every later call (off by default).** With `Tracon:Attachments:ProviderFiles:Enabled`, an attachment of a user message at or above `MinimumBytes` (1 MiB) is uploaded to OpenAI (`openai`: PDF; `openai-responses`: PDF and images) or Anthropic (PDF, images, plain text), and later calls send its identifier instead of its bytes. Other providers, OpenAI-compatible servers and your own providers keep receiving the bytes; so does every call whose upload fails, and a call whose identifier the provider refuses is sent once more with the bytes. With a content guard registered, and once a run's budget is spent, nothing is uploaded. A copy belongs to one tenant, one credential and one address, the history never holds it, and deleting the attachment (HTTP, session delete, retention, data subject erasure) deletes the copy; every copy also expires at the provider after 30 days. New: `IProviderFileStore`, `TraconProviderFileOptions`, the `tracon.provider_file.operations` counter and the `provider_files` table (migrations PostgreSQL `0080`, SQL Server `0075`, SQLite `0068`).
  What to do:
  - **Without `Enabled`, no attachment is uploaded.** A SQL installation still gets the `provider_files` table, and its collector reads it every five minutes.
  - **Before you turn it on, check what your own model-call and turn rings read.** They see a `HostedFileContent` instead of the bytes, so a ring that inspects attachment content no longer sees it.
  - **If you turn it off again, expect the collector to keep deleting the copies it made**, as long as the map is kept in a database.
  - **If you implement `IProviderFileStore`, run the new `ProviderFileStoreContract` against it.** Its cases are `ProviderFileStoreContract.A_first_claim_uploads_and_a_completed_copy_is_ready`, `ProviderFileStoreContract.A_claim_under_a_held_upload_lease_is_busy`, `ProviderFileStoreContract.An_expired_upload_lease_is_taken_over_and_the_late_copy_is_still_recorded`, `ProviderFileStoreContract.Two_tenants_never_share_a_copy`, `ProviderFileStoreContract.Another_credential_scope_provider_or_address_uploads_its_own_copy`, `ProviderFileStoreContract.A_rewritten_binding_uploads_again_and_retires_the_old_copy`, `ProviderFileStoreContract.A_copy_that_expires_within_the_hour_is_not_reused`, `ProviderFileStoreContract.Releasing_a_failed_upload_removes_the_row`, `ProviderFileStoreContract.Releasing_a_broken_copy_retires_it_and_the_next_call_uploads`, `ProviderFileStoreContract.A_copy_of_a_deleted_attachment_is_collected`, `ProviderFileStoreContract.An_upload_under_lease_is_not_collected`, `ProviderFileStoreContract.A_claimed_orphan_is_not_claimed_again_within_the_lease`, `ProviderFileStoreContract.The_limit_bounds_a_claim`, `ProviderFileStoreContract.Concurrent_claims_of_one_key_give_one_upload`, `ProviderFileStoreContract.Concurrent_collectors_claim_each_row_once`, `ProviderFileStoreContract.Failed_deletes_count_and_abandon_the_row_at_the_ceiling`, `ProviderFileStoreContract.A_failed_delete_waits_for_its_retry_delay`, `ProviderFileStoreContract.An_abandoned_copy_that_expired_is_collected_again`, `ProviderFileStoreContract.Another_tenant_cannot_complete_release_fail_or_remove_a_row` and `ProviderFileStoreContract.A_removed_row_is_claimed_anew`.

- **New guides for a first run without a model key, and for moving from Semantic Kernel.** [Local models](https://tracon.dev/guides/local-models/) registers Ollama or Foundry Local with `UseOpenAICompatible` and states what was measured: tool calls, token usage on a streamed run and structured output, per server and model. [Move from Semantic Kernel](https://tracon.dev/guides/from-semantic-kernel/) maps plugins, agents, template variables, filters and group chat to the Tracon call for each. The sample host registers an `ollama` or `foundry-local` provider from configuration, and the sample AppHost starts Ollama when you name a model (`--Ollama:Model=qwen3:1.7b`). No package changed.

- **Breaking: a tool that an agent extension brings into a run goes through the tool chain.** A tool from an extension's context provider, from a `ChatClientSlot.Turn` ring, or from the run options a wrapper passes now runs like a tool registered in code: the run budget, the tenant's tool policy, `IToolAuthorizationHandler`, argument validation, the installation's default timeout and output limit, approval (also an approval policy registered for the name) and the call record. Before, only the call was recorded. New public API: `AgentExtensionContext.DescribeTool` with `ExtensionToolOptions` declares the effect class, the approval requirement, the timeout and the output limit of one tool; an undeclared tool counts as `ToolEffect.External` with no approval of its own. Hosted tools, client-side tools, and the tools of the framework features a definition turns on (skills, task list, agent mode, file memory, sub-agents) are unchanged. A tool that a tool adds while the loop runs is refused. A function of your own around a registered or a framework tool goes through the chain itself, also when it keeps the name.
  What to do:
  - **Breaking: if a tool of your extension runs longer than the default tool timeout or returns more than the default output limit, declare `Timeout` or `MaxOutputBytes` with `DescribeTool`.**
  - **Breaking: if your authorization handler, your argument validator or a tenant tool policy refuses names it does not know (for example with `Tracon:Tools:RequireTenantPolicy`), allow the names of your extension's tools.**
  - **Breaking: give an extension's tool a name that no other tool of the agent has, made of letters, digits, `_` and `-` (at most 64).** A shared or invalid name fails the request.
  - **If a tool of yours adds tools while the loop runs, give them to the loop before it starts.**
  - **If a wrapper you add with `context.Use` casts the agent it receives to `ChatClientAgent` or `HarnessAgent`, run the agent you receive instead.** An agent with extensions now has one Tracon layer around the compiled agent, and a run of an inner agent taken out of it refuses a tool it cannot ask approval for.
  - **Breaking: if a harness agent gets a tool that needs approval from a `Turn` ring, add it with a context provider.** The run now fails before anyone is asked; before, the approved call came back as "not found".

- **A tenant with its own provider binding generates images and speaks on its own key.** Image generation through the `openai`, `azure-openai` and `google` providers, and speech through the engines `UseOpenAISpeech` registers, now use the credential of the tenant's binding, from the client the tenant's chat calls use. Before, such a tenant was refused with `403` on `POST /api/images/generate`, on the `generate_image` tool, on `IImageGenerationService` and on OpenAI speech. A bound tenant is never served on the host's key. A binding's endpoint override applies to images, behind the outbound network guard; speech still refuses a binding with an endpoint override. An image generator you register yourself, and a Microsoft.Extensions.AI speech client you bind yourself, cannot take a tenant key and still refuse such a tenant. `GET /api/voice/providers` reports `supportsTenantCredentials: true` for the OpenAI engines.
  A Microsoft.Extensions.AI speech client you bind yourself now throws `NotSupportedException` when a caller hands it a tenant credential directly, as the built-in ElevenLabs client does; before, it ignored the credential and called on your key. Tracon's own paths never hand it one.
  What to do:
  - **Breaking: if your code sets `SpeechRequest.Credential` or `SpeechTranscriptionOptions.Credential` on a bridged speech client, leave it empty, or take the provider from `ISpeechProviderResolver`.**
  - **Expect image and speech usage on a bound tenant's own provider account.** Those calls failed before.
  - **If you relied on the refusal to keep a bound tenant away from image generation or speech, take the `generate_image` and `speak` tools out of its agents and put your own authorization on the endpoints.**

- **Message injection (steering) for running agent runs.** Agent definitions add opt-in `AllowMessageInjection` (default `false`). When enabled, `POST /api/runs/{runId}/inject` (and `IRunInjectionService`) queues user messages in the new `run_injections` table (`IRunInjectionStore`, migrations PostgreSQL `0078`, SQL Server `0072`, SQLite `0066`), claims them atomically before the next model call, echoes them into chat history in `tool -> user -> assistant` order, strips them from outward response/SSE/AG-UI surfaces, emits `tracon.run.injected` (respecting `RecordRunInput`), writes audit action `run.inject` without the message text, and preserves them across fallback restarts and run continuations. `GET /api/runs/{runId}/injections` lists `pending`, `delivered`, and `expired` entries. `RunAccess.Inject`, `ProtectedColumn.RunInjectionText`, `RetentionTargets.RunInjections`, and the run detail steering panel and agent editor toggle are included.
  What to do:
  - **If you implement `IRunInjectionStore`, run the new `RunInjectionStoreContract` against it.** Its cases are `RunInjectionStoreContract.Enqueued_messages_round_trip_and_claim_marks_them_delivered`, `RunInjectionStoreContract.Claiming_multiple_run_ids_returns_all_pending_in_order`, `RunInjectionStoreContract.Concurrent_claims_deliver_each_row_at_most_once`, `RunInjectionStoreContract.Enqueue_stops_at_max_pending_per_run_and_resumes_after_claim` and `RunInjectionStoreContract.Another_tenant_cannot_list_or_claim_injections`.

- **Breaking: the dependency floors move to Microsoft Agent Framework 1.29 and to the 11 line of `Microsoft.Extensions`, on `net10.0`.** Microsoft Agent Framework `1.28.0` to `1.29.0` (Hosting, Hosting.AspNetCore and Hosting.A2A exactly `1.29.0-preview.261207.1`, Hosting.OpenAI exactly `1.29.0-alpha.261207.1`; `A2A.AspNetCore` stays at exactly `1.0.0-preview4`), `Microsoft.Extensions.AI`, `.Abstractions`, `.OpenAI` and `.Evaluation` `10.11.0` to `11.1.0`, the `Microsoft.Extensions.*` platform packages `10.0.15` to `11.0.1`, `OpenAI` `2.14.0` to `2.15.0`, `ModelContextProtocol.Core`, `.AspNetCore` and `.Extensions.Tasks` `2.4.0` to `2.5.0`, `Anthropic` `13.8.0` to `13.23.0`, `Google.GenAI` `2.1.0` to `2.7.0`, `Azure.Core` to `1.65.1`, `Npgsql` `10.0.3` to `11.0.0` (a major), `Microsoft.Data.SqlClient` `7.1.2` to `8.0.0` (a major) and `Microsoft.Data.Sqlite` `10.0.15` to `11.0.1` (it brings SQLite 3.53.4 and `SQLitePCLRaw` 3.0.5). The packages still target `net10.0` only. Tracon does not choose the 11 line alone: Agent Framework 1.29.0 asks for `Microsoft.Extensions.AI` 11.0.1 and `Microsoft.Extensions.*` 11.0.0 on `net10.0`, and `ModelContextProtocol` 2.5.0 asks for `Microsoft.Extensions.AI.Abstractions` 11.1.0, so a `net10.0` application carries the 11.0 platform packages beside its runtime. The ASP.NET Core packages (`Microsoft.AspNetCore.OpenApi`, `TestHost`, `Mvc.Testing`) stay on `10.0.16`, because their 11.x packages carry only a `net11.0` asset. `OpenAI` and `Microsoft.Extensions.AI.OpenAI` move together: `Microsoft.Extensions.AI.OpenAI` 11 is built against the new return type of `ResponsesClient.CreateResponseStreamingAsync` in `OpenAI` 2.15, and an older `OpenAI` under it fails with a `MissingMethodException` at the first streamed call of the `openai-responses` provider. Two references close advisories: `Tracon.AspNetCore` references `System.Text.Json` 11.0.1 directly, because the Hosting packages ask for 11.0.0 (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89), and `Tracon.SqlServer` references `Microsoft.Bcl.Cryptography` 10.0.16 directly, because SqlClient 8.0.0 asks for 10.0.15 (GHSA-jhxf-6qff-p2jg).
  What to do:
  - **Breaking: if your project pins `Microsoft.Extensions.AI` 10.x, a `Microsoft.Extensions.*` 10.x package, `OpenAI` 2.14, `Npgsql` 10, `Microsoft.Data.SqlClient` 7 or `ModelContextProtocol` 2.4 directly, raise the pin or remove it.** Restore reports the lower version as a downgrade (`NU1605`).
  - **Raise your own `Microsoft.Agents.AI*` references to 1.29.0 or later, and a Hosting reference to the exact pre-release above.** `Tracon.AspNetCore` is built against the 1.29 Hosting packages.
  - **Keep `OpenAI` and `Microsoft.Extensions.AI.OpenAI` on matching lines.** The earlier advice not to raise `OpenAI` to 2.15.0 no longer applies: 2.15.0 is the floor.
  - **Keep your ASP.NET Core package references (`Microsoft.AspNetCore.*`) on 10.0 while you target `net10.0`.**

- **Breaking: A2A follows the hosting surface of Microsoft Agent Framework 1.29: the isolation key provider has a new name, a session store gets a second key partition, and the task operations answer `UnsupportedOperation`.** `AgentIsolationKeyProvider` is now `IsolationKeyProvider` (namespace `Microsoft.Agents.AI.Hosting`). The framework asks the provider once, when the request starts, and no longer at the save after the request. `InMemoryAgentSessionStore` moved to the namespace `Microsoft.Agents.AI`, and the framework's `IsolationKeyScopedAgentSessionStore` is internal. The key the framework hands to an `AgentSessionStore` registered for an exposed agent now carries two partitions: `agentId` (the agent's name) and `isolation`. Tracon's stores accept `agentId`, check it against the agent, and keep it out of the stored identity, so stored conversations stay addressable. The default A2A server is message-only since 1.29: `tasks/get` and `tasks/cancel` answer `UnsupportedOperation` (`-32004`), where they answered `TaskNotFound` before. A message is still answered with a message.
  What to do:
  - **Breaking: if you registered your own `AgentIsolationKeyProvider`, derive it from `IsolationKeyProvider`.** It can read the request again: the earlier advice to answer without a request no longer applies.
  - **Breaking: if you wrapped Tracon's store in `IsolationKeyScopedAgentSessionStore`, write your own `DelegatingAgentSessionStore` that adds the `isolation` partition.**
  - **If you registered your own `AgentSessionStore` for A2A, accept the `agentId` partition next to `isolation`.**
  - **If you use `InMemoryAgentSessionStore`, import `Microsoft.Agents.AI`.**
  - **If an A2A client of yours reads the error code of `tasks/get` or `tasks/cancel`, expect `-32004`.**

- **Breaking: a workflow factory must build a new `Workflow` on every call.** Microsoft Agent Framework 1.29 refuses a second run on a `Workflow` object that holds a shared executor instance (`Cannot reuse Workflow with shared Executor instances that do not implement IResettableExecutor`), and an executor that implements `IResettableExecutor` without its own `ResetAsync` throws when the first run ends. A delegate bound with `BindAsExecutor` is a shared instance unless `threadsafe: true` is passed. A stored workflow definition is not affected: Tracon compiles a new graph for every run.
  What to do:
  - **Breaking: if a factory you pass to `AddWorkflow` returns a cached `Workflow`, build the `Workflow` and its executors inside the factory on every call.**
  - **If an executor of yours implements `IResettableExecutor`, give it its own `ResetAsync`.**

- **Breaking: an HTTP error answer of the Anthropic API leaves the provider as an `HttpRequestException`.** `StatusCode` is set, and the SDK's `AnthropicApiException` is the inner exception. The SDK changed its message format, so the status is no longer read from text. The message is the service's sentence without the leading status number. Four more changes come from the SDK (`Anthropic` 13.23.0). An API key with surrounding whitespace is trimmed and accepted. A key with a line break inside is refused by the SDK with `The credential for the 'Authorization' header contains a line break.` The server tool blocks (web search, code execution) of an earlier turn are sent back on the next request, so the input tokens of such a conversation rise. A stream that is idle for five minutes is cut (`StreamIdleTimeout`).
  What to do:
  - **Breaking: if you catch `AnthropicApiException` from a run, catch `HttpRequestException` and read `StatusCode`, or read the inner exception.**
  - **If a test or an alert matches the message text of an Anthropic failure, match the new text.**
  - **If an agent uses Anthropic server tools over several turns, expect a higher input token count and review its budget.**

- **On SQL Server, the pool wait and the login share one `Connect Timeout`, and `MultiSubnetFailover` is on by default.** Both come from `Microsoft.Data.SqlClient` 8.0.0. An open that waits for a pooled connection can time out sooner than before, because the wait and the login now spend one budget. `MultiSubnetFailover` is on for an eligible TCP connection when the connection string omits it. The defaults of `Encrypt` and `TrustServerCertificate` are unchanged.
  What to do:
  - **If opens time out under pool contention after the upgrade, raise `Connect Timeout` or the pool size in your connection string.**
  - **If you need `MultiSubnetFailover` off, write `MultiSubnetFailover=False` in the connection string.**

- **The text the model reads for a rejected tool approval is shorter.** `Microsoft.Extensions.AI` 11.1 writes `Tool call invocation rejected. {reason}`. It wrote `Tool call invocation was rejected by the approver and must not be retried. {reason}` before.
  What to do:
  - **If a test, an evaluation or a prompt of yours matches the old sentence, match the new one.**

- **A tool factory that asks for `IToolRegistry` still stops the host with the same `TraconException`, and the container's exception is now inside it.** On `Microsoft.Extensions.DependencyInjection` 11 the container itself refuses a tool factory that asks for `IToolRegistry`, or for a service that needs it. Tracon raises the `TraconException` it raised before; the container's `InvalidOperationException` is its inner exception.

- **Options validation at start works on both Hosting lines, and `IStartupValidator` is obsolete.** `Microsoft.Extensions.Options` 11 marks `IStartupValidator` obsolete (`SYSLIB0066`). `ValidateOnStart` registers it and `IAsyncStartupValidator`, so a host on either Hosting line validates.
  What to do:
  - **If a test of yours resolves `IStartupValidator` to run the validation, resolve `IAsyncStartupValidator`.**

- **The `tracon` tool package grew from about 31 MB to about 40 MB.** `SQLitePCLRaw` 3 bundles native libraries for mobile platforms, and the tool carries them.

- **The Aspire guide and sample move to Aspire `17.0.2`, and the app host is a `Microsoft.NET.Sdk` project.** Since Aspire 17 `Aspire.AppHost.Sdk` is obsolete (`ASPIRE012`). The app host takes `Aspire.Hosting.AppHost`, `Aspire.Hosting.Dotnet` and `Aspire.Hosting.PostgreSQL` as package references, references no project, and names the Tracon host by the path of its project file: `builder.AddDotnetProject("tracon-api", "../Tracon.Api/Tracon.Api.csproj")` takes the place of `AddProject<Projects.Tracon_Api>(...)`. The sample host also moves to OpenTelemetry `1.22.0`. Aspire and OpenTelemetry are not part of any Tracon package. The new app host was built, not started.
  What to do:
  - **If you copied the AppHost project from the guide, change its SDK to `Microsoft.NET.Sdk`, add the three packages at `17.0.2`, remove the project reference, and call `AddDotnetProject` with the path.**

- **`end_conversation` works without a voice layer, and the voice session store is registered by `AddTracon`.** The new `AddEndConversationTool()` registers the `end_conversation` tool on any host; `UseVoiceConversation()` still registers it, and calling both, in any order or more than once, registers it once. The tool now follows one rule on every channel: when the answer that carries the call has already said goodbye, the call ends the model's turn and the model is not asked again; when it has said nothing, the tool's result asks for a goodbye. Outside a voice conversation it used to answer `This run is not a voice conversation, so nothing was ended.` and let the model go on; an AG-UI front end now sees the call and its result and can close the chat. A voice conversation closes its socket as before. `IVoiceSessionStore` is now registered by `AddTracon` (in memory until a SQL provider replaces it, as before), not only by `UseVoiceConversation()` or `UseLiveVoice()`: a host that runs its conversations on another platform writes their records with `SaveAsync`, and `GET /api/voice/sessions` and the console list them for their tenant. A store you register still wins. New public API: `TraconBuilderExtensions.AddEndConversationTool`.
  What to do:
  - **If an agent that lists `end_conversation` also runs outside a voice conversation, expect its run to end after a goodbye and the call.**
  - **If you registered a tool of your own named `end_conversation` to get this in a written chat, you can remove it and call `AddEndConversationTool()`.** Do not do both: two tools with one name stop the host at start-up.

- **The AG-UI event names and the health check entry take the installation's wire identity, and the health check descriptions name no setting.** The two `CUSTOM` events the AG-UI stream adds are named from `Tracon:Identity` like the other wire names: with `Name = "acme"` they are `acme.run` and `acme.client_call_withheld`, and a message id Tracon fills in for a provider that sends none is `acme-message-1`. `ProtocolPrefix` sets them alone. The run's record keeps the stored type `tracon.client_call_withheld`. `AddTraconHealthChecks()` names its entry the same way (`tracon` by default, `acme` for the name `acme`); its `name` parameter is now `string? name = null`, and a name you pass still wins. The health check descriptions state the condition only: `The setup is healthy. No model provider has been probed yet.`, `No model provider is registered; no agent can run.` and `More than one persistence provider is registered (2); '…' is in use.` no longer name `Tracon:Health:BackgroundInterval`, `GET /api/models/health` or `Use*()`. New public API: `TraconIdentityOptions.EffectiveAGUIRunEventName` and `EffectiveAGUIClientCallWithheldEventName`. An installation that sets no identity sends the same names as before.
  What to do:
  - **If you set `Tracon:Identity` and your front end matches `tracon.run` or `tracon.client_call_withheld`, match your own name** (`{prefix}.run`).
  - **If a dashboard or a probe matches the health description text, match the new text.**

- **A run store reads the events of up to 100 runs in one call.** The new `IRunStore.ReadEventsOfRunsAsync(RunEventsQuery)` returns the events of the runs `RunIds` names, in that order, each run's events in sequence order, filtered by `Types` and `CustomTypes` (both apply). It reads in the ambient tenant, like `ReadEventsAsync`: a run of another tenant or a run that does not exist adds nothing. `RunEventsQuery` refuses more than 100 different runs (`MaxRunIds`), more than 32 custom types (`MaxCustomTypes`) and a custom type that is not valid when it is built. The PostgreSQL, SQL Server and SQLite stores read the page in one statement; the method has a default implementation that calls `ReadEventsAsync` for each run, so a store of your own compiles unchanged. `RunStoreContract` has four new cases. No migration is needed.
  What to do:
  - **If a list screen calls `ReadEventsAsync` for each run of a page, call `ReadEventsOfRunsAsync` once** and name the custom types it shows.
  - **If you implement `IRunStore` over a database, override `ReadEventsOfRunsAsync`** to read the page in one statement; the contract cases hold either way. They are `RunStoreContract.ReadEventsOfRunsAsync_returns_the_ambient_tenants_runs_in_the_order_named_and_each_run_in_sequence_order`, `RunStoreContract.ReadEventsOfRunsAsync_reads_only_the_named_types_and_custom_types`, `RunStoreContract.ReadEventsOfRunsAsync_reads_as_many_runs_as_a_query_may_name` and `RunStoreContract.ReadEventsOfRunsAsync_reads_nothing_for_no_runs_and_a_run_without_events`.

- **The host can write the `error` frame of a failed voice turn, and the frame carries a stable `code`.** When a turn, or the opening, of a voice conversation fails with an exception, the WebSocket `error` frame now carries `code` next to `message`: the failure's Tracon error type (`upstream_error` for a model or speech provider failure) or `internal_error`. The message is unchanged, and it is written for an operator: a model provider failure names the provider binding and the fault type. The new `VoiceConversationOptions.ResolveTurnError` (`Func<VoiceTurnErrorContext, CancellationToken, ValueTask<VoiceTurnError?>>`, default `null`) decides both fields: it is given the agent, the session, the tenant, the caller, the run the turn started, whether the opening failed, the exception, its error type, the correlation reference of the log line and Tracon's own values. A `null` result or a blank field keeps Tracon's value; a resolver that throws keeps Tracon's values, is logged, and the conversation goes on. The frames of a malformed control message and of a refused run are unchanged and carry no `code`. The JSON Schema of the frames (`schemas/voice-conversation-frames.schema.json`) and `@tracon/client`'s `VoiceServerFrame` name the new field. This is the voice counterpart of `TraconAGUIOptions.ResolveRunError`.
  What to do:
  - **If your front end shows the voice `error` message to end users, set `ResolveTurnError`** and write your own text; branch on `code`, not on the message.

- **Breaking: the skill list names every skill a run resolves, and a skill's origin has its own type.** `GET /api/skills` now returns the skills registered in code (`AddSkill`) and the skills under the skill roots (`SkillRoots`) together with the tenant's stored skills, one entry per name: the one a run uses. A stored skill under a name registered in code is left out, because it never runs; a stored skill takes the place of a disk skill with its name for its own tenant, enabled or not. `GET /api/skills/{name}` resolves a name found only on disk (`200`, `origin: "Disk"`) instead of answering `404`, and `DELETE /api/skills/{name}` answers `409` for such a name instead of `404`. `AgentSkillDefinition.Origin` is now the new `AgentSkillOrigin` (`Code`, `Database`, `Disk`) instead of `AgentDefinitionOrigin`; the wire names `"Code"` and `"Database"` do not change, and the OpenAPI `AgentDefinitionOrigin` schema does not change. The console lists all three sources, opens a code or disk skill read only, and lets an agent pick any of them.
  What to do:
  - **Breaking: replace `skill.Origin == AgentDefinitionOrigin.Code` with `skill.Origin == AgentSkillOrigin.Code`** (and the same for `Database`).
  - **Upgrade `Tracon.Client` and `@tracon/client` with the server.** An earlier `Tracon.Client` cannot read `"Disk"` and throws on a list that carries a disk skill.
  - **If your client treats every entry of `GET /api/skills` as stored, check `origin`.** A `Disk` entry has an empty `tenantId`, no identifier, version or timestamps, and a script grant pins none of its hashes.

- **On SQL Server, an approval or a workflow request whose id is longer than 200 characters is stored, listed and answered.** The id of a tool approval is `ficc_` and the call id the model provider chose; the id of a workflow request carries the name of its port, and the port of an agent's host is the agent's name and 43 more characters. SQL Server held these ids in 200 characters and refused a longer one where PostgreSQL and SQLite took it: a queued run whose approval could not be written tried again until its lease ran out and failed, and a workflow request was missing from `GET /api/workflows/requests` and never expired. The SQL Server migration `0071_external_key_width` widens the six columns (`request_id` of `pending_approvals`, `workflow_requests` and `workflow_responses`, `port_id`, `checkpoint_id` and `parent_id`) to 400; it rebuilds their indexes in one transaction and took 16 s over a million checkpoints and half a million rows in each other table. An id longer than 400 is refused by the SQL Server store with an `ArgumentException` that names the column, never shortened, because the framework finds the waiting call by the same id: a queued run whose approval is refused that way fails at once with its approval code (an `ArgumentException` from the approval or session store is no longer tried again, for the approval and for both session saves), a workflow request is left out of the inbox (the run still lists it), and its answer is refused with `400` before an audit entry or a run is written. `IPendingApprovalStore.CreateAsync`, `IWorkflowCheckpointStore.CreateAsync`, `IWorkflowRequestStore.AddAsync` and `IWorkflowResponseStore.AddAsync`/`ReplaceAsync` document that exception. A port name longer than 400 characters now fails the run when its graph is built, before it publishes a request, on every store: a `RequestPort` you name, and the ports the host of an agent opens, which carry the agent's name (on PostgreSQL and SQLite a workflow with an agent name longer than 354 characters now fails, and so does `GET /api/workflows/{name}/graph`). The four store contracts in `Tracon.Testing.Contracts.Xunit` have 15 new cases and a new `protected virtual int? ExternalKeyLimit` (default `null`: any length).
  What to do:
  - **On SQL Server, let the migration run, or run `tracon migrate`, in a quiet hour.** The four tables are locked while it runs; raise `CommandTimeoutSeconds` for that run if your tables are larger than the measured ones.
  - **If you implement one of the four stores over a column of a finite width, refuse a longer id with an `ArgumentException` and override `ExternalKeyLimit` in your contract test.** Do not shorten the id. The new contract cases are `PendingApprovalStoreContract.A_long_request_id_is_written_listed_and_decided_whole`, `PendingApprovalStoreContract.A_request_id_over_the_stores_limit_is_refused_by_name_and_never_shortened` and `PendingApprovalStoreContract.The_same_long_request_id_in_two_tenants_and_in_another_letter_case_are_three_requests`; `WorkflowRequestStoreContract.A_long_request_and_port_id_are_listed_and_answered_whole`, `WorkflowRequestStoreContract.A_request_or_port_id_over_the_stores_limit_is_refused_by_name_and_no_row_of_the_call_is_written`, `WorkflowRequestStoreContract.Answering_a_request_id_over_any_limit_marks_nothing_and_does_not_fail` and `WorkflowRequestStoreContract.The_same_long_request_id_in_two_tenants_and_in_another_letter_case_are_three_requests`; `WorkflowResponseStoreContract.A_long_request_id_is_claimed_once_and_found_by_its_claim`, `WorkflowResponseStoreContract.A_request_id_over_the_stores_limit_is_refused_by_name_and_nothing_changes`, `WorkflowResponseStoreContract.A_claim_lookup_by_a_request_id_over_any_limit_finds_nothing_and_does_not_fail` and `WorkflowResponseStoreContract.The_same_long_request_id_in_two_tenants_and_in_another_letter_case_are_three_claims`; and `WorkflowCheckpointStoreContract.A_long_checkpoint_id_and_parent_are_resumed_listed_and_deleted_whole`, `WorkflowCheckpointStoreContract.A_checkpoint_or_parent_id_over_the_stores_limit_is_refused_by_name_and_never_shortened`, `WorkflowCheckpointStoreContract.A_lookup_by_a_checkpoint_id_over_any_limit_finds_nothing_and_does_not_fail` and `WorkflowCheckpointStoreContract.The_same_long_checkpoint_id_in_two_tenants_and_in_another_letter_case_are_three_checkpoints`.
  - **If a workflow in code names a port, or hosts an agent, with a name longer than 400 (port) or 354 (agent) characters, shorten it.**

- **On SQL Server, a statement for one tenant no longer reaches the rows of a tenant whose identifier only looks the same to the database, and a host with `AutoApplyMigrations` off now checks the tenant identifiers at startup.** The default collation of a SQL Server database ignores width and case, so `tenant_id = @tenant_id` matched a row written as `ａcme` (a full-width `a`) for the tenant `acme`. No store writes such an identifier, but a row from a script, an earlier release or your own store could hold one, and every read, write, list, count, data subject export and erasure of `acme` reached it: a read returned it, a session save wrote over it, a run start took it over, and an erasure deleted it. Every statement Tracon sends to SQL Server now also compares the stored identifier, folded to lower case, as binary, as the retention sweep already did; a row an earlier release stored in capitals (`ACME`) is still its tenant's. A save whose key collides with such a row now fails with the database's duplicate key error instead of changing it. PostgreSQL and SQLite statements are unchanged. With `AutoApplyMigrations` set to `false` the host makes the check `tracon migrate` makes before it applies anything: it refuses to start, naming the tables, on a database that holds a tenant identifier outside the tenant alphabet, and background services wait for the check. The check is bounded by the same 10 seconds as the ledger read; when it cannot finish, or cannot open a connection, the host starts and logs a warning that the identifiers were not verified. A database error that is not transient stops the host. No migration is needed.
  What to do:
  - **If a host with `AutoApplyMigrations` off now refuses to start, fix the rows it names as the message says, then start again.** The same database would already have been refused by `tracon migrate`.
  - **Keep `tracon migrate` in your deployment step.** The startup check is best-effort under its time bound; the migration step's is the binding one.

- **A run records a parent or a root only when its own tenant has that run.** `TraconRunOptions.ParentRunId` and `RootRunId` were written as given: a run started inside a run scope of another tenant kept that tenant's run as its `parentRunId`, and a run started outside any scope kept it as both `parentRunId` and `rootRunId`, sat at `depth` 1, carried the id into its run scope (the cancellation registry, the child runs below it, the completion webhook), and was not counted as a run on the quota counter. Now an id the current run scope names is judged by that scope's tenant, and any other id is read from the run store before the run starts, filtered by the run's tenant. A parent or a root that is not found (another tenant's run, a run that does not exist or whose row is not written yet, or a store that cannot be read) is not recorded, and the run is a root of its own tree: `parentRunId` and `rootRunId` are `null`, `depth` is 0 whatever `Depth` says, it counts as a run on its tenant's quota counter, and a tool approval it asks for waits in `AwaitingApproval`. A run that names neither a parent nor a root is now a root whatever `Depth` says. A parent of the same tenant that the store returns still places the run one level down, as before; a parent named inside its own run scope is not read. A store that cannot be read is logged and counted on `tracon.run.recording_failures` with the new stage `lineage`; the run goes on. Rows written before this release may still hold such an id; tree queries are filtered by tenant. No migration is needed.
  What to do:
  - **If you start a child run outside its parent's scope, start the parent first, or open the work as a step.** A parent whose row is not written yet no longer adopts the child.
  - **If you alert on `tracon.recording.stage`, add `lineage`.**

- **One setting renames every name Tracon shows on the wire.** The new `Tracon:Identity` section (`TraconIdentityOptions`, `TraconOptions.Identity`) derives the names from `Name` (default `tracon`). With `Name = "acme"` the tenant, target tenant, data subject export, webhook and inbound trigger headers become `X-Acme-Tenant`, `X-Acme-Target-Tenant`, `X-Acme-Unresolved-Conversations`, `X-Acme-Event`, `X-Acme-Delivery`, `X-Acme-Timestamp` and `X-Acme-Signature`; webhooks send `User-Agent: Acme/1.0`; new API keys start with `acme_`; the voice socket speaks `acme.voice.v1` and reads the token from `acme.token.`; and the MCP server and client report the name `acme`, the server's tools are named `acme_{agent}`. A name with a `-` is capitalized part by part (`acme-ai` gives `X-Acme-Ai`). `HeaderPrefix`, `ProtocolPrefix`, `ApiKeyPrefix`, `UserAgent`, `McpServerName`, `McpServerVersion`, `McpClientName` and `McpClientVersion` set one name alone. A value outside its rule stops the host at startup. A `TraconTenancyOptions.HeaderName` or `TraconMcpServerOptions.ToolNamePrefix` you set, and a `McpServerOptions.ServerInfo` your application sets, still win. An installation that sets nothing sends the same names as before, with one change: the MCP server and client now report the name `tracon` and the version `1.0.0` instead of the entry assembly's name and version. API keys are looked up by their hash, so a key issued before a rename keeps working; only a value that starts with the prefix in effect is held to be a Tracon key when your own authentication has identified the caller. `GET /api/meta` has a new `protocol` block (`targetTenantHeader`, `voiceSubProtocol`, `voiceTokenSubProtocolPrefix`), filled for a caller the other endpoints would let in and `null` otherwise; the console reads it and needs no setting. New public API: `ApiKeyGenerator.Generate(string tenantId, string keyPrefix)` and `WebhookSigner.IsReservedHeader(string? name, TraconIdentityOptions identity)`. `@tracon/client` takes `targetTenantHeader` in `createTraconClient`, a `protocol` option (`VoiceProtocolNames`) in `createVoiceConversation`, and the same object as the third argument of `voiceSubProtocols`; the .NET client has the new `protocol` property. `ApiKeyStoreContract` has a new `protected virtual string KeyPrefix` (default `ap_`) and a new case, `ApiKeyStoreContract.A_new_key_starts_with_the_installation_prefix_and_is_found_by_its_hash`. The path prefix stays a separate choice of `MapTracon`. No migration is needed.
  What to do:
  - **To hide the product name, set `Tracon:Identity:Name` and pass the same name to `MapTracon`.** For example `"acme"` and `MapTracon("/acme")`.
  - **When you rename, update your webhook receivers and inbound trigger senders to the new header names.** They do not read `/api/meta`.
  - **If your host signs users in with its own bearer token, issue new keys after a rename and revoke the old ones.** For such a caller an old `ap_` value is judged as your credential, not as a Tracon key.
  - **If your own client sends `X-Tracon-Target-Tenant` or the `tracon.*` voice subprotocols, read the names from `protocol` in `/api/meta`, or pass them to `@tracon/client`.**
  - **If you implement `IApiKeyStore`, issue keys with `ApiKeyGenerator.Generate(tenantId, identity.EffectiveApiKeyPrefix)`.** A store that keeps calling `Generate(tenantId)` issues `ap_` keys after a rename; override `KeyPrefix` in your contract test when you test it under another name.

- **Breaking: `GET /api/meta` tells its version and its stores only to a caller the other endpoints would let in, and the endpoint can be turned off.** The discovery endpoint still answers every caller with `200`, because the console reads it before sign-in. `prefix`, `authentication` and `roles` are always there. `version` and `storage` are now filled only for a caller with a valid `AuthToken`, a valid API key, a caller the authorization policy accepts (with a policy set, a token does not bypass it), or, with neither a token nor a policy configured, the anonymous local operator. Every other caller reads `null` for both: an anonymous remote caller, a loopback request that still carries a forwarding header, a web page of another site, and a key that is revoked or used outside its allow list. A failing key store or authorization service gives the narrow answer and a warning in the `Tracon.MetaEndpoints` log category, not a `500`. In the response schema `version` (`string`) and `storage` are no longer required and are nullable; the OpenAPI document, the TypeScript client and the .NET client follow. The new `TraconEndpointOptions.MapMetaEndpoint` (default `true`) removes the route when `false`: it answers `404` and leaves the OpenAPI document, and the console cannot start without it. The console reads the endpoint again once a token is accepted, and Settings, Jobs and the top bar show *not reported* or nothing when the server reports no version or stores. No migration is needed.
  What to do:
  - **Breaking: if your client reads `version` or `storage` from `/api/meta`, handle `null`, or call it with your token or key.** A generated client's property is now nullable.
  - **If your host serves no console, set `MapMetaEndpoint = false`.**

- **Breaking: an error a caller reads names no setting, no package and no exception type.** A refusal from outside the allowed network (`403`) now says `This endpoint is not reachable from your network location.`, an anonymous remote request with no authentication method configured (`401`) says `Authentication is required for remote requests.`, and the voice socket's `401` says `A valid authentication token is required.`. The settings that would let the request in (`AllowRemoteAccess`, `AuthToken`, `RequireAuthorization`, the role policies, the `ForwardedHeaders` middleware) are written to the `Tracon.Security` log category at `Information`. A `501` names the capability that is off, not the package or the registration call (`Workflows are not enabled on this server.`, `MCP servers are not enabled on this server.`, `Voice is not enabled on this server.`), and a `403` of your `IRunAuthorizationHandler` says `This run is not authorized.` or `This request is not authorized.`. The messages of a run budget, a child agent's depth or deadline, an image limit and a workflow timeout describe the setting in words instead of naming its configuration key. A failure Tracon does not own is now told as `An internal error occurred. (ref: <id>)` everywhere its safe text goes (a run's, job's or webhook delivery's error, the HTTP, SSE and MCP error bodies, a workflow's `ExecutorFailed` payload), instead of `<ExceptionType> failed. (ref: <id>)`. The `type` of an agent or workflow stream's `error` frame and the `code` of an AG-UI `RUN_ERROR` are now the exception's `TraconException.ErrorType` (`content_blocked`, `upstream_error`), or the new `TraconErrorTypes.InternalError` (`internal_error`) for any other exception, instead of its .NET type name; `AGUIRunErrorContext.Code` carries the same value. A workflow's graph-level `ExecutorFailed` event carries that code as its `text`. The run row keeps the exception's type name in `error.type` for the operator, and the built-in classifier fingerprints such a failure by that type and the fixed sentence. The console's token prompt no longer names the setting, and the embeddable widget reports `Run request failed with status N.`. No migration is needed.
  What to do:
  - **Breaking: if your client branches on the `type` of a stream `error` frame or the `code` of a `RUN_ERROR`, branch on the error codes.** An exception type name such as `HttpRequestException` no longer arrives; `internal_error` stands for every failure Tracon does not own.
  - **Breaking: if you match on the text of a refusal, a `501` or a failure message, match on the status code or the error type instead.** The old sentences are gone.
  - **To learn why a request was refused, read the `Tracon.Security` log category at `Information`; to debug a failure, search the server log for its `ref`.**
  - **Expect the clusters of failures Tracon does not own to start new fingerprints after the upgrade.** The message they are computed from changed. A classifier of your own that fingerprints such a failure should compute `RunErrorFingerprint.Compute($"{runError.Type}: {runError.Message}")`, or every foreign failure lands in one cluster.

- **Breaking: a schedule's runs belong to the user who last saved it, an open attribution scope wins over your `IRunAttributionContext`, and an eval runs its cases as its caller.** A schedule's payload named the user its runs were attributed to, an Admin's statement that Tracon never checked, so a schedule could charge any user's quota and run tools under that user's authorization. `PUT /api/schedules/{name}` now stores the `IRunAttributionContext` user of the caller on the schedule, on every save (an edit, and a save that only pauses it, included); the new `JobSchedule.UserId` (`userId` in the schedule JSON) holds it, and `createdBy` stays the audit actor of the first save. Each cron firing writes that user into the job over any `userId` the payload names, and keeps the payload's labels. A `userId` in a schedule payload (the envelope of `tracon.agent-batch` and `tracon.workflow`, or a `tracon.eval` payload) is refused with `400`, "The user a schedule runs as is the caller who saves it; remove 'userId' from the payload.", on `PUT` and in a trigger body. `POST /api/schedules/{name}/trigger` now runs as its caller, with the labels of the body's payload or else the schedule's. Code that saves a schedule to `IJobScheduleStore` sets `UserId` itself; a payload `userId` is never read. `tracon.agent-run`, `tracon.approval-resume` and `tracon.run-continuation` join `tracon.workflow-run` as keys no schedule may use: each carries one run that was checked when it was queued. `PUT` refuses them with `400` even when `TraconSchedulingOptions.HttpSchedulableHandlerKeys` names them (a list built from `JobHandlerKeys.BuiltIn` does, and still starts), `GET /api/schedules/handler-keys` leaves them out, a trigger of a schedule that names one of the four keys answers `400`, and a stored schedule for one of them no longer fires: the worker moves its next run time on, queues no job and logs a warning that asks you to delete it. An open `AmbientRunAttributionScope` now wins over the registered `IRunAttributionContext` on every read, its user and its labels together, not only for session ownership. Tracon opens that scope in its background jobs (queued agent and workflow runs, approval resumes, run continuations, agent batches, workflow batches, evals) and for live voice delegations, and `tracon.agent-batch` and `tracon.workflow` jobs now open it even when they name no user, so a context that returns a fixed service identity outside a request is no longer read there: a job that names no user runs with no user. A context no longer has to read the scope itself. `POST /api/evals/{name}/run` now runs the case runs as the caller, with the caller's labels; before, they had no user. An eval schedule runs its cases as the user who last saved it, and its payload may carry `labels` (checked, `400` on `PUT` and on a trigger). A live voice session's delegated runs now belong to the user `IRunAttributionContext` named when the session started, not to the audit actor. A migration adds a nullable `job_schedules.user_id` column (PostgreSQL `0077`, SQL Server `0070`, SQLite `0065`); it is not backfilled.
  What to do:
  - **Breaking: save again each schedule whose runs must belong to a user.** A schedule saved before the upgrade has no user, so its runs run with no user, also when its payload names a `userId`. The user is the caller who saves it.
  - **Breaking: remove `userId` from your schedule payloads and trigger bodies.** Keep `labels` there. A client that sent a `userId` to run a schedule as another user now gets `400`; the user who saves or triggers is the user the runs belong to.
  - **Breaking: delete each schedule for `tracon.agent-run`, `tracon.approval-resume` or `tracon.run-continuation`.** It stays in the store but no longer fires. To run an agent on a schedule, use `tracon.agent-batch`.
  - **If your `IRunAttributionContext` returns a service identity outside a request, open an `AmbientRunAttributionScope` with that identity in your own code instead.** Tracon's own jobs no longer read your context; they run as the user they recorded, or as no user.
  - **If your `IRunAttributionContext` reads `AmbientRunAttributionScope` outside a request, you can drop that fallback.** It is no longer asked while a scope is open.
  - **Breaking: if you implement `IJobScheduleStore`, store and return `JobSchedule.UserId` per tenant, and refuse one longer than a run's user with `ArgumentException`.** `JobScheduleStoreContract` has three new cases: `JobScheduleStoreContract.The_user_a_schedule_runs_as_round_trips_and_follows_the_last_save`, `JobScheduleStoreContract.A_user_longer_than_a_runs_user_is_refused` and `JobScheduleStoreContract.The_user_a_schedule_runs_as_stays_in_its_tenant`.

- **Deleting an agent and branching a session now say what they leave behind.** No behavior changed; the contract is written down and locked by tests. An agent's name is its identity: `DELETE /api/agents/{name}` deletes the definition and leaves the conversation memory, the session workspace files, the file memory and the sessions kept under the name, and an agent created again under that name reads them, in the same tenant only. Conversation memory stays with the user who said it; file memory is shared by every user of the name. `POST /api/sessions/{sessionId}/branch` copies the conversation only: the new session starts with an empty workspace, and a copied message refers to the source session's attachment, which goes when the source session is deleted. The `IAgentDefinitionStore.DeleteAsync` remarks, the two endpoint descriptions and the generated clients say the same.
  What to do:
  - **Before you reuse an agent name for another purpose, remove what the old agent kept.** Conversation memory and workspace files go with their session (`DELETE /api/sessions/{id}`, `DELETE /api/data-subjects/{id}`, or the `sessions` retention target). No Tracon path deletes file memory: use another name, or delete the `{tenant}/{agent}/` prefix in your file store.
  - **Keep the source session while a branch still needs its attachments.**

- **A session's workspace files can be read over HTTP and in the console.** `GET /api/sessions/{sessionId}/workspace` lists the files the agents of a session wrote (`agent`, `path`, `bytes`, `updatedAt`), ordered by agent and then by path, with `skip`/`take` paging (`take` 100 by default, cut to 500), `totalFiles`, and `usage`: the session's and the tenant's use against `MaxSessionBytes` and `MaxTenantBytes`, counted the way a write is checked (the UTF-8 bytes of each file and 1 KiB for each), and `maxFileBytes`. `usage.tenantBytes` is `null` when session ownership is on and the caller does not satisfy its `ManagementPolicy`. `GET /api/sessions/{sessionId}/workspace/file?agent=&path=` returns one file as `text/plain; charset=utf-8`, as an attachment, with `X-Content-Type-Options: nosniff`; a bad `agent` or `path` answers `400` before the session is looked up, and a file that is not there answers `404`. Both take the Reader role and the `runs:read` scope, follow session ownership like `GET /api/sessions/{id}`, and list a workflow's session too. The console's session page has a Workspace tab with the quota, the files by agent, a text view and a download. Neither endpoint writes or deletes a file. The generated .NET and TypeScript clients have the two operations. No migration is needed.
  What to do:
  - **Encode `agent` and `path` in the query string.** A `+` that is not sent as `%2B` reads as a space.
  - **If your API keys should not read what agents wrote, leave `runs:read` off them.** The files are readable with the same scope as the session's messages.

- **Breaking: the agent steps of a workflow remember and keep files under the workflow's session, and that session can be deleted, expired and erased.** An agent step with conversation memory or a session workspace did neither under a workflow, because the workflow's `sessionId` has no session record and nothing could have deleted what it kept. The workflow's top-level runs that carry the id now take the place of the record. A step searches memory at once; it writes memory and gets the `file_access_*` tools only after the workflow's run is in the run store, and it never creates a session record. `DELETE /api/sessions/{id}` with an id that only workflow runs carry deletes the memory records, the workspace files and the attachments kept under it and keeps the runs; it answers `404` when neither a session record nor a workflow run of the tenant carries the id, and `409` with `activeRunIds` while a workflow run under the id is `Running`, `Queued`, `AwaitingInput` or `AwaitingApproval`. A workflow run that was answered stays `AwaitingInput`, because it can be answered again. A failed delete leaves the rest in place, and a repeat finishes it. With session ownership on, the owner of a workflow's session is the user of its workflow runs; when they belong to more than one user, nobody owns it, and a run with no user counts as unowned. The new retention target `workflow_session_content` (`RetentionTargets.WorkflowSessionContent`, `Tracon:Retention:WorkflowSessionContent`) is user data and off by default: once every workflow run under a session has ended before the cutoff, it erases what the steps kept there and deletes no row, so `archive` and `maxRows` are refused for it (`400` on `PUT /api/retention/{target}`, a startup failure for `Archive` in configuration). A data subject erasure, its preview and the export now take a named workflow run's session copies with it. A migration adds a nullable `runs.content_erased_at` column, the mark that the target erased a session's copies (PostgreSQL 0076, SQL Server 0069, SQLite 0064); it is not backfilled and appears in neither the `runs_v1` view nor the API.
  What to do:
  - **Breaking: with session ownership on, expect `403` (`errorType` `session_owner_required`) when a run of any kind names another user's workflow session id.** A workflow, an agent turn, an OpenAI Responses `conversation` and an A2A conversation would otherwise reach the memory and the files that workflow's steps kept. Give each user's workflows their own session ids.
  - **Before you delete a workflow's session, cancel its waiting runs with `POST /api/runs/{runId}/cancel`.** The `409` names them in `activeRunIds`.
  - **If a workflow's steps should forget by age, set `workflow_session_content`.** Save a policy with `maxAgeDays`, or set `Tracon:Retention:WorkflowSessionContent:MaxAgeDays` with retention enabled.
  - **If you implement `IRetentionStore`, accept `workflow_session_content` or keep the target off.** A store that throws for a target it does not know fails the preview and the retention job once a policy gives this one an age.
  - **If a step now remembers or writes files where it should not, turn conversation memory or the workspace off in that agent's definition.** A step's workspace write asks for approval, so the workflow waits for input before the file is written.

- **The workspace limits count the UTF-8 bytes of the text on every store, also with content protection on.** The `Tracon:Workspace` limits were measured from what the store kept: SQL Server counted text as UTF-16 (two bytes for an ASCII character), and with content protection on every store counted the length of the ciphertext. They now count the UTF-8 bytes of the text everywhere. A migration adds `agent_files.content_bytes` and rebuilds the `agent_files_tenant_path_idx` index to include it (PostgreSQL 0075, SQL Server 0068, SQLite 0063); on PostgreSQL the rebuild holds a write lock on `agent_files` while it runs. Files written before keep no size until the first size check of their workspace reads them once and records it.
  What to do:
  - **On SQL Server, or with content protection on, check your `MaxFileBytes`, `MaxSessionBytes` and `MaxTenantBytes`.** The same setting now holds more text than before; if you raised it to make up for UTF-16 or for the ciphertext, lower it. No write that passed before is refused now.
  - **During a rolling upgrade, expect a file written by an instance of the earlier version to keep its old size until it is written again.** That instance does not update the size column.

- **A run of an agent with a session workspace is continued after a crash, and a recorded call that asks for approval is not asked again.** With `Tracon:RunContinuation` on, an orphaned run of an agent with `Workspace.Enabled` was refused; it is now continued. Its file calls and its conversation memory search (`search_conversation_memory`) are answered from the interrupted run's record like a registry tool's: a recorded write is not made again, and a recorded read returns what the file held then. A recorded `file_access_delete` stops the continuation, as a destructive tool does. A continued call that the interrupted run recorded, of any tool that asks for approval, is let through the approval step: no request is opened and no decision is written, because nothing runs. Before, the person was asked again, and approving ran the tool a second time. A call with no record asks for approval as before. The `toolTransform` parameter of `AgentDefinitionCompiler.Compile`, `CompileAsync` and `CompileParameterizedAsync` now reaches every server-side tool Tracon gives the agent: the registry tools, the knowledge search, the workspace's file tools and the conversation memory search. No migration is needed.
  What to do:
  - **If you pass your own `toolTransform`, expect it to see the `file_access_*` tools and `search_conversation_memory` too.** Return a tool unchanged when it is not one of yours.
  - **If you relied on a crashed workspace run staying closed, turn `Tracon:RunContinuation` off or keep the agent out of it.** The run is now continued.

- **What a tool reported is counted when a process stops in the middle of a run that does not stream, and in a child agent run.** A tool call that reported an amount (`TraconToolUsage.Report`) is now recorded the moment it ends, before its result goes back to the model, in a run that streams or not; before, a run that did not stream (a queued run, a workflow agent step, a run through the `/v1/*` endpoints) recorded its calls when it ended, so a process that stopped first left the amount in no record and the reconciliation counted the run at zero. When the reconciliation closes a child agent run, the amount its tools reported now goes to its root's quota counter, with no run and no token; before, a child closed this way added nothing. A process that was only silent and ends the child later does not add that amount again. A call that reported nothing is recorded when the run ends, as before. A call that reported an amount now waits for one store write before the model reads its result. No migration is needed.
  What to do:
  - **Nothing, unless your quota sits close to what a run spends on paid tools.** A run cut short by a restart now counts the amounts its tools had reported, so the counter can be higher than before after a restart.

- **The Production start warnings read what is stored, and say when an audit trail has no key.** With `Tracon:Retention:Enabled` off, the retention warning now reads the tenant-wide (`"*"`) retention policies once at start, the way `RequireProductionProfile()` answers `UnboundedRetention`, and stays quiet when they bound every target. A database audit log with no chain key (`Tracon:Audit:ChainKeyId`) now writes one warning at start in the `Production` environment, whether or not the host asks for the production profile. `RunAssertions.ForRunAsync(services, runId, tenantId)` reads a run that your own test host recorded and gives the same assertions as `TraconTestHost.RunAsync`.
  What to do:
  - **If your retention is a set of tenant-wide policies, nothing.** The warning that said retention was off is gone.
  - **If a Production process warns that its audit trail has no key, give it the key every other writer has.** A migrator or a worker that writes the same audit table without it leaves unsigned rows in a signed chain.

- **A platform operator who looks at another tenant keeps the rights it was let in with.** With `X-Tracon-Target-Tenant`, Tracon asked the platform policy again inside the target tenant for a route that names a tenant and for `canSwitchTenant` on `GET /api/tenants/current`, and the session management policy inside the target for the session listing. A host whose requirements read the current tenant (per-tenant permission grants) did not find the operator's grant there: `canSwitchTenant` read `false`, a tenant route answered `403`, and the session listing was narrowed to the operator's own sessions, which in another tenant is none. The platform questions are now answered from the check the switch passed in the caller's own tenant, and the session management policy is evaluated there too, before the switch. A session a user owns still opens only for that user. A run your `IRunAuthorizationHandler` refuses is now logged at `Debug` under `Tracon.RunAuthorization`.
  What to do:
  - **If your own run authorization handler, tool or sink checks a host-level permission, check it in the caller's own tenant.** Your `IHostTenantScope` has switched your framework to the target tenant there.
  - **If a run appears in `GET /api/runs` and answers `404` on `GET /api/runs/{id}`, turn on `Debug` for `Tracon.RunAuthorization`.** The line says whether your handler refused it.

- **An attachment kept in your own `IAttachmentStorage` is protected at rest like one kept in the database.** With content protection on and `ProtectedColumn.AttachmentContent` in scope (the default), the SQL stores handed `IAttachmentStorage.WriteAsync` the file itself; they now hand it the protection envelope the `attachments.content` column would hold, and open it when the attachment is read. An object written before is read as it is. `ByteSize` and `Sha256` stay the file's.
  What to do:
  - **If your `IAttachmentStorage` protects the bytes itself, stop.** It still reads correctly, but the content is encrypted twice.
  - **If your storage, or a tool outside Tracon, reads the objects directly, read them through `IAttachmentStore.OpenReadAsync` instead.** A new object is an envelope, and its length is not `ByteSize`.
  - **Do not run this version next to an earlier one on the same storage, and do not roll back once it has written an attachment.** An earlier version hands a new object to the caller and to the model as the envelope's bytes, with no error.

- **An AG-UI `RUN_ERROR` can say what the host decides, and a content guard's reason has a field of its own.** `TraconAGUIOptions.ResolveRunError` is given the failure (the exception, its stable error type, the correlation reference of the log line, Tracon's own `code` and `message`) and returns the event's `code` and `message`; `null` or a blank field keeps Tracon's value, and a resolver that throws is logged and leaves Tracon's values. Without it nothing changes. `TraconContentBlockedException.Reason` is the guard's own reason, and the `422` body of a refusal carries it as `reason`.
  What to do:
  - **If your front end parsed the guard's reason out of the `RUN_ERROR` message, read it from `TraconContentBlockedException.Reason` in a `ResolveRunError` instead.**
  - **If your users should not see the provider binding name a model failure's message names, set `ResolveRunError`.**

- **On SQL Server, a worker no longer finds no job while another worker's lease is reading the queue.** A lease read the queue with an update lock that it held, until the statement ended, on every row the read touched and not only on the job it took: a job of another lane, a job of a tenant at its ceiling, every ready job the sort read before it picked one. A lease that ran at that moment passed over those jobs and returned none although one was ready for it, so a worker that serves one lane could make a worker that serves another lane wait for its next poll. The lease now lists the oldest ready jobs without a lock and then locks only the job it takes. PostgreSQL and SQLite were not affected. No migration is needed.

- **A `search_knowledge` query's embedding tokens count in the run, and a run priced at several models is never re-priced at one.** The tokens a query embeds now reach the run's `usage`, its token and cost budget (`Tracon:AgentGraph:MaxTotalTokens`, `MaxTotalCost`) and the tenant's quota, priced at the embedding model, not the agent's; a run whose budget a search spends is cut off before its next model turn. The `search_knowledge` line of `GET /api/runs/{id}/tools` no longer carries `usage`, so the run's `nonTokenCost` no longer counts it under `unsummedItemCount`. `RunCost.IncludesOtherModels` (`cost.includesOtherModels`) is new: `true` when a summarizer, a loop judge or an embedding spent on a model other than the run's own, `false` for a one-model run, `null` for a run recorded before it existed. `POST /api/stats/recalculate-costs` now skips a `true` run and counts it under `runsSkipped`; before, a run whose models were all unpriced was priced whole at the agent's model once that model got a price. `TraconKnowledgeOptions.EmbeddingModel` (`Tracon:Knowledge:EmbeddingModel`) names the embedding model as your price table names it; without it the model the generator reports is used. An embedding model no price covers is named in a startup warning and in `pricing.unpricedModels` of `GET /api/diagnostics`. The SQL stores keep the marker in a new nullable `runs` column, `cost_includes_other_models`, added at the end of the table (PostgreSQL 0074, SQL Server 0067, SQLite 0062), and the `runs_v1` read view gains it as its last column.
  What to do:
  - **If a token or cost budget or a quota of yours is close to what a knowledge-heavy agent spends, raise it.** The embedding tokens of its searches now count; before, they reached no budget and no quota.
  - **Set `Tracon:Pricing:<provider>:<model>:Input` for your embedding model, and `Tracon:Knowledge:EmbeddingModel` when the name the generator reports does not match it.** An unpriced embedding's tokens are counted but add nothing to the run's cost.
  - **If you implement `IRunStore`, keep `RunCost.IncludesOtherModels` in `CompleteRunAsync` and `UpdateRunCostAsync` and read it back as written, `null` included.** `RunStoreContract` has two new cases: `RunStoreContract.CompleteRunAsync_keeps_the_cost_marker_of_another_models_usage` and `RunStoreContract.UpdateRunCostAsync_writes_the_cost_marker_of_another_models_usage`.
  - **If a report of yours read the `usage` of the `search_knowledge` call line, read the run's `usage` instead.**

- **Breaking: a webhook delivery's failure is counted once on its subscription.** The delivery job writes the failure of a delivery's last attempt again when the answer to its first write is lost, and runs that last attempt again when its job is leased again before the delivery was recorded as `Failed`. Each repeat raised `ConsecutiveFailures` once more, so the subscription reached `DisableAfterConsecutiveFailures` one delivery early. `IWebhookStore.RecordSubscriptionOutcomeAsync` now takes the delivery's id (`deliveryId`, right after `subscriptionId`): a failure of the delivery the counter counted last changes nothing, its update time included, and answers `false`. A success sets the counter to zero and keeps the remembered delivery; saving a subscription keeps it too, and no read reports it. `Guid.Empty` is refused with `ArgumentException`. The SQL stores keep it in a new nullable `webhook_subscriptions.last_failure_delivery_id` column (PostgreSQL `0073`, SQL Server `0066`, SQLite `0061`); a row written before the upgrade remembers no delivery and counts its next failure, as before. Only the last counted delivery is remembered: a repeat that comes after another delivery's failure was counted is counted again.
  What to do:
  - **Breaking: if you implement `IWebhookStore`, take `deliveryId` in `RecordSubscriptionOutcomeAsync` and remember the delivery whose failure you counted last.** Read and write it in the same atomic step as the counter, leave it alone on a success and on `SaveSubscriptionAsync`, and reject `Guid.Empty`. `WebhookStoreContract` has seven new cases: `WebhookStoreContract.A_failure_repeated_for_the_same_delivery_is_counted_once`, `WebhookStoreContract.Failures_of_different_deliveries_are_each_counted`, `WebhookStoreContract.Concurrent_failures_of_the_same_delivery_are_counted_once`, `WebhookStoreContract.A_repeated_failure_after_the_disable_reports_nothing_and_counts_nothing`, `WebhookStoreContract.A_success_between_a_failure_and_its_repeat_leaves_the_counter_at_zero`, `WebhookStoreContract.Saving_a_subscription_again_keeps_the_delivery_its_counter_last_counted` and `WebhookStoreContract.An_empty_delivery_id_is_rejected_and_counts_nothing`.
  - **If you call `RecordSubscriptionOutcomeAsync` yourself, pass the id of the delivery whose outcome it is.**

- **Breaking: a chosen run id belongs to one kind of queued call, and a different answer under a queued answer's id is a conflict.** `IWorkflowRunQueue.EnqueueRespondAsync` returned the first answer's run to any later answer under the same `NewRunId` once its job was written, so a caller whose answer differed believed it was applied. Every answer under a chosen `NewRunId` is now judged by the record that owns the id: the same answer to the same request gets the run back and writes nothing, even after the waiting run was cancelled or its request expired; a different answer (a different `Remember` included), an answer to another request or another run, and an id whose job no record names are refused with `TraconWorkflowQueueException` `Conflict`. When that record cannot be read the call fails with the store's exception and writes nothing. `EnqueueRunAsync`, `EnqueueResumeAsync` and `EnqueueRespondAsync` no longer return a job of another kind under the id they name (a run under a resume's id, an answer under a run's id), nor a job whose payload cannot be read: each is a `Conflict`. A queued resume's row now names the run it resumes (`ContinuedFromRunId`) from the moment it is queued, not from when a worker starts it, so `GET /api/runs?continuedFromRunId=` lists it while it waits, a run under its id does not take over its row (nor a resume a run's), and a second resume of the same run, under another id, is refused with `409` until the first one ends; before, both were accepted and did the same work. When two identical answers under one chosen id open the queued row together, the row now ends with the user and labels of the job the worker runs. The HTTP endpoints are unchanged: they name no run id of the caller's.
  What to do:
  - **If your code retries an answer under a derived `NewRunId`, send the same answer on every retry.** A retry that changes the answer now gets `Conflict`; before, it silently got the first answer's run.
  - **If your code queues a second resume of a run while the first is still queued, wait for the first to end or cancel it.** The second call now gets `Conflict`.
  - **If a resume stopped between its row and its job before you upgrade, repeat it under a new `NewRunId`.** Its row, written by an earlier version, names no source, so its repeat under the old id gets `Conflict` after the upgrade; the row stays `Queued` and does not block the run's next resume.

- **Breaking: a closed eval run stays closed, cancelling an eval job closes its eval run, and an eval schedule runs its suite's cases.** `IEvalStore.CompleteRunAsync` now returns `ValueTask<bool>`: `false` when the run does not exist or was already `Completed`, `Failed` or `Cancelled`, which it leaves as it is; `MarkRunRunningAsync` no longer marks a closed run `Running`. A run closed `Failed` because its job could not be queued, while the job was in fact written, no longer runs its cases and turns `Completed`: the job fails with the code `eval-run.already-failed` and no model is called. `POST /api/jobs/{id}/cancel` now closes the eval run of an eval job it cancels as `Cancelled`; before, a job cancelled before a worker took it left its eval run `Pending` for ever. An eval schedule (`tracon.eval`, payload `{"suiteName":"..."}`, the payload `POST /api/evals/{name}/run` writes) now opens its eval run before its job and queues one item per case of the suite, on its cron firing and on `POST /api/schedules/{name}/trigger`; before, the job failed for want of an eval run, and no case ran. A trigger whose suite is missing or empty, whose payload names no suite or carries a `numRepetitions` or `agentVersion` that is not a whole number, or whose suite has more cases than `MaxItemsPerJob` answers `400`; a cron firing in that case writes nothing for that occurrence and logs a warning. A handler whose close comes second (the run was cancelled while its cases ran) publishes no `eval.completed` event.
  What to do:
  - **Breaking: if you implement `IEvalStore`, return `bool` from `CompleteRunAsync` and make the check part of the write.** Write only a `Pending` or `Running` run, in both `CompleteRunAsync` and `MarkRunRunningAsync`, and return `false` for a closed or unknown run. `EvalStoreContract` has five new cases: `EvalStoreContract.CompleteRunAsync_leaves_a_closed_run_as_it_is`, `EvalStoreContract.Concurrent_closes_write_once`, `EvalStoreContract.CompleteRunAsync_closes_a_pending_run_and_a_running_run`, `EvalStoreContract.CompleteRunAsync_returns_false_for_an_unknown_run` and `EvalStoreContract.MarkRunRunningAsync_leaves_a_closed_run_as_it_is`.
  - **If you call `IEvalStore.CompleteRunAsync` yourself, read its answer.** `false` means another party closed the run first and its close is the one on record.
  - **If an eval schedule of yours carried a payload other than `{"suiteName":"..."}`, save it again with that shape.** It never ran a case before; it now answers `400` on a trigger.

- **Breaking: a run's first close wins, and a cancel that lands before a queued run starts keeps the run from running.** A queued agent run cancelled on an instance that does not hold it, after a worker took its job and before the worker opened its row, was written back to `Running`, called the model and told the sinks a second end. `IRunStore.StartRunAsync` now leaves a `Canceled` row as it is and returns it, and the run does not begin; a `Failed` or `Completed` row still opens again for a retry. `IRunStore.CompleteRunAsync` now returns `ValueTask<bool>`: `false` when the row was already `Completed`, `Failed` or `Canceled`, which it leaves as it is. A closer that comes second (a cancel, an expiry, reconciliation) writes no closing event and tells no sink, and a cancel that comes second answers `AlreadyEnded`. A run that reconciliation closed as `orphaned` while its process was only silent now stays `Failed` when the process ends it; before, the process's close overwrote the row. A queued agent run whose host stopped or whose job lost its lease now closes `Canceled` with error type `interrupted`, like a queued workflow run, and when its job has an attempt left (`TraconAsyncRunOptions.MaxAttempts` above 1) the next attempt opens the same row again: a sink hears a second start and a second end for that id. Cancelling such a run cancels its job and stamps `cancelRequestedAt`, which closes the row for good.
  What to do:
  - **Breaking: if you implement `IRunStore`, return `bool` from `CompleteRunAsync` and make the check part of the write.** Leave a closed row as it is and return `false`; keep throwing `TraconException` for a run that does not exist or belongs to another tenant. Leave a `Canceled` row as it is in `StartRunAsync` and return it. A `Canceled` row whose `Error.Type` is `interrupted` and whose `CancelRequestedAt` is `null` is the one exception: a start opens it, a close writes over it, and `RequestCancellationAsync` stamps it and returns `true`. `RunStoreContract` has ten new cases: `RunStoreContract.CompleteRunAsync_leaves_a_closed_row_as_it_is_and_says_false`, `RunStoreContract.CompleteRunAsync_two_closers_at_once_one_wins`, `RunStoreContract.CompleteRunAsync_throws_for_a_closed_row_of_another_tenant`, `RunStoreContract.CompleteRunAsync_writes_over_a_canceled_row_its_job_continues`, `RunStoreContract.StartRunAsync_leaves_a_canceled_row_as_it_is_and_returns_it`, `RunStoreContract.StartRunAsync_opens_a_completed_or_failed_row_again`, `RunStoreContract.StartRunAsync_opens_a_canceled_row_its_job_continues`, `RunStoreContract.StartRunAsync_on_another_tenants_canceled_row_throws_and_leaves_it_as_it_is`, `RunStoreContract.A_cancel_request_closes_a_row_its_job_continues_for_good` and `RunStoreContract.A_cancel_request_does_not_reach_a_canceled_row_nobody_continues`.
  - **If you call `CompleteRunAsync` yourself, read its answer.** `false` means another party closed the run first and its close is the one on record.
  - **If a dashboard or a sink of yours relied on a run's own close replacing an `orphaned` close, read the run's events instead.** The process's closing event is still appended.

- **Quota writes count a cancelled run once, book what a late tool spent before it failed, and never claim a threshold no one hears.** A run whose own token was cancelled after its quota entry was written took the entry back from its tree and then wrote it a second time as it closed cancelled, so the tree's next start was refused at twice the tokens it had spent; the entry is now written once and stays counted. A tool that ran past its timeout, reported an amount through `TraconToolUsage.Report` and then failed or stopped on the cancelled token booked nothing; its amount now reaches the call's record and the quota counter, as a late success's does. A late tool amount, the share of a run an interruption closed and a workflow root's own share have no stream to write a quota notice into: with no webhook subscription to `quota.threshold`, they no longer claim the threshold they cross, and the next run that adds to the same counter announces it in its own stream (`TraconQuotaOptions.PublishThresholdToRunStream`).
  What to do:
  - **Nothing.**

- **A refusal the approval pre-check held for a call that never ran no longer answers a later call of the same tool with the same id.** Some models give every call to a tool the same id. When the refused call never reached the tool chain, its held refusal answered the later call too: the later call's request was not listed in `pendingRequestIds` and a decision on it answered `409`, although every check allowed it. A call that every check allows now ends such a refusal for its tool; the refused call itself still never runs. A plain agent's later request is still treated as answered when the history holds an answer under the same request id, which it does when the earlier call's answer was recorded.
  What to do:
  - **Nothing.**

- **The management console now uses neutral surfaces, a floating sidebar, frosted glass floating layers, and unified surface primitives.** Dark and light surface tokens (`bg`, `panel`, `raised`, `line`, `line-strong`) are neutralised while accent, status, chart series, and typography scales stay unchanged. Floating layers (top bar, dialogs, menus, command palette, tooltips) use frosted glass backed by worst-case composited WCAG contrast checks and fall back to opaque surfaces under `prefers-contrast: more` or `prefers-reduced-transparency: reduce`. All nested surfaces, inset bands, and inline chips route through shared UI primitives enforced by a build gate.

- **`FakeModelProvider` hands each scripted step to exactly one model call when runs call it at the same moment.** One provider serves every run of a host and the job worker runs several at once, but the steps sat in a queue that was not safe for concurrent use: a step could reach two runs, or none, so a tool scripted once ran twice or never and a test that held two runs together failed now and then.
  What to do:
  - **Nothing, unless a test of yours worked around it** (for example by giving each concurrent run a provider of its own); the workaround can go.

- **Your own tenant scope is opened on the paths that outlive their request, and closing records agree with what a stream, a sink and a cancel say.** A registered `IHostTenantScope` is now called around a streamed A2A turn, every MCP tool call (task mode included) and each live voice delegation, so a tool reads your tenant even when your framework keeps the request's tenant on the `HttpContext`; on the first two it is called inside the scope your middleware opened, for the same tenant. An eval run is stored before its job, and a job cancelled while a worker runs it closes its eval run `Cancelled`. A streamed workflow's closing event is the stored one (number, time, cut text), and a workflow run stopped before it started closes `Canceled` with one terminal event. A cancel answers with the closed row, a judge run of the control plane never reaches a sink, and reconciliation finishes each claimed run's announcement on a budget of its own while the host stops. The request of an approval-required call the pre-check refused is no longer listed as pending; a decision on it answers `409` and saves no standing rule. The provider's words are taken only after Tracon's own provider sentence, and the Anthropic SDK's `Status Code:` line is left out of them. Two answers under one chosen `NewRunId` are decided by the record that names it. A value-less run records the defaults it was compiled with. The OpenAPI document lists the `403` of the platform-authority filters and the directory's `500`; both generated clients follow. `TraconTestHost.Client` throws after `StopAsync`.
  What to do:
  - **If your `IHostTenantScope` does more on `Dispose` than restore the value it set, make a second `Begin` for the tenant already current safe to end on its own.** `HostTenantScopeContract` has a new case for it, `HostTenantScopeContract.A_scope_opened_again_for_the_tenant_already_current_keeps_it_current_and_restores_it`; run it against your implementation.
  - **If you implement `IWorkflowResponseStore`, refuse a second record under one `ResponseRunId`** (with a claim or without) and keep the first; `WorkflowResponseStoreContract` has a new case, `WorkflowResponseStoreContract.A_second_record_under_one_response_run_id_is_refused_and_the_first_is_kept`.
  - **If your classifier or code cut a run error at `Provider said:`, check the error type first** (`upstream_error`); other messages may quote the same words.
  - **If a test sent requests through `TraconTestHost.Client` after `StopAsync`, expect an `InvalidOperationException`.**

- **A platform operator manages a tenant's quota from outside the tenant, and a request in another tenant opens your own tenant scope.** A quota is the platform's limit on a tenant, but the only way to write one was the tenant's own `PUT /api/quotas`, which a read-only visit refuses. `GET`, `PUT` and `DELETE /api/tenants/{tenantId}/quotas` and `GET /api/tenants/{tenantId}/quotas/usage` take the tenant from the route, like the provider, egress and tool policy routes, need platform authority for another tenant and work in every cross-tenant mode; the console's tenant panel edits them. A request that targets another tenant with `X-Tracon-Target-Tenant` now also calls a registered `IHostTenantScope` with that tenant, in the endpoint and around a streamed answer, before your `ITenantContext` is asked, so your run gate, tools and run event sinks work in the tenant Tracon records the work in.
  What to do:
  - **Breaking: if your host binds its own `ITenantContext`, registers no `IHostTenantScope` and uses `CrossTenantAccess = ReadWrite`, register one.** Without it every request but `GET` and `HEAD` in another tenant answers `403` (`Cross-tenant write unavailable`): your code would have run in the operator's own tenant. Your existing job-worker `IHostTenantScope` serves both callers; a `Begin` that throws answers `500`, and the exception is logged.
  - **If you wrote quota rules into another tenant through the store, call `PUT /api/tenants/{tenantId}/quotas` instead.** The audit trail then names the operator.

- **A voice conversation's record counts the turns a failure ended.** A turn that a provider, the model or the run fails sends `error` and `done` and keeps the connection, so a conversation a failure cut short ended `Client`, like one the user finished. `VoiceSessionRecord.FailedTurns` counts those turns, the opening included; a refused turn and a turn the client cut off are not counted. The three SQL providers add the `failed_turns` column (`NOT NULL DEFAULT 0`) at the end of `voice_sessions`; `VoiceSessionStoreContract` has a new case.
  What to do:
  - **If an `IVoiceSessionObserver` of yours evaluates conversations, read `Record.FailedTurns` before you judge one.**
  - **If you wrote an `IVoiceSessionStore`, store and read `FailedTurns`,** and run the new contract case, `VoiceSessionStoreContract.The_failed_turn_count_is_read_back_and_updated_by_the_closing_write`, against it.

- **An agent run your code starts below a run asks the tree's quota, a retried eval run stays open, and a test can stop the host.** A run started with `TraconRunOptions.ParentRunId` inside a function node, a step run or a tool joined the tree but asked no quota, so a tenant whose token quota was spent kept calling the model; it now asks the token and cost limits, as an agent step does, and a refusal throws `TraconTenantQuotaExceededException` before the run writes a row. An eval job attempt that fails and will be retried no longer writes the eval run `Failed`; only the attempt the job ends on does, and the job queue closes a run still open when it ends the job. `TraconTestHost.StopAsync` stops the host as a deployment does and keeps its stores readable.
  What to do:
  - **If a function node, a step or a tool of yours starts agents below a run, expect `tenant_quota_exceeded` once the tenant's token or cost quota is spent.**
  - **If a client stopped polling an eval run at its first `Failed`, nothing changes for you except that it now holds.** A run that shows `Failed` is final.

- **`RequireProductionProfile` reads tenant-wide retention policies, and a host can make strict schemas the default.** `UnboundedRetention` read only `Tracon:Retention:Enabled`, although its remedy offered store policies; it now reads the `"*"` policies once at start, and every target whose default carries an age must have an enabled one with an age or a row limit. `OpenAIProviderOptions.StrictJsonSchema` and `AzureOpenAIProviderOptions.StrictJsonSchema` are the default of the strict setting for definitions that do not set it; a definition's own value wins.
  What to do:
  - **If you accepted `UnboundedRetention` because your policies live in the store, remove the accept** once every bounded target has an enabled `"*"` policy.

- **A platform operator can work in another tenant from the management API and the console, and a host with its own `ITenantContext` now asks for `Tracon.PlatformAdmin` on cross-tenant calls.** An operator who served several tenants had to sign in once for each tenant, or call the store from code. `TraconEndpointOptions.CrossTenantAccess` (`CrossTenantAccessMode.Off` by default) lets a platform-authorized caller name another tenant in the `X-Tracon-Target-Tenant` header: `ReadOnly` allows `GET` and `HEAD` only, `ReadWrite` allows every method, and each endpoint still asks its own role and key scope. The header works only on the management `/api/*` group; `/v1/*`, AG-UI, A2A, MCP, voice and triggers answer `403` to a header that names another tenant. The audit trail records the real operator. `GET /api/tenants/directory` lists the tenants an operator can pick from an `ITenantDirectory` (by default the tenant store plus the host's tenant source), `GET /api/tenants/current` also returns `ownTenantId`, `canSwitchTenant` and `crossTenantAccess`, and the console shows a tenant picker when the mode is on. The playground stays locked while the console visits another tenant.
  What to do:
  - **Breaking: if your host registers its own `ITenantContext` and does not call `UseTenancy()`, register the `Tracon.PlatformAdmin` policy (`TraconPolicies.PlatformAdmin`) for the users who may act across tenants.** Tracon now treats such a host as multi-tenant, so a signed-in caller who writes to another tenant's records (a provider binding, for example) without that policy gets `403`. Before, any `Admin` could.
  - **If your `ITenantContext` does not read `AmbientTenantScope.Current` first, make it do so before you turn on `CrossTenantAccess`.** A request that targets another tenant gets `403` when your context still reports the caller's own tenant; it does not run in the wrong tenant.
  - **To let operators inspect other tenants, set `CrossTenantAccess` to `ReadOnly` first,** and `ReadWrite` only when they must change records there. `AllowedTenants` still limits which tenants can be named.
  - **If you list your tenants somewhere other than the tenant store, register your own `ITenantDirectory`.** Tracon removes duplicates, sorts the list and drops identifiers it would refuse.

- **A run's sinks hear its end after the row says it ended, and a cancelled run says why it stopped.** A sink that read the run when it heard `RunCompleted`, `RunFailed` or `RunAwaitingInput` could still see `Running`, and a workflow's open requests could be missing, so an answer queued from the sink was refused. Every runner now writes the closing event, then the row's final status, then a workflow's open requests, and calls the sinks last, also when one of those writes fails. A workflow's `RunAwaitingInput` event carries the open requests (`[{"requestId":…,"portId":…}]`) unless `RecordToolPayloads` is off. A queued workflow that a stopping worker or a lost lease interrupts closes `Canceled` with `Error.Type` `interrupted`, so a reader can tell it from an operator's cancel; every path of `IRunCancellationService` writes `CancelRequestedAt` before the run stops; and the closing event of a `Canceled` run carries the error's message. `IRunStore.RequestCancellationAsync` also accepts a run that is `AwaitingInput` or `AwaitingApproval`.
  What to do:
  - **If a sink of yours re-read the run or waited before it answered a workflow's request, remove the retry or the wait.** The row and the requests are written when the sink hears the end.
  - **If you treat every `Canceled` run as a person's decision, check `Error.Type` and `CancelRequestedAt`.** `interrupted` with no `CancelRequestedAt` means the host stopped or the lease was lost, and the run can be resumed; a filled `CancelRequestedAt` means someone asked.
  - **If you wrote an `IRunStore`, let `RequestCancellationAsync` write the request for `AwaitingInput` and `AwaitingApproval` runs too,** and run the new `RunStoreContract` cases against it.
  - **If an alert matched the text "The run was canceled." on every cancelled run, match the status instead.** The closing event now carries the run's own message when it has one.

- **Breaking: an agent run opened with `ParentRunId` joins the parent's tree.** A catalog agent that a workflow executor built in code, a step or a tool started with `TraconRunOptions { ParentRunId = … }` was written as a root (`Depth` 0, no `RootRunId`): the parent's `treeUsage` and `treeCost` missed it, the quota counted it as a run of its own, and cancelling the root did not stop it. When the parent is the run the code runs in, and both belong to the same tenant, the child now takes the parent's root, depth plus one, budget, session and culture; cancelling the root reaches it. A parent named outside its run (a background task, a later job) also places the run below it, with `Depth` 1, `RootRunId` the parent, a budget of its own, and tokens and cost counted under its own name with no run. A parent of another tenant is never joined.
  What to do:
  - **If you start agents with `ParentRunId` and relied on them being roots, expect a child's rules.** A tool that asks for approval fails the run instead of waiting, the run receives no parameter values, it publishes no `run.completed` webhook of its own and online evaluation does not sample it. To keep a root, leave `ParentRunId` and `RootRunId` unset.
  - **If a parent and its children now stop early, check the parent's budget.** They share one ceiling; before, each child had none.
  - **If you name a parent from outside its run and want one ceiling for the tree, pass the root's `Budget`, or set `RootRunId` and `Depth` yourself for a run deeper than one level.** Tracon does not read the store to find them.

- **A run that something other than its runner ends now tells your run event sinks, and your code can cancel any run, including one that waits for a person.** A workflow request that expired, a tool approval that expired, a queue that refused a job, a job the worker failed without running, an answer that lost its claim, an interrupted run and an orphan were each closed by a plain write to the run's row, so an `IRunEventSink` saw the run start and never saw it end, and a domain record kept in step with the run stayed locked. Each of these closes now writes the closing event (`RunCompleted` or `RunFailed`, the runner's own text) and hands it to every sink of the process that closed the run; the run's event count includes it. `IRunCancellationService.CancelAsync(runId, reason, cancellationToken)` stops a queued run, a run held by this process, a run held by another instance and a run that waits for a person, in the order `POST /api/runs/{id}/cancel` always followed. **`POST /api/runs/{id}/cancel` on a run in `AwaitingInput` or `AwaitingApproval` answers `202` and the run is `Canceled`; it answered `409` before.** Cancelling a waiting workflow closes its open requests, and cancelling a waiting agent closes its pending tool approvals without a decision (status `Expired`); an answer or a decision that comes later is refused, and one that crosses the cancel loses to it. The contract suites gained `PendingApprovalStoreContract.A_request_decided_first_is_not_closed_with_its_run`, `PendingApprovalStoreContract.Closing_a_run_closes_its_pending_requests_without_a_decision`, `PendingApprovalStoreContract.Closing_a_run_does_not_reach_the_requests_of_another_tenant`, `PendingApprovalStoreContract.The_requests_of_a_run_are_listed_in_any_status_and_only_in_the_callers_tenant`, `WorkflowRequestStoreContract.Another_tenant_cannot_close_the_rows_of_a_run`, `WorkflowRequestStoreContract.Closing_a_run_closes_every_open_row_of_it_answered_or_not_and_no_other_run`, `WorkflowRequestStoreContract.Closing_a_run_twice_changes_nothing_the_second_time_and_expiry_does_not_find_the_rows_again`, `RunStoreContract.RequestCancellationAsync_works_on_a_run_that_waits_for_a_person` and `RunStoreContract.RequestCancellationAsync_ignores_another_tenants_waiting_run`.
  What to do:
  - **If you keep a domain record in step with a run, drop the webhook or the polling you added for the end of a run and read the closing event in your sink.** A run that waited for a person and was answered ends `Completed` when its request's time comes, and the sink hears that too.
  - **If you cancel a run with your own loopback call, or with `IJobStore.CancelAsync`, `IRunCancellationRegistry.TryCancel` and `IRunStore.RequestCancellationAsync` in sequence, inject `IRunCancellationService` and call `CancelAsync`.** It asks no authorization rule: ask yours first. `NotReachable` is the case the endpoint answers `409` for: the run is on another instance and `Tracon:RunReconciliation:Enabled` is off.
  - **If a client read `409` from the cancel endpoint as "this run cannot be stopped", read `202` and the run's `status` instead.**
  - **If you wrote an `IWorkflowRequestStore` or an `IPendingApprovalStore`, implement `CloseByRunAsync`.** The default closes nothing, so your store still compiles: the requests stay open until they expire and the approvals stay pending, and a resume that follows a decision made on a cancelled run is refused. Run the new `WorkflowRequestStoreContract` and `PendingApprovalStoreContract` cases against it. No migration is needed.
  - **If you wrote an `IPendingApprovalStore`, implement `ListByRunAsync` too, or a cancel misses the run that carries a decision out.** Cancelling a run whose tool approval was decided stops the run that carries the decision out, and finds it through the run's approvals in any status. The default returns nothing, so your store still compiles, but a cancel of a run whose approval was decided then closes only the run that asked: a run a worker already holds goes on and its approved tool still runs, as it did before this release. `PendingApprovalStoreContract` has the case.

- **Every job attempt is a `tracon.job` span, and a failed run can say why a provider refused the call.** A host that added the `Tracon` source to its OpenTelemetry pipeline saw a queued agent run start a trace of its own, and no span at all for a job that runs no model (retention, webhook delivery, evaluation, your own handlers). The job worker now opens one `tracon.job` span for each attempt, around the handler and the write of its outcome, so the run and the HTTP calls the handler starts are its children. It carries `tracon.job.id`, `tracon.job.attempt`, `tracon.job.handler_key`, `tracon.job.lane` and `tracon.tenant.id`, and ends with `tracon.job.outcome` (`completed`, `failed`, `retry`, `time_limit`, `interrupted`, `cancelled`, `lease_lost` or `unwritten`). A failed attempt sets the span's status to `Error` and names the exception type; the exception's message is never written to a span. The span starts its own trace: the trace of the request that queued the job is not kept. Separately, a run that a model provider rejected recorded only the status (`HTTP 400`), and the reason (`thinking level minimal is not supported...`) was in the log only. `Tracon:Observability:RecordProviderErrorText` (off by default) appends the provider's sentence to the run's error message as `Provider said: "..."`, cut to 200 characters with the call's key replaced, and fills the new `ProviderInvocationException.ProviderErrorText`. The text is read only from a `4xx` answer of the provider, so a refused connection, a timeout, a `5xx` (a gateway's body names what it could not reach), a `401`, a `403` and a `407` add none. The error class and fingerprint of the built-in classifier are computed without the text; a classifier you register gets the whole message. The text reaches everything the run record reaches: the runs API and the run page, the run's events, the workflow event stream, the status of an MCP task built from the run record, the `run.failed` webhook, exports and the status of the run span. The error message of a job, the error of a batch item, a webhook delivery's error, the error frame of an agent stream and the HTTP problem response do not carry it. The observability guide now also says how to read the span of an agent: the agent framework creates it as `chat <model>` and renames it while the call runs, so a processor that reads `Activity.OperationName`, or copies a span when it starts, sees a second `chat` span and no `invoke_agent` span; read `DisplayName` and the tags when the span stops, and count model calls by `gen_ai.operation.name`.
  What to do:
  - **If your exporter or processor shows two `chat` spans for one model call, read `Activity.DisplayName` and the tags when the span ends, not `OperationName` or the span at its start.** A model call is the span whose `gen_ai.operation.name` is `chat`. No setting of Tracon changes this: the name is the agent framework's.
  - **If you add a `tracon.job` span of your own around a handler, remove it unless you want the second one.** The span of the worker already holds the attempt, the lane and the outcome.
  - **If you turn on `RecordProviderErrorText`, read what your providers say first.** Only the key of the call is replaced. The text is as readable as the run record is, and it stays as long as the record does.
  - **If you register an `IRunErrorClassifier` and turn on `RecordProviderErrorText`, match on `RunError.Type` and cut the message at ` Provider said: "` before you match on words.** The built-in classifier already does.

- **A failed job can wait before its next attempt, a handler can read the attempt limit that applies to its job, and `CronExpression` is public.** An exception a handler did not classify left its job leasable at the worker's next poll, so a failure that lasts a minute, such as a database restart, spent every attempt within seconds. `Tracon:Scheduling:RetryDelay` (off by default) holds a failed attempt that asked for no delay back for that long, doubled for each earlier failure, up to `Tracon:Scheduling:MaxRetryDelay` (5 minutes by default); a delay the handler asks for with `JobRetryException.RetryAfter` always wins, and a job whose lease ran out is not held back. The time is a floor: the job is leased at the first poll after it, so the real wait is the time plus up to one `PollInterval` (ten seconds by default), and the worker warns at start when `RetryDelay` is below `PollInterval`. A job a schedule or an HTTP call queues carries no limit of its own (`JobRecord.MaxAttempts` is `null`), so a handler could not tell its last attempt: `JobContext.MaxAttempts` now holds the limit the worker applies. `CronExpression`, the parser the worker and `PUT /api/schedules/{name}` use, moved from `Tracon.Core` to `Tracon.Abstractions` and is public, so a host that writes a schedule from code can take its first `NextRunAt` from `CronExpression.Parse(...).GetNextOccurrence(...)`. The contract suite gained `JobStoreContract.ReleaseForRetryAsync_with_a_delay_holds_the_job_back_until_the_delay_has_passed`.
  What to do:
  - **If you build a `JobContext` yourself (a unit test of a handler), set `MaxAttempts`; this does not compile until you do.** The property is `required` on the existing `JobContext` type. The worker always sets it, and `JobHandlerContract` sets it for you.
  - **If a handler copied the default attempt limit to know its last attempt, read `context.MaxAttempts` instead.**
  - **If your jobs fail on a dependency that is down for a while, set `Tracon:Scheduling:RetryDelay` well above `PollInterval`.** It must be greater than zero, and `MaxRetryDelay` must be at least as long: a `RetryDelay` above 5 minutes needs a `MaxRetryDelay` of its own, or the host stops at startup and names both settings.
  - **If you write schedules to `IJobScheduleStore`, give each one `NextRunAt = CronExpression.Parse(cron).GetNextOccurrence(now, zone)`.** A schedule saved without it never runs.

- **A `[TraconTool]` method can be an instance method, and every call builds its class inside a scope of its own.** A tool that needs a repository or a `DbContext` had to be written as a static method plus a hand-written `AddScopedTool(AIFunctionFactory.Create(...))` bridge, which gave up the schema, the descriptions and the argument binding the generator writes. Mark the instance method and take the dependency in the constructor: `AddGeneratedTools()` registers it through the same per-call scope as `AddScopedTool`, with the same approval, permission, timeout and output settings from the attribute. The call uses the container's own object when the container holds the class, and otherwise builds one from the class's single public constructor, taking each parameter from the call's scope; an object the generated code built is disposed after the call, one the container holds is left to its scope. Authorization, argument validation and the approval wait sit outside the scope, so a call a caller may not make builds no object. `AddToolsFrom<T>()` accepts an instance method by the same rule. A static method is registered exactly as before: its generated code does not change.
  `TRC0007` now means that the class of an instance method cannot be built this way, and its message names the reason: the class is abstract, an interface, generic, a struct, has no public constructor or more than one, has a `required` member its constructor does not set (a constructor marked `[SetsRequiredMembers]` is fine), or a constructor parameter is passed by reference or has a type a container cannot supply. `AddToolsFrom<T>()` throws the same reason at startup. This is a build break only for code that asserted the old message text. The generated `TraconGeneratedTools.Create()` (internal to your assembly) now lists only the static tools; an instance tool is registered inside `AddGeneratedTools()`, so code that read `Create()` to find every generated tool must read the container instead.
  What to do:
  - **If a static method plus an `AddScopedTool` bridge exists only to reach a scoped dependency, mark an instance method on a class that takes the dependency in its constructor, and delete the bridge.** The class needs exactly one public constructor; a class with two gets `TRC0007`.
  - **If your class needs a constructor argument the container cannot supply, register the class yourself (`AddScoped`/`AddTransient`) and the call will use that registration.** Do not register it as a singleton: it would keep the scoped dependencies of the first call.
  - **If a test or an alert matches the old `TRC0007` or `AddToolsFrom` instance-method message ("MAF passes an empty provider"), match the new reason text.**

- **A voice conversation's record is written before `ended` is sent, and `IVoiceSessionObserver` tells you when a conversation is over.** The server sent `ended` and wrote the record afterwards, so a client that read the record the moment it saw `ended` raced the write, and a host that processed the result of a conversation (a transcript, an evaluation, the cost) had to wait for a fixed time or read again. The order is now `done`, the record, `ended`, the close, for an agent that ends the conversation and for the limit a host set with `MaxDuration` alike; every other end writes the record before the close. A store that throws is logged and `ended` and the close still go out. `IVoiceSessionObserver.OnEndedAsync` is called once for each conversation, after the socket is closed and the record is written, with the closing record and `RecordSaved` (`false` when the store threw). It serves the conversation Tracon runs (`UseVoiceConversation`) and a provider-hosted live session (`UseLiveVoice`); only the closing record calls it, not the record a live session writes when it opens. Every observer is called together and is given ten seconds in all (one that blocks its thread is cut at the same budget); one that throws or is late is logged and changes nothing for the client, the record or the other observers. A live session's `DELETE` answers once the record is written and its observers run in the background, and a host that stops writes every closing record before it waits for them, ten seconds in all however many sessions it closes. The protocol is unchanged: the order of the frames and `@tracon/client` behave as before.
  What to do:
  - **If a client waits after `ended` before it reads the conversation's record, remove the wait.** The record is in `IVoiceSessionStore` when `ended` arrives, unless the store threw.
  - **To start work when a conversation ends, register an `IVoiceSessionObserver` and queue the work.** `services.AddSingleton<IVoiceSessionObserver, YourObserver>()`; the call is awaited and keeps the tenant's connection slot taken until it returns, so write to a queue and return. One instance serves every tenant at once: read the tenant from `Record.TenantId`.
  - **If your `IVoiceSessionStore.SaveAsync` is slow, expect `ended` and the close to wait for it.** They used to go out first.
  - **If you use observers, set the host's `ShutdownTimeout` to at least fifteen seconds.** A conversation waits up to five seconds for the client's answer to its close and then up to ten for its observers; a shorter timeout cuts the wait and an observer not yet called is not called.

- **A workflow can have its own lane, and a tenant can be held to more than one ceiling in the queue.** Every queued workflow run is one handler key, so `LaneByHandlerKey` sent a heavy workflow (media generation) and a light one (a check on a session) to the same lane, and the light one waited behind the heavy one. `Tracon:Workflows:LaneByWorkflow` maps a workflow's name to a lane, for a workflow defined in code and a saved one alike, and a lane budget in `MaxConcurrentJobsPerLane` then holds the heavy one without holding the other. `WorkflowEnqueueRunRequest.Lane`, `WorkflowEnqueueResumeRequest.Lane` and `WorkflowEnqueueRespondRequest.Lane` name a lane from host code; the workflow run, resume and respond endpoints take none, and a schedule's `lane` is the one HTTP way to name one. A resume and an answer keep the lane of the job of the run they continue, and an interrupted run is continued by its own job, in its lane. A workflow queued by an inbound trigger, and one a schedule fires with its lane left at `default`, take the map too. A process that runs a worker and does not lease a lane the map names logs one warning at startup. The per-tenant lease ceiling is now a list: `Tracon:Workflows:MaxConcurrentRunsPerTenant` and your own ceiling used to exclude each other at startup, and now both apply, each counted by itself, so a tenant at its workflow ceiling is still served its other jobs. The key sets of two ceilings must not overlap. The contract suite gained `JobStoreContract.Lease_with_a_tenant_cap_counts_a_key_it_names_twice_in_another_letter_case_once`, `JobStoreContract.Lease_with_a_tenant_cap_counts_a_key_it_names_twice_once`, `JobStoreContract.Lease_with_a_tenant_cap_list_that_holds_a_null_or_a_broken_cap_is_refused`, `JobStoreContract.Lease_with_a_tenant_cap_that_names_a_blank_handler_key_is_refused`, `JobStoreContract.Lease_with_an_empty_list_of_tenant_caps_applies_none`, `JobStoreContract.Lease_with_tenant_caps_that_name_one_key_in_two_letter_cases_is_refused`, `JobStoreContract.Lease_with_tenant_caps_that_share_a_handler_key_is_refused`, `JobStoreContract.Lease_with_three_tenant_caps_holds_each_key_set_to_its_own_number`, `JobStoreContract.Lease_with_two_tenant_caps_counts_the_keys_of_one_cap_together_and_not_with_the_other_cap`, `JobStoreContract.Lease_with_two_tenant_caps_does_not_count_a_lease_that_has_expired_under_either_cap`, `JobStoreContract.Lease_with_two_tenant_caps_does_not_count_one_caps_leases_against_the_other`, `JobStoreContract.Lease_with_two_tenant_caps_does_not_count_the_leases_of_another_tenant_under_either_cap`, `JobStoreContract.Lease_with_two_tenant_caps_holds_a_tenant_to_each_cap_on_its_own`, `JobStoreContract.Lease_with_two_tenant_caps_serves_a_tenant_at_a_cap_a_job_of_a_key_no_cap_names` and `JobStoreContract.Lease_with_two_tenant_caps_still_honors_the_lane_filter`.
  What to do:
  - **If your workflows differ a lot in cost, map them: `Tracon:Workflows:LaneByWorkflow:render-episode=media-generation` with `Tracon:Scheduling:MaxConcurrentJobsPerLane:media-generation=1`.** Name every lane you map in `Lanes` or `MaxConcurrentJobsPerLane` of at least one worker, or its jobs wait for a worker that does not exist.
  - **Breaking: replace `Tracon:Scheduling:TenantCapHandlerKeys` and `Tracon:Scheduling:MaxLeasedPerTenant` with `Tracon:Scheduling:TenantCaps`, an entry for each ceiling (`TenantCaps:0:HandlerKeys:0`, `TenantCaps:0:MaxLeasedPerTenant`).** The two old keys are no longer read: a host that still sets one stops at startup, and the message names the key that replaces it. In code, `TraconSchedulingOptions.TenantCapHandlerKeys` and `MaxLeasedPerTenant` are gone; add `JobTenantCap` items to `TenantCaps`.
  - **Breaking: if you wrote an `IJobStore`, read `JobLeaseRequest.TenantCaps` (a list) where you read `TenantCap`; this does not compile until you do.** Count each ceiling by itself, skip a job only for the ceiling its key belongs to, and refuse with `ArgumentException` a ceiling that names no key or no room and two ceilings that name the same key. Run the new `JobStoreContract` cases against it. No migration is needed.
  - **If you set both a ceiling of your own and `MaxConcurrentRunsPerTenant`, name no key of `tracon.workflow` or `tracon.workflow-run` in your own.** A host that does stops at startup and the error names both settings.

- **A call to a tool that waits for approval is now checked against the tenant's tool policy, your `IToolAuthorizationHandler` and your `IToolArgumentsValidator` before anyone is asked to approve it.** The approval request used to open first, so a call the policy, the handler or the validator refused was refused only after a person had approved it: the approver approved something that could not run, an AG-UI client received an interrupt for it, a queued run waited in the inbox for it, and the approval record said the opposite of what happened. The documented order (authorization, validation, then the approval wait) held only for a call that runs; the framework's tool-call loop answers a call that waits with a request and never invokes the tool, so none of those layers ran. A refused call now opens no request: no approval card, no interrupt, no inbox row, no workflow request. The model reads the same text it reads for a tool without approval, and the run goes on in the same turn. A call that passes opens the request as before and is checked again after the approval, right before the body, because a permission can be taken away while a request waits. A call refused before the request is not decided a second time by the gate that refused it, so a handler, a policy store or a validator that changes its answer cannot run it unapproved. The session's message history still carries the framework's own "auto-approved" entry for a refused call, and the console transcript draws it as approved; the approval inbox and the audit log never do.
  What to do:
  - **If your handler or validator has a side effect (an audit row, a counter against a limit), make it idempotent: a call that is approved now reaches it twice.** A call your handler refuses is asked once; a call your validator rejects still reaches your handler twice.
  - **If a screen or a test used the approval request to learn that a tenant's policy or your handler refused a tool, read `authorizationDenied` on the tool's record (`GET /api/runs/{id}/tools`) and the tool's result instead.** A refused call no longer produces a request.

- **Your code can queue a workflow run, a resume and an answer without an HTTP request, and a run you start in process can name its own labels.** A recoverable workflow run (`Tracon:Workflows:ResumeInterruptedRuns`) existed only behind `Prefer: respond-async`: a host that started one from a domain event had to call its own loopback endpoint or write a job handler that lost the queued row and the recovery chain. `IWorkflowRunQueue` writes the `Queued` row and the job under one id, from the ambient tenant, and the endpoints now call it, so a run queued from code and one queued over HTTP are the same row, the same job and the same recovery. `WorkflowEnqueueRunRequest.RunId` makes the call idempotent, `Labels` and `UserId` name the domain record the run is made for (a set over the limits is refused, never trimmed), `MaxDuration` sets the job's time limit, and `RejectIfSessionActive` refuses a session that already has a `Queued`, `Running` or `AwaitingInput` run (a waiting run whose requests are all answered does not count) with `TraconWorkflowSessionBusyException`. `RunAdmission.CheckContinuationAsync(sourceRunId)` asks your `IRunAuthorizationHandler` the question the resume and respond endpoints ask, with the source run's identifier, which `CheckAsync` cannot carry. The check is soft: two calls that read at the same moment both pass. Any other refusal is a `TraconWorkflowQueueException` whose `Reason` is the kind the HTTP status says, thrown before anything is written. `WorkflowRunRequest.Labels` does the same for a run you stream in process: it wins over the ambient labels. A resume or an answer takes the caller's labels and, when the caller has none, the labels of the run it continues; before, a resumed run of a caller with no attribution carried no labels.
  What to do:
  - **If you start workflows from your own code with a loopback `POST`, or with a job handler around `IJobStore.EnqueueAsync`, inject `IWorkflowRunQueue` and call `EnqueueRunAsync`, `EnqueueResumeAsync` or `EnqueueRespondAsync`.** The queue asks no authorization, session ownership or quota rule, because the HTTP endpoints ask them before they call it: a host that queues a run for a user calls `RunAdmission.CheckAsync` first, and a host that resumes or answers a run calls `RunAdmission.CheckContinuationAsync(sourceRunId)`, which hands your `IRunAuthorizationHandler` the source run as the resume and respond endpoints do. Name a `RunId` derived from your domain record so a redelivered event queues nothing twice.
  - **If you need two runs never to share a session, serialize your own calls.** `RejectIfSessionActive` stops the ordinary double event, not a race.
  - **If a resumed or answered run must not carry the labels of the run it continues, give the call an `AmbientRunAttributionScope` with the labels it should carry.**

- **The run list takes several statuses and several label conditions, and a store answers "the newest run of each label value" in one query.** An application that keeps its own records and links a run to a record by a label could ask for one status and one label at a time, so it sent one query for each record and status, or pulled the whole history and grouped it itself. `RunQuery.Statuses` matches a run with any of the listed statuses, and `RunQuery.Labels` is a list of `RunLabelFilter` (a key, and the values it may have: `key IN (values)`) combined with AND. `GET /api/runs` takes a repeated `status` and a repeated `label`: the same key again adds an alternative value, a different key is an extra condition, and a request over a limit (8 keys, 100 values for a key, a key of 64 characters, a value of 256) is a `400` that names the limit. The new `IRunStore.ListLatestByLabelAsync(LatestRunQuery)` returns the newest run of each value of one label key and applies the status filter to that run, so a record whose failure was followed by a completed run is not listed as failed. On PostgreSQL the label conditions read the existing GIN index on `runs.labels` (measured with `EXPLAIN`); SQL Server and SQLite keep no label index. A label filter on SQL Server now compares exactly: it used to match `Payments` for `payments` and `payments ` for `payments`, and the other three stores never did. A comma in an enum query parameter is now a `400` on every endpoint: `status=Failed,Completed` was read as the two members OR-ed together and answered `200` with the runs of a third status; repeat the parameter instead. The contract suite gained `RunStoreContract.Label_keys_that_differ_only_in_a_trailing_space_are_two_keys`, `RunStoreContract.Label_values_that_differ_only_in_unicode_normalization_are_two_values`, `RunStoreContract.ListLatestByLabelAsync_applies_the_status_to_the_newest_run_and_not_before_the_grouping`, `RunStoreContract.ListLatestByLabelAsync_breaks_a_tie_on_the_start_time_with_the_larger_run_id`, `RunStoreContract.ListLatestByLabelAsync_breaks_a_tie_with_the_identifier_in_its_text_order_in_every_store`, `RunStoreContract.ListLatestByLabelAsync_counts_root_runs_unless_asked_for_every_run`, `RunStoreContract.ListLatestByLabelAsync_keeps_values_that_differ_only_in_a_trailing_space_in_two_groups`, `RunStoreContract.ListLatestByLabelAsync_narrows_by_values_agent_kind_and_user_before_it_chooses_the_newest_run`, `RunStoreContract.ListLatestByLabelAsync_never_returns_the_runs_of_another_tenant`, `RunStoreContract.ListLatestByLabelAsync_pages_the_values_without_repeating_or_skipping_one`, `RunStoreContract.ListLatestByLabelAsync_reads_the_value_of_the_exact_key_when_a_run_carries_two_keys_that_differ_in_a_trailing_space`, `RunStoreContract.ListLatestByLabelAsync_returns_the_newest_run_of_each_value`, `RunStoreContract.ListLatestByLabelAsync_treats_characters_of_the_key_and_values_as_text`, `RunStoreContract.ListLatestByLabelAsync_treats_values_that_differ_in_letter_case_as_two_values`, `RunStoreContract.Query_combines_label_filters_with_and`, `RunStoreContract.Query_combines_statuses_and_label_values_in_one_call`, `RunStoreContract.Query_filters_by_a_list_of_values_of_one_label_key`, `RunStoreContract.Query_filters_by_several_statuses`, `RunStoreContract.Query_label_filters_are_read_with_the_same_paging_as_every_other_filter`, `RunStoreContract.Query_label_filters_never_return_the_runs_of_another_tenant`, `RunStoreContract.Query_label_filters_treat_characters_of_a_key_or_value_as_text`, `RunStoreContract.Query_label_values_are_compared_exactly` and `RunStoreContract.Query_with_an_empty_status_list_applies_no_status_filter_and_a_repeated_status_counts_once`.
  This breaks code that compiles against the old shape:
  - **`RunQuery.Status`, `RunQuery.LabelKey` and `RunQuery.LabelValue` are removed.** Write `Statuses = [RunStatus.Failed]` for `Status = RunStatus.Failed`, and `Labels = [new RunLabelFilter { Key = "team", Values = ["payments"] }]` for `LabelKey = "team", LabelValue = "payments"` (a filter with no `Values` is the key alone). `RunStatisticsQuery.LabelKey` and `LabelValue` are unchanged.
  - **`IRunStore` has a new member, `ListLatestByLabelAsync`, with no default implementation.** If you wrote an `IRunStore`, add it and run the new `RunStoreContract` cases against it: the order is "narrow by the filters, keep the newest run of each value (the larger run id, compared as text, wins a tie), then apply `LatestStatuses` to that run". The default would page the whole history and group it in memory, which is the cost the member removes, so a store without it does not compile.
  - **The generated clients change the type of two parameters.** `TraconApiClient.TraconListRunsAsync` takes `IEnumerable<RunStatus>? status` and `IEnumerable<string>? label`, and `@tracon/client` types `status` and `label` of `GET /api/runs` as arrays.
  What to do:
  - **If you query runs by a label and a status, replace the old fields and send one query with all the values.**
  - **If you call the run list over HTTP with one `status` or one `label`, nothing changes.**

- **A job whose handler had not begun keeps its only attempt across a host stop, a handler that finishes while the host stops completes its job, and `Drain` waits for your jobs.** A job limited to one attempt that a deploy cut off waited for its lease, and the next host failed it with `tracon.job.attempts-exhausted` without running the handler. A handler that returned while the host was stopping lost its completion and ran again. `Drain` waited only for runs, so a handler doing its own work was stopped under. A handler can now throw `JobInterruptedException` when the host stops before it began: the job returns to the queue and the attempt is given back through the new `IJobStore.ReleaseInterruptedAsync`. A job that returns normally while the host stops is `Completed`, and `Drain` waits for running jobs while their tokens are live. The worker never gives an attempt back on its own, and a lease that runs out still counts as an attempt. The contract suite gained `JobStoreContract.A_closed_job_is_changed_by_no_interrupted_release`, `JobStoreContract.A_job_released_after_an_interruption_keeps_its_place_in_the_queue`, `JobStoreContract.ReleaseInterruptedAsync_gives_the_attempt_back_once`, `JobStoreContract.ReleaseInterruptedAsync_is_fenced_by_the_lease_like_every_write_of_a_holder`, `JobStoreContract.ReleaseInterruptedAsync_keeps_the_last_error_and_gives_back_only_the_attempt_it_ends` and `JobStoreContract.ReleaseInterruptedAsync_returns_to_pending_and_gives_the_attempt_back`.
  What to do:
  - **If you wrote an `IJobStore`, add `ReleaseInterruptedAsync`; this does not compile until you do.** It sets the job `Pending`, clears the lease and lowers `attempt` by one (not below zero), fenced by owner and attempt like `ReleaseForRetryAsync`, and leaves `scheduled_for` and the error as they are. Run the new `JobStoreContract` cases against it. No migration is needed.
  - **If a handler limited to one attempt can be cut off before it pays or writes, throw `JobInterruptedException` when its token is already cancelled at the start.**
  - **If you use `Drain`, raise `Drain.Timeout` (and the host's `ShutdownTimeout`) to cover your longest job.**
  - **If a handler catches `OperationCanceledException` and returns, change it to rethrow, or to throw `JobInterruptedException` when it had not begun.** A handler that returns normally while the host stops is now written `Completed`; before, that write was lost and the job ran again, so swallowing the cancellation was accidentally safe. A stop that lands between the lease and the handler call is not covered: that attempt is kept.

- **Your job handler can fail its job for good, and you can stop one tenant's burst from filling every worker slot.** Whatever a handler threw counted as a failed attempt, so a rule of your own that cannot change (the order does not exist, the input is malformed) ran `MaxAttempts` times and paid for the work in front of the check each time. `JobPermanentFailureException` takes a stable code: the job fails on that attempt, its `errorMessage` is the code and a log reference only, and your free text and inner exception go to the log. `Tracon:Scheduling:TenantCaps` sets the most jobs of a set of handler keys one tenant may hold leased at once, so another tenant's job does not wait behind the burst. The ceiling is soft and off by default.
  What to do:
  - **If a handler retries on a rule that cannot change, throw `JobPermanentFailureException("your.code", reason)` there.** Do not wrap every exception in it: one thrown after the attempt reached its time limit does not override the time limit, and the attempt is retried while attempts remain.
  - **If one tenant's burst delays the others in a lane, add an entry to `Tracon:Scheduling:TenantCaps` with your handler keys and a `MaxLeasedPerTenant`.** Every key must belong to a registered handler.

- **A speech, transcription or image model with no price is now named at startup and in the diagnostics report, and a price key Tracon does not read is warned about.** The report listed only catalog models, and a voice or image model is never in a catalog, so a host could record every voice session without a cost and see nothing. `GET /api/diagnostics` now lists the configured speech, transcription and image models that no rate covers under `pricing.unpricedMediaModels`, a second startup warning names them, and a speech, transcription, live voice or image call that finds no price for its model writes one warning for that model. A `CacheRead` or `CachedInputCostPerMillionTokens` under a model of `Tracon:Pricing` was ignored and its tokens priced at the plain input rate; one startup warning now names each unread key and the key it likely meant. The warning text named `Tracon:Pricing:Providers`, which nothing reads; it now names `Tracon:Pricing:{provider}:{model}:Input` and `:Output`. A model that only a saved definition names is still not in the report (a tenant's definitions are not scanned); its first priced run writes one warning.
  What to do:
  - **If a startup warning lists your voice or image model, add its rate under `Tracon:Pricing:Voice` (`PerMillionCharacters`, `PerMinute`) or `Tracon:Pricing:Images` (`PerImage`, `OutputCostPerMillionTokens`).**
  - **If a warning names an unread key under a model, rename it to `CachedInput`, `CacheWrite` or `CacheWriteLong`.**

- **An image call can now ask for its own quality, and a billed image call can be sent fewer times than chat.** `TraconImageRequest.ProviderSettings` lays a call's `openai.quality` or `azure-openai.quality` over the registered one for that call only, and an unsupported key or a value of the wrong type is refused before anything is sent. `Tracon:Images:Providers:{name}:MaxRetries` (`0` to `10`) caps how often the shared OpenAI client sends one failing image call again; chat calls on the same client keep their count, and on Azure OpenAI too. The `generate_image` tool and the operator endpoint take neither setting. A flat `PerImage` rate is one price for every quality: price a token-billed image model by tokens if you vary quality per call.
  What to do:
  - **If images are billed per call and your chat retries are high, set `Tracon:Images:Providers:openai:MaxRetries` (or `azure-openai`).**
  - **Do not set `MaxRetries` on `google` or a custom image provider: the host now refuses to start with it.**

- **A voice agent that says goodbye before it calls `end_conversation` now ends the conversation at once, with no extra model request.** The tool used to leave the function-invocation loop running, so the model was called a second time after its goodbye had already been spoken, which cost the caller a few seconds at the end of every conversation. The tool now stops the loop when the answer that carried its call already holds words. A call made before any words still gets its goodbye from the next request, and a call with other calls behind it does not stop them. The tool description and the voice conversation lifecycle guide now ask for the goodbye first and the call after it.
  What to do:
  - **If your agent's instructions say "call end_conversation and say goodbye", change them to say the goodbye first and call the tool after it.** The other order still works, with the extra request.

- **Speech synthesis can now repeat a failed request, and the billed count says what it is.** `VoiceOptions.MaxRetries` (`Tracon:Voice:MaxRetries`, 0 to 10, off by default) makes the built-in ElevenLabs client send a speech or dialogue request again after a `429`, a `5xx` or a dropped connection. It waits the provider's `Retry-After` (at most 60 seconds) or 0.8 seconds doubled for every repeat, keeps its place among `MaxConcurrentRequests`, and is recorded as one usage item. Other `4xx`, the client's own timeout, streaming and transcription are never repeated. `SpeechAudio.CharactersBilled` is now documented as the provider's per-request value in its own unit, and the new `SpeechAudio.CharactersSent` is the count of characters Tracon sent. A named synthesizer that has no key now fails with a message that names the empty configuration key, and `ITraconStepRunner` documents that an ended parent run accepts a step.
  What to do:
  - **A repeat can be billed twice and Tracon has not measured whether ElevenLabs bills a failed request, so set `MaxRetries` on a batch's `AddElevenLabsSynthesizer("batch", ...)` rather than on the default synthesizer used by live conversations.**

- **A Gemini error now carries its HTTP status, Gemini's thinking tokens count as output, and `google.thinking.level` sets the depth of thinking.** A Gemini error with a JSON body reached your code with no status, so a `503` was not transient, a model fallback chain did not move on, and a `400` counted against the circuit of a shared key; `ProviderInvocationException.StatusCode`, `IsTransient` and `ProviderErrorCode` (the status name, for example `UNAVAILABLE`) are now set for chat and image generation. Gemini reports the answer and the thinking as two separate counts and bills both at the output price; a run now records `outputTokens` as their sum and `reasoningTokens` as the thinking part, so the output cost is no longer under-reported (a call with 26 answer tokens and 319 thinking tokens was priced as 26). `google.thinking.level` (`minimal`, `low`, `medium`, `high`) joins `google.thinking.budgetTokens`; setting both is an error, and either one wins over `ModelBinding.ReasoningEffort`, which Gemini maps to a thinking level (`Low`, `Medium`, `High`; `ExtraHigh` is `High`; `None` is a budget of zero).
  What to do:
  - **If you add Gemini thinking tokens to `outputTokens` yourself, stop: the run already does.**
  - **If you set both `google.thinking.budgetTokens` and `ModelBinding.ReasoningEffort`, know that the budget now wins and the effort is no longer sent.**

- **Your own code can run a step as a Tracon run, and draw images and voice speech with the spend measured.** A job that does not call a model (draw a cover, voice a script, render an episode) had no run: its cost was in no run, no quota counter and no run tree, and the only measured paths were the `generate_image` and `speak` tools inside a model run. `ITraconStepRunner.RunAsync` opens a run of the new kind `RunKind.Step` around a delegate (name, optional run id, optional parent run of the same tenant), closes it `Completed`, `Failed` or `Canceled` (`POST /api/runs/{id}/cancel` reaches the delegate's token), and writes the quota entry and the `run.completed` webhook like any root run. `IImageGenerationService` and `ISpeechSynthesisService` (single voice and dialogue) call the providers under the tenant's egress and credential rules (an image provider's failure is masked), and record what each call spent on the current run (a step, a workflow function node or a tool); outside a run the result still carries the measurement. An agent run started in a step joins its tree when you pass `TraconRunOptions.ParentRunId`. A step is not replayed, continued or sampled by online evaluation. Run statistics count it under its name; their `totalCost` stays token cost. No migration. The new [step runs guide](https://tracon.dev/guides/step-runs/) shows it. The contract suite gained `RunStoreContract.A_step_run_keeps_its_kind_and_its_non_token_cost_in_the_tree`.
  A run store never gives a row to another tenant: `IRunStore.StartRunAsync` with a `RunId` that a run of another tenant holds writes nothing, leaves that run as it was and throws a `TraconException`. The start is an upsert and used to overwrite the row's tenant, so a host that took a step's `RunId` (or a `TraconRunOptions.RunId`) from a client could take another tenant's run over. The four built-in stores do it; the contract suite gained `RunStoreContract.StartRunAsync_refuses_an_id_another_tenant_holds_and_leaves_that_row_as_it_was`. A step that is refused this way runs without a record, and the refusal is logged.
  What to do:
  - **If you read `RunKind` in a `switch` or filter on it, handle `Step`.**
  - **If you record the cost of media you generate yourself in a ledger of your own, you can move it to a step run.** A keyed `IImageGenerator` you call directly still records nothing and skips the tenant checks.
  - **If you wrote an `IRunStore`, run the new contract case.** Your start must leave a row of another tenant as it is and throw.
  - **Make a `RunId` in your own code, never from a client's request.**

- **A speech call that fails now throws `ProviderInvocationException`, provider failures carry the provider's error code, and a second ElevenLabs client can have a concurrency pool of its own.** An ElevenLabs HTTP failure was a plain exception with the status in its text, so a caller could not tell a retry that helps from one that cannot. Every failed call of the built-in client, a refused connection, a broken stream and a timeout included, is a `ProviderInvocationException` (`Provider`, `StatusCode`, `IsTransient`), and the new `ProviderInvocationException.ProviderErrorCode` carries the machine-readable code the provider put in its answer (`voice_not_found`, an OpenAI error code) when there is one; the provider's sentence is not carried. A workflow node that retries now treats a speech `4xx` other than `408` and `429` as final, and the run's error type is `upstream_error`. `AddElevenLabsSynthesizer(name, configure)` registers a second built-in client with its own copy of the voice options, so a batch job's concurrency limit does not queue behind the live conversation's.
  What to do:
  - **If you matched the text or type of a speech exception, catch `ProviderInvocationException` and read `StatusCode` and `ProviderErrorCode`.**
  - **If your batch narration and your live voice share one ElevenLabs account, consider registering the batch one with its own name.**

- **Each image provider keeps its own model and settings, and a request can choose which draws.** With two `Use*Images` calls, both wrote to one `TraconImageOptions`: the provider was the first call's and the model the last call's, so OpenAI was sent Gemini's model name and the cost was looked up under it; and the OpenAI generator ignored the model of the request. `Use{OpenAI,AzureOpenAI,Google}Images` now configure their own provider (`TraconImageProviderOptions`: `Model`, `ProviderSettings`, the key `openai.quality` or `azure-openai.quality`), `ConfigureImages` sets the shared options (`Enabled`, `Provider`, `MaxImagesPerRequest`, `Timeout`), the configuration key is `Tracon:Images:Providers:{name}:Model`, and with two providers registered the host must name the default or startup fails. `POST /api/images/generate` takes optional `provider` and `model`, and its usage names both. The `configure` callback of `OpenAIImageBuilderExtensions.UseOpenAIImages`, `GoogleImageBuilderExtensions.UseGoogleImages` and `AzureOpenAIImageBuilderExtensions.UseAzureOpenAIImages` now takes a `TraconImageProviderOptions` instead of a `TraconImageOptions`; code that calls them must be recompiled, and a callback that sets a member only `TraconImageOptions` has no longer compiles.
  What to do:
  - **Move `TraconImageOptions.Model` (`Tracon:Images:Model`) to the provider: `Use...Images(provider => provider.Model = ...)` or `Tracon:Images:Providers:{name}:Model`.**
  - **Change a `Use*Images(options => ...)` callback that set `Enabled` or the limits to `ConfigureImages`.**
  - **If you register more than one image provider, set `Tracon:Images:Provider`.**

- **A voice connection can have its own idle limit, and what the agent says before a tool call is heard before the tool runs.** One idle limit applied to every conversation, so a long interview and a quick question shared it; `VoiceConnectionSettings.IdleTimeout` sets a shorter one for a connection (above zero and no greater than the options' `IdleTimeout`). A sentence with no final punctuation before a tool call ("One moment while I check") waited in the speech splitter until the tool had finished and was joined to the next sentence; it is spoken before the tool runs.
  What to do:
  - **Nothing, unless your conversations differ in how long a person may think; then return `IdleTimeout` from `ResolveConnection`.**

- **The AG-UI endpoint can open a conversation with a sentence your server decides.** A greeting drawn by the front end was in no history, so the model never read it. With `TraconAGUIOptions.ResolveGreeting` set, a request with a thread id and no new input runs nothing: your resolver's text is streamed as an assistant message and written to the thread's history, once, after the access, authorization, session and quota gates. A resolver that throws answers `500` with the error type `greeting_resolution_failed`. Without a resolver an empty request is the `400` it always was.
  What to do:
  - **If your front end draws a greeting of its own, move it to `ResolveGreeting` so the agent and your evaluations read it.**

- **A run authorization handler learns which surface asks.** A handler that must treat an embedded call, an AG-UI turn and an inbound trigger differently could not tell them apart. `RunAuthorizationRequest.Channel` (`RunChannel`: `Embedded`, `HttpApi`, `AGUI`, `Voice`, `OpenAIChatCompletions`, `OpenAIResponses`, `A2A`, `Mcp`, `Trigger`) names it. The property is `required`.
  What to do:
  - **If your code builds a `RunAuthorizationRequest` (a test of your handler does), set `Channel`.**

- **A host's own bearer token is accepted when your authentication identified the caller.** A host whose users sign in with a JWT could not call Tracon's endpoints, AG-UI included: Tracon read the `Authorization` header as its own token or API key and answered `401`. A bearer value that is neither the static token nor starts with `ap_` is now treated as the host's when your authentication identified the caller, and your policies, role policies, run gate and tenant checks decide the request. An anonymous caller with an unknown value, an `ap_` value that is not a valid key (whatever the letter case of the `Bearer` scheme name), and a request without the required `AuthToken` are refused as before. The MCP server and the A2A routes published beyond loopback still ask for an API key of the `external:invoke` scope.
  What to do:
  - **If you removed your own `Authorization` header before calling Tracon, or ran a second proxy route for it, you can stop.**
  - **If you relied on a signed-in caller being refused for sending an unknown bearer value, check your authorization policy: it now decides.**

- **A host's own sign-in can authenticate the voice socket from a browser, and `@tracon/client` can offer its token: `subProtocols`.** A browser cannot set an `Authorization` header on a WebSocket handshake, Tracon reads only its own `tracon.token.` subprotocol (and refuses a value that is not its credential), and its address must not hold a token, so a host with its own JWT put it in the query string, where the proxy's log keeps it. The host's token can travel in a second subprotocol with a prefix of the host's choosing: Tracon ignores every offer but its own, selects `tracon.voice.v1` and never echoes the rest, and the host's authentication reads its value from the `Sec-WebSocket-Protocol` header. Nothing changes on the server; it was not documented or proved until now. `createVoiceConversation` takes `subProtocols` (a list or a function), refuses a value the header cannot carry, the protocol itself and the prefix of Tracon's own token with a `TypeError`, and the voice guide shows the host side.
  What to do:
  - **If your host puts a token in the query string of the voice socket, move it to a subprotocol of your own and read it from the header in your authentication.**
  - **Do not carry your token under `tracon.token.`.** Tracon checks that prefix against its own credentials and answers `401` to anything else.

- **A voice conversation asks whether a run may start, when it starts and before every turn.** The handshake asks `IRunAuthorizationHandler` about the session (`SessionAccess.Voice`) before the agent is known, because the `start` frame names the agent after the socket is open, and nothing asked about the agent afterwards: a caller who could open a conversation could name any agent in it and run it, and the tenant's quota never applied to a voice turn, which was recorded and counted but never refused. The conversation now asks the three questions every other way to start a run asks, through `RunAdmission`: the handler's `AuthorizeRunAsync` with `RunAccess.Start`, the session's owner and the tenant's quota. They are asked when `start` arrives (before `ResolveConnection`) and before every turn, an opening prompt included, and before the audio of a turn reaches the transcription provider. A refused `start` ends the conversation with an `error` frame and the end reason `Error`; a refused turn answers `error` and then `done`, is not counted, and the conversation goes on.
  What to do:
  - **If you registered an `IRunAuthorizationHandler`, expect `AuthorizeRunAsync` calls with `RunAccess.Start` from voice conversations: one at the start and one for each turn.** It is the same question your HTTP run endpoints already answer, so a rule you wrote for them applies unchanged.
  - **If a tenant has a quota, expect a spent quota to refuse the next voice turn and a new conversation.** It never cuts a turn in progress.
  - **If your client shows the first `error` frame as fatal, show the `error` that precedes a `done` as the end of that turn only.** The conversation is still open.

- **A voice conversation that the agent, a limit or the host's stop ends is closed with a close frame and recorded with the right reason, and the host can set a time limit for each connection.** On a real server the loop that waits for the client's next frame was woken by cancelling its read, and cancelling a read aborts a WebSocket: the connection was reset, the client read an abrupt end where the documentation promised a normal closure with a description, and the record said `ServerShutdown` for the agent's end, the idle limit, the duration limit and a client that closed first. The in-process test server's socket does not behave so, which is why no test saw it. The read now stays pending and is never cancelled, the end reason is decided once by the first cause, `ServerShutdown` is written only when the host is stopping (an open conversation is closed then, with its turn cut off), and a client that does not answer the close frame is dropped after five seconds so that it cannot hold a connection slot. `VoiceConnectionSettings.MaxDuration` sets a shorter limit for one connection: when it passes, the turn in progress is cut off, the server sends `ended` with `"reason": "duration"` and closes, and the record ends with `DurationLimit`.
  What to do:
  - **If you read `endReason`, expect `Agent`, `IdleTimeout`, `DurationLimit` and `Client` where you saw `ServerShutdown`.** `ServerShutdown` now means the host was stopping.
  - **If your client reconnects after every close, do not reconnect after an `ended` frame, whatever its `reason`.** A close with no `ended` before it is still yours to reconnect after.
  - **If your client stops reading before the close arrives, keep reading until it does.** The server waits five seconds for the answer to its close frame and then drops the connection.
  - **If your conversations differ in length, return `MaxDuration` from `ResolveConnection`.** It must be above zero and no greater than `MaxConnectionDuration`; anything else ends the connection with an `error` frame.

- **The voice conversation protocol is published, pinned and has a TypeScript client.** A client for `UseVoiceConversation()` had to be written from the running host's route list and from XML text, because the frames were internal types and the socket was in no description of the API. The protocol now has a reference page ([Voice conversation protocol](https://tracon.dev/reference/voice-conversation-protocol/): the handshake and what each refusal means, every frame and field, the audio formats, the opening and the ending, the close descriptions and the limits) and a JSON Schema of the frames (`https://tracon.dev/schemas/voice-conversation-frames.schema.json`). Two tests keep them honest: the frame names, the frame fields and the handshake values are pinned to `docs/contracts/voice-frames.txt` in the repository, so removing or renaming one is a breaking change that a release note names while a new one is not, and a real socket conversation is checked frame by frame against the schema. The socket is not added to the OpenAPI document: a generated client would take an upgrade request for an HTTP operation. `@tracon/client` gained `createVoiceConversation`: typed frames, the token in a subprotocol and never in the address, and the rules enforced (no audio, `commit` or `cancel` before `ready` or after the conversation ended). The `attachmentId` of a conversation turn is on its `done` frame; the text of the protocol comment named `audioEnd`.
  What to do:
  - **If you wrote a client for the socket, read the reference page and check it against the schema.** A frame or a field you do not know is ignored by design; the protocol adds them without a new subprotocol.

- **A voice conversation can be decided on the server, can open and can end by itself, and its record is priced.** The browser chose the voice (`voiceId` of its `start` frame) and the agent could not receive any parameter value on a voice connection, so a multi-tenant host could not keep a voice or a lesson's text out of the browser's hands. `VoiceConversationOptions.ResolveConnection` is called once for each connection, after the access checks and the agent's existence, and what it returns is the only thing that reaches the conversation: `VoiceId`, the agent's `Parameters` (a tool reads them as `ParameterValueSource.Host`), and how the conversation opens, either `Greeting` (a fixed text, spoken right after `ready`, no run) or `OpeningPrompt` (the agent answers first, an ordinary run). An opening happens only when the session has no history yet. The built-in tool `end_conversation`, named in an agent's `ToolNames`, ends the conversation after the answer is spoken: the server sends `done`, then the new `ended` frame (`"reason": "agent"`) and closes the socket, and the record's end reason is the new `VoiceSessionEndReason.Agent` (7). `VoiceSessionRecord.Provider`, `Model` and `Cost` were documented for a conversation Tracon runs itself and never written; they now are (`Cost` is the priced synthesized characters and transcribed duration, `null` and never zero when a direction has no price). Without a resolver nothing changes. The contract suite for `IVoiceSessionStore` gained two cases: `VoiceSessionStoreContract.The_agent_end_reason_round_trips` and `VoiceSessionStoreContract.A_conversation_record_with_priced_characters_and_duration_round_trips`.
  What to do:
  - **If a browser you do not control opens voice conversations, set `ResolveConnection`.** Until you do, it can ask for any voice your provider account holds.
  - **If you read `VoiceSessionEndReason` in a `switch`, handle `Agent`.** A client that reads the socket ignores a frame it does not know, so `ended` needs no change; it is how a client learns not to reconnect.
  - **If you wrote an `IVoiceSessionStore`, run the two new cases.** They only need the store to keep the end reason number 7 and both cost addends.

- **`POST /v1/chat/completions` can drop the generation tuning fields instead of refusing them, and a refused fan-out job names what to fix.** A voice platform that uses your agent as its language model (ElevenLabs does) sends `temperature` and `max_tokens` with every request and cannot be told to stop, so every request answered `400`. `TraconEndpointOptions.IgnoreChatCompletionsTuningSettings` (off by default) drops `temperature`, `top_p`, `max_tokens`, `max_completion_tokens`, `frequency_penalty`, `presence_penalty`, `seed` and `logit_bias`; every other setting (`tools`, `response_format`, `stop`, `n`, and the rest) is still refused. The names of the dropped fields, never their values, are logged at Debug. The guide also says what it never did: a `system` or `developer` message of the request does not replace the agent's own instructions, and where the instructions sit among the messages depends on the provider adapter (the Anthropic adapter puts the request's leading `system` messages first). A `tracon.retention.fanout` job that a schedule of another tenant than the default one fires is refused every time it fires; the line it already wrote at Error now names the default tenant and `Tracon:DefaultTenantId`.
  What to do:
  - **If a platform sends tuning fields to Chat Completions, set `IgnoreChatCompletionsTuningSettings = true` in `MapTracon`.** A platform that also sends its own `tools` still gets `400`; turn those off on the platform.
  - **If a `tracon.retention.fanout` job fails with `tracon.job.host-only-handler-refused`, save the schedule in the default tenant, or set `Tracon:DefaultTenantId` to the tenant that owns the installation.**

- **A name that was saved and deleted continues its numbering, and the import's dry run now says so.** `AgentDefinition.Version` and `POST /api/agents` said a recreated name starts again at version 1. The stores did not: every one of them keeps the highest number a name ever had, so an agent that held versions 1 to 3 comes back as 4. The text was wrong and is corrected. The part that was wrong in code was the import's dry run: a definition that does not exist in the target was reported at `targetVersion` 1, while the write gave it the next number, so the pins that pointed at it were translated to the wrong version in the report. `IAgentDefinitionStore.PeekNextVersionAsync` and `IWorkflowDefinitionStore.PeekNextVersionAsync` read the number the next save would get, without saving or moving anything; the dry run reports it. Both are default interface members that answer "unknown", so a store written before them keeps compiling; the dry run then leaves `targetVersion` empty and adds the warning `import_target_version_unknown`. The contract suites gained four cases: `AgentDefinitionStoreContract.PeekNextVersionAsync_names_the_version_the_next_save_gets_and_moves_nothing`, `AgentDefinitionStoreContract.PeekNextVersionAsync_after_a_delete_continues_the_numbering_like_the_save_does`, `WorkflowDefinitionStoreContract.PeekNextVersionAsync_names_the_version_the_next_save_gets_and_moves_nothing` and `WorkflowDefinitionStoreContract.PeekNextVersionAsync_after_a_delete_continues_the_numbering_like_the_save_does`. Two more cases read the number in the tenant the call is made in: `AgentDefinitionStoreContract.PeekNextVersionAsync_reads_the_numbering_of_the_tenant_it_is_asked_in` and `WorkflowDefinitionStoreContract.PeekNextVersionAsync_reads_the_tenant_under_its_canonical_spelling`.
  What to do:
  - **If you wrote an `IAgentDefinitionStore` or an `IWorkflowDefinitionStore`, implement `PeekNextVersionAsync`.** Without it the contract suite fails the four new cases and a dry run cannot name a new definition's version.

- **A refused save says why by code: the `400` of the agent, skill, MCP server and workflow saves carries `code`, `path` and `messages`.** The title and the detail are prose, and the stable code of the rule that refused (`agent_definition_invalid`, `workflow_definition_invalid`, `mcp_server_invalid`) lived only in `POST /api/agents/validate` and in an import report. The save problem now carries the rule's `code`, the `path` of the field when one is known, and `messages`, one entry for each finding with its own `code`, the same codes an import report and `POST /api/agents/validate` use. A client that reads the report of an import reads the answer of a save the same way. Nothing else in the problem changed. The descriptions of the export and import endpoints now name all three roles (export `Reader`, import as a dry run `Operator`, import that writes `Admin`) and say that an import's `400` has two bodies: the report of `dryRun=false` on a refused file, and a problem document for anything else.
  What to do:
  - **If you matched the text of a refusal, match `code` or `messages[].code` instead.**

- **The scheduling and approval settings state their defaults, and the job worker logs one line when it starts.** A process that connects to a shared SQL database without a `Tracon:Scheduling` section joined that database's job queue, because the worker is on by default, and no text said so. The XML documentation of every `TraconSchedulingOptions` and `TraconApprovalOptions` setting now names its default, `AddTracon` and the SQL `Use*` calls say which loops run by default and that the queue is shared, and the worker logs `The job worker runs in this process` with its lanes, concurrency and poll interval. Nothing about what runs changed. A test (`OptionDefaultsDocumentedTests`) keeps a scalar setting that starts with a value from being added without its default.
  What to do:
  - **If a process must not lease jobs from a shared database, set `Tracon:Scheduling:RunWorker` to `false` in it.**

- **A retention job cleans one tenant, and `tracon.retention.fanout` queues one for every tenant.** A host whose job ran in the default tenant read `IRetentionStore` and the PostgreSQL reference as "the `*` policy sweeps every tenant", and it does not: the job reads the policy of the tenant it was queued for and deletes that tenant's rows, so another tenant's old rows stayed and the job ended green. That is the behavior, and the text was wrong: `*` as a policy tenant is the default each tenant without a policy of its own is given, and `*` as a target means every target. The text now says so, and so do the production warning and the production-profile remedy. Nothing about what a run deletes changed. What was missing is one place to schedule every tenant, and it is `JobHandlerKeys.RetentionFanOut` (`tracon.retention.fanout`): saved once in the default tenant, it asks `IRetentionTenantSource` which tenants exist and queues one `tracon.retention` job for each, in that tenant's name, so each tenant keeps its own policy. A tenant whose job is still waiting or running is skipped. The built-in source names the default tenant, the registered tenants and the tenants that own a policy (`IRetentionPolicyStore.ListPolicyTenantsAsync`, a default interface member that lists none on a store written before it); a tenant that is in none of those is not swept, and a host closes that by registering its own source before `AddTracon()`. The key reaches every tenant's retention, so it runs only in the default tenant: it is not in the default list of keys `PUT /api/schedules/{name}` accepts (a host names it in `Scheduling:HttpSchedulableHandlerKeys`), that endpoint accepts it only from the default tenant, and a job of any other tenant fails with `tracon.job.host-only-handler-refused` and is not tried again. Tracon registers no schedule for it. The contract suite for `IRetentionPolicyStore` gained three cases: `RetentionPolicyStoreContract.The_tenants_that_own_a_policy_are_listed_once_each_and_the_default_is_not_a_tenant`, `RetentionPolicyStoreContract.A_tenant_whose_last_policy_was_deleted_is_no_longer_listed` and `RetentionPolicyStoreContract.No_policy_lists_no_tenant`.
  What to do:
  - **If you run more than one tenant and enabled retention, save one schedule for `tracon.retention.fanout` in the default tenant** (`"targetName": "*"`, a cron such as `0 3 * * *`), and register an `IRetentionTenantSource` if your tenants are not registered with Tracon.
  - **If you wrote an `IRetentionPolicyStore`, implement `ListPolicyTenantsAsync`.** Without it the contract suite fails its three new cases and the built-in source cannot name the tenants that only have a policy.
  - **If your list of schedulable keys is `[.. JobHandlerKeys.BuiltIn, ...]`, it now names the fan-out key too.** Only the default tenant can use it.

- **`IRetentionPreviewService` reads what a retention run would delete for the current tenant, and `RetentionPreview` is public.** The only way to ask was `GET /api/retention/preview`, so host code that wanted the same numbers called its own endpoint. The service takes no tenant: it reads the tenant of the request or job it runs in, so it cannot ask about another tenant's rows, and it deletes nothing. Deleting stays on the job queue. The endpoint answers from the same service, and its body did not change; the public type has the same members the endpoint's body always had.
  What to do:
  - **If you read the preview from code, take `IRetentionPreviewService` and open `AmbientTenantScope.Begin(tenant)` for each tenant you preview.**

- **A code-defined approval policy now holds every call of its tool, whether or not you set `RequiresApproval`.** The policy (`AddToolApprovalPolicy`) was handed to the framework's automatic approval rules, and those rules are asked only about a call that is already waiting for approval. A tool registered without the flag never waited, so a policy that said `Required` for it changed nothing and the body ran, although the documentation said the policy "runs at every call". A tool whose name has a policy is now wrapped for approval: `Required` makes the call wait, `NotRequired` and `Undecided` let it run without a person. Every call of such a tool goes through the approval step, so it costs one more round of the model loop. The tool is reported as asking for approval (`requiresApproval` in `GET /api/tools`), so an agent that carries it can no longer be exposed over MCP or A2A, and a live replay of its runs is refused, as for a flagged tool. The host stops at start-up for a policy named for a hosted tool, which runs on the provider's side and holds no call back; a name that no tool in code carries is allowed, and the start-up log says so.
  What to do:
  - **If an agent you expose over MCP or A2A carries a tool that has a policy, expect the host to refuse to expose it.** The caller cannot answer an approval. Remove the agent from the allow list, or take the tool off the agent.
  - **If you set `RequiresApproval` on a tool only so that its policy would hold it, you can remove the flag.** The policy holds it on its own.
  - **If you registered a policy for a hosted tool, remove it.** It never held a call back.

- **A client call that Tracon held back is recorded: `tracon.client_call_withheld`.** When a model answer asks for a server tool and a client-side tool together, the server tool runs and the client call is held back (the entry above). Nothing said so, so a run that ended without the client call could not be told from a run in which the model never asked for it. Each held call is now a `Custom` event of the run with `toolCallId` and `toolName` (never the arguments), and the AG-UI endpoint sends it to the front end as a `CUSTOM` event after `RUN_STARTED` and before `RUN_FINISHED`. When the server tool waits for approval, the run ends at the approval and the held call does not run in that turn; after the approval the model may ask for it again, or not at all. That is the behavior now written down, and the event is its trace. `RunEventCustomTypes.ClientCallWithheld` is the new constant.
  What to do:
  - **If your front end must run a client call after an approval, say so in the agent's instructions** ("ask for the approval first, then open the page"), because the model decides whether to ask again.

- **`MapTraconAGUI` can be mapped under a second pattern, and mapping one pattern twice fails where it is mapped.** Every mapping carried the endpoint name `TraconAGUIRun`, and ASP.NET Core accepts a name once in the application, so a second mapping broke every endpoint of the host at the first request that needed the name and the host started without a word. The name now follows the pattern (the default pattern keeps `TraconAGUIRun`). The same pattern mapped twice, with or without a trailing slash or capitals, throws an `InvalidOperationException` that names it. The mappings share one rate-limit window for the AG-UI group, so a second pattern does not double a client's budget. `MapTraconA2A` had the same flaw with `TraconA2A_{agent}` and is fixed the same way.
  What to do:
  - **If you map the endpoint more than once, give each mapping its own pattern.**

- **A tool can read the parameter values its run was bound with, and who supplied them: `AgentRunScope.Parameters` and `ParameterSource`.** A run that needed a tool to know what it was started for, such as the document a chat is about, had to write that into the thread's identity, which carries a contract inside an identifier and which the browser chooses. `TraconRunContext.Current.Parameters` is the final set of the root run (the supplied values with the defaults applied, the same the run records), and `ParameterSource` is `ParameterValueSource.Client` (the browser's text, which carries no authority), `Caller` (your embedding code's `AgentResolveOptions.Parameters`) or `Host` (the code that decided them on the server). A sub-agent receives none. A run that repeats the values of an earlier request (a queued run, a resume from the approval inbox, a replay) reads them as `Client`: the source is not stored with them.
  What to do:
  - **If a tool decides by a run parameter, read `ParameterSource` with it and decide only by `Caller` or `Host` values.**

- **The host decides an AG-UI run's parameters on the server: `TraconAGUIOptions.ResolveParameters`.** The only way to give an agent values from AG-UI was to accept the browser's `forwardedProps.parameters`, whose values become part of the instructions. The resolver is host code that receives the agent, the thread, the caller and what the front end sent (`AGUIParameterRequest`, untrusted) and returns the values; only what it returns reaches the run, and the run reads them as `Host`. It replaces `AcceptForwardedParameters`, runs after the run gates, and fails closed: a resolver that throws, or returns a null name or value, ends the request with `500` and the error type `parameter_resolution_failed`, and no run starts.
  What to do:
  - **If you moved a context into the thread id to give a tool a trusted value, move it into `ResolveParameters`.**

- **An agent session id and a workflow execution id are two rules, and the pages now say so.** The documented "at most 128 letters, digits, `-` or `_`" is the rule of a workflow execution id; an agent session id is one to 200 characters with no whitespace at either end, and `.` and `:` are allowed. The AG-UI endpoint held a second copy of the limit and now reads the one the other surfaces read. Nothing is refused that was accepted before.

- **A model answer that asks for a server tool and a client-side tool together now runs the server tool, and a client call nobody answers is closed.** The tool loop stopped at the client call and left the server call without a result, so the next request failed at a strict provider (`400`, answered `502` by Tracon). A new message sent while a client call was pending failed the same way. Tracon now sets the client call aside, runs the server tool and lets the model ask again, which costs one more model call, and the model may ask with other arguments. A pending client call is closed with `The call was not answered.` when the next request is a new message and carries no result for it. Tool results the model skipped read `The call was not answered.` too. A string result is sent as plain text in the request that carries it and replays as JSON text from the next request on.
  What to do:
  - **If your front end sends a new message while a client call is pending, expect the call to close.** A later result for it is refused with `409`.
  - **If you match the old skipped-call text, match the new one.**

- **An AG-UI front end can supply run parameters when the host allows it: `TraconAGUIOptions.AcceptForwardedParameters`.** The AG-UI request could carry no value for an agent's parameters, so an agent with a required parameter could not be started from it. `MapTraconAGUI(pattern, options => options.AcceptForwardedParameters = true)` reads `forwardedProps.parameters` (strings only) and checks the values like those of `POST /api/agents/{name}/run`: an unknown name, a missing required value or a value over the length limit is answered `400`. The values are recorded with the run and replayed. The option is off by default. The tenant, the session and the agent never come from `forwardedProps`.
  What to do:
  - **If a browser can reach the endpoint, turn it on only for parameters you accept from the browser.** A value becomes part of the instructions, which the content guard does not read.

- **No AG-UI frame carries `rawEvent` any more.** Every text and tool frame carried the framework's raw update (the model, the response identifier, the author name, the extra properties and the full contents). The text and the tool call are in the event's own fields; the raw update is on the `update` frame of the streamed `POST /api/agents/{name}/run`, which needs the operator role.
  What to do:
  - **If a front end reads `rawEvent`, read the event's own fields.** The full record of a run is `GET /api/runs/{id}/events`.

- **A chat front end has a key scope of its own: `ChatRun`.** The AG-UI endpoint asked for `RunsWrite`, which also opens about thirty other endpoints. It now accepts `ChatRun` or `RunsWrite`, and a key that holds only `ChatRun` reaches no other endpoint that asks for a scope. A key without `ChatRun` cannot create one. The scope applies to API keys only; a claims principal passes on its role, and the guide shows how the host narrows the management group with its own policy.
  What to do:
  - **If a browser holds a `RunsWrite` key only to chat, replace it with a `ChatRun` key.**
  - **If you regenerate a client from the OpenAPI document, regenerate it now.** `ApiKeyScope` has a new member.

- **A failed or canceled run keeps the tokens it spent.** Its `usage`, its `cost` and the tokens the tenant's quota counts now hold every model call the provider reported before the run ended in an exception or a cancellation: a tool loop whose third call failed, a content-filtered or cut-off answer, a dropped stream, a run a budget stopped. Before, such a run recorded `usage: null`, counted `runs: 1, tokens: 0` and left the cost unknown. A run that reports no usage still records `null`, not zero, and a run that completes is unchanged. There is no API change.

- **Deleting a session, and the retention period of the sessions, now delete the session's chat history on SQL storage.** `DeleteSessionAsync`, `DELETE /api/sessions/{id}`, `DELETE /v1/conversations/{id}`, the session store bridge and the `sessions` retention target removed the session record and left its conversation (`conversations`, `conversation_items`) behind: the id of that conversation lives only in the session's state, so once the record was gone nothing named the history. The history is now deleted with its session, before the record, by tenant and id, on SQLite, PostgreSQL and SQL Server; in-memory storage keeps the history in the record and is unchanged. There is no schema change. A run that has no session still leaves a conversation of its own, and a run that is still writing when its session is deleted writes its conversation again.
  What to do:
  - **If you set an age for `sessions` and none for `conversations` to keep chat history for audit, review that before you upgrade.** An expired session now takes its history with it; the `conversations` target removes every conversation older than its age, whether or not a session names it.
  - **If you delete a session while a run of it is still going, cancel the run first.** A late write recreates the conversation with only that turn in it.

- **Code that runs an agent in process can ask the checks the HTTP endpoints make: `RunAdmission`.** A run you start with `ResolveAsync` and `RunAsync` is recorded and its tools are authorized, but the run authorization handler, session ownership and the tenant quota stand in front of the HTTP endpoints only, and nothing said so. `RunAdmission.CheckAsync(agentName, sessionId)` asks the three in the order the endpoints do and answers with a decision that names the check that refused, with the text the endpoints give and, for a spent quota, the metric, the limit and when it resets. The three HTTP checks now render the same decisions, and their responses did not change.
  What to do:
  - **If a host runs agents on behalf of a user and relied on `IRunAuthorizationHandler` to stop a run, call `RunAdmission` before the run.** A direct `RunAsync` never asked the handler.

- **A conversation can be read back from code, a page at a time: `AgentSessionManager.ReadHistoryAsync`.** The way to read a session's messages from .NET was a call that carries an evaluation-only warning, and `GET /api/sessions/{id}` was the only supported read. The method returns the messages in order, tool calls and results included, for the current tenant. It checks the tenant and not the owner, because session ownership is a check in front of the HTTP endpoints. The description of `GET /api/sessions/{id}` said `messages` is `null` with in-memory storage; it is not, and the text is corrected.

- **A turn that is canceled can be kept: `AgentSessionManager.RecordCanceledTurnAsync` and `Tracon:Sessions:KeepCanceledTurns`.** A turn writes its messages to the history when it ends, so a canceled turn wrote nothing and the next turn answered as if the message had never been sent. A host that runs agents from code calls the method where it catches the cancellation. The streamed `POST /api/agents/{name}/run` and the AG-UI endpoint do it when the option is on, for a turn the model had started to answer; the OpenAI-compatible endpoints, A2A and MCP write nothing. The option is off by default.
  What to do:
  - **If you turn the option on, treat the kept text as user content.** It follows the retention and erasure of the rest of the history.

- **The rules of saving a session are written down and tested.** A new session that is never saved is not found by the next turn. For a session that already has a record, a SQL history provider writes each turn as it ends, so a turn you did not save is still in the conversation, and with the in-memory default it is lost. A save that lost a race is refused after the turn's messages were written, so a retry can repeat a message the conversation already holds. The conflict exception and the `SessionWriteConflicted` event described the first save only, and now describe both.

- **A provider answer the client could not read is a failure a later try can change.** A `200` with an empty body, a body cut short or a page that is not JSON made the SDK throw a JSON reader failure with no status, and `ProviderInvocationException.IsTransient` said `false` for it, so a pipeline step did not retry and a fallback chain did not move on. The call had reached the provider and the answer was lost or garbled on the way back, which is what a retry is for. `IsTransient` is now `true` for it (`StatusCode` stays `null`), and the same decision moves the call to the next model of `ModelBinding.Fallbacks`; the `ModelFallbackUsed` event records the new reason `unreadable_response`. The circuit counts such an answer against the provider, as it did. Only a JSON failure of the provider client itself is recognized: a tool that throws a JSON error, and a failure while a request is written, keep their answer. Two stream shapes are still not classified: an OpenAI stream whose body is empty or not an event stream yields no update and no error, and a Google stream that ends inside a segment raises an error with no line number.
  What to do:
  - **If a dashboard switches on the `reason` of `ModelFallbackUsed`, handle `unreadable_response`.** It is a new value; the others did not change.
  - **If your own classifier retries a failure with no status, it can drop the case it added for an empty or non-JSON body.** `IsTransient` agrees with it now.

- **Your own code can ask the catalog what an agent declares: `IAgentCatalog.DescribeAsync` and `AgentDescriptor.Parameters`.** The names, the required flags and the defaults of a definition's parameters were readable over HTTP (`GET /api/agents/{name}`) and not from code, so a caller that wanted to know whether a name existed, or which values to send, listed every agent or resolved one and caught the error. `DescribeAsync(name)` returns the descriptor the listing holds for the name (`null` when no source has it) without compiling an agent or writing a run, and it reads the one name when the source can, not the whole listing. Every descriptor carries `Parameters`, in the listing too. A definition the host keeps for every tenant is visible inside a tenant, and another tenant's definition is not. `DescribeAsync` is a default member of the interface, so nothing that implements `IAgentCatalog` breaks.
  What to do:
  - **If you read the schema of an agent from `IAgentDefinitionStore` to build the values of a run, ask the catalog instead.** The store does not hold a definition the host registers for every tenant.
  - **If you regenerate a client from the OpenAPI document, regenerate it now.** `AgentDescriptor` has a new `parameters` property.

- **One run can carry instructions of its own and the identifier the caller chose: `TraconRunOptions.AdditionalInstructions`.** Instructions for one run went on `ChatClientAgentRunOptions`, which carries no identifier, so the code that added a rule could not choose the run's identifier and had to read it from inside the run. The text follows the definition's instructions on a new line, for that run only. It is trusted caller text (a guard that checks the user's messages does not read system instructions), it is not recorded, and a replay, an automatic continuation and a resumed approval run without it. A sub-agent the run calls does not receive it.
  What to do:
  - **If you add instructions with `ChatClientAgentRunOptions` and need the run's identifier, move the text to `AdditionalInstructions` and set `RunId` in the same options.** You can delete the decorator that read the identifier from inside the run.

- **A retention policy or default makes rows eligible; a job deletes them, and nothing schedules it.** This was true and unwritten. The retention pages now say that `Enabled` turns on the default of every target at once, that an enabled database policy applies whether or not `Enabled` is set, that rows are deleted only when the `tracon.retention` job runs, and that a host that runs no job worker deletes nothing. They give the schedule to save (`PUT /api/schedules/{name}` with the `tracon.retention` handler and the target `*`). The production-profile remedy and the Production start-up warning name the job too. No behavior changed.

- **The empty-string rule of a parameter and the reach of `single_brace_placeholder` are written down.** A required parameter given `""` is accepted, and an optional one given `""` is substituted as empty text and not as its default. The warning names the single-brace form of a declared parameter only: a JSON example, a brace around an undeclared name and a definition with no parameters stay quiet, and a declared parameter that no placeholder uses produces no message. The console form is stricter than the server: it keeps Run disabled for an empty required field that has no default. No behavior changed.

- **The contract suites of `IAgentDefinitionSource` moved to their own namespace, and have their own coverage constant.** `AgentDefinitionSourceContract`, `VersionedAgentDefinitionSourceContract` and `TenantAwareAgentDefinitionSourceContract` shared `Tracon.Testing.Contracts.AgentSources` with the three suites of `IAgentSource`, a different seam, so the coverage check for one seam reported the other's suites as missing and the sample project carried five exemptions for it. They are now in `Tracon.Testing.Contracts.AgentDefinitionSources`, and `ContractCoverage.AgentDefinitionSourceContracts` checks them; `ContractCoverage.AgentSourceContracts` checks only the three suites of `IAgentSource`.
  What to do:
  - **If you derive a definition-source suite, change the `using` to `Tracon.Testing.Contracts.AgentDefinitionSources`.** The type names are the same.
  - **If your coverage test passes `ContractCoverage.AgentSourceContracts` for a definition source, pass `ContractCoverage.AgentDefinitionSourceContracts` instead** and drop the exemptions you wrote for the `IAgentSource` suites.

- **An agent that calls other agents no longer reads the whole catalog each time it is resolved.** The text the model reads about each callee, and the cache key of the caller, came from a listing of every agent of the tenant, so a resolve cost about 9 µs for each agent: 45 ms with 5 000 agents on PostgreSQL, against 1 ms for an agent that calls none, and about 8 MB read for each resolve. The callees are now read by name through the same sources, in the same order and with the same winner, so a code agent that shadows a stored one still wins its name. A catalog you replaced with your own `IAgentCatalog` is listed as before.

- **`ITraceStore.WriteSpansAsync` refuses a batch whose `RunId` is `Guid.Empty`, in every store.** The in-memory store kept a trace under the empty identifier and a SQL store failed on its foreign key without naming the cause, so one contract had two answers. All four stores now throw `ArgumentException` before they write, also for a batch with no spans. Tracon's own collector never sends an empty identifier, so nothing changes for a host that uses it.
  What to do:
  - **If you implement `ITraceStore`, refuse an empty `RunId` the same way.** `TraceStoreContract.A_batch_without_a_run_is_refused_and_nothing_is_written` checks it.

- **With SQLite, a deep page of the run list is no longer slow.** The query ran the 24 per-row subqueries that total a run's tree for the rows `skip` left out as well, about 20 µs for each, so reading 100 runs after skipping 5 000 took about 90 ms and a full scan of a large table (the cost recalculation) grew with the square of its size. The page is now cut first and only its rows are totalled: 6.6 ms for the same page. The rows, their order and their totals are unchanged. PostgreSQL and SQL Server were not measured.

- **A queued run whose job fails before its handler runs is closed as `Failed` and no longer stays `Queued`.** The `202` of `Prefer: respond-async` promises a run row that `GET /api/runs/{id}` answers `Queued` until the handler picks it up. A job the worker ended without calling the handler (your `IHostTenantScope` threw, the handler could not be built, no handler holds the key, or the lease ran out of attempts) left that row `Queued` for ever, because run reconciliation reads only running rows, and the job was `Failed`. The row now closes as `Failed` with the job's error code as its error type (`tracon.job.host-tenant-scope-failed`, `tracon.job.attempts-exhausted`, `tracon.job.handler-activation-failed`, `tracon.job.unknown-handler-key`). A row an earlier attempt already moved on is left to run reconciliation.

- **An approval decided at `POST /api/approvals/{id}/decide` can no longer be answered a second time over `/run`.** The job that applies the decision read the session but saved it only when its turn ended, so while the approved tool ran (or after the worker that ran it died) the session still held the request as pending, and the same answer sent to `POST /api/agents/{name}/run` ran the tool again and returned `200`. The job now writes the answer's mark into the session before the tool runs, as a request over `/run` already did; the second answer gets `409`, and `pendingRequestIds` of the session no longer lists the request. A job whose mark cannot be saved fails with `tracon.job.session-save-failed` before the tool runs.
  What to do:
  - **If a client answers over `/run` an approval that was already decided at the approvals endpoint, expect `409` where it got `200` after the job had finished.** The `200` applied nothing: the answer had already been applied.

- **Validation matches the provider name ignoring letter case, as a run does.** `POST /api/agents/validate` reported `unknown_model` for a definition whose `provider` differs from the registered name only in letter case (`OpenAI` for `openai`), although the registry serves that agent and a run answers. The report and the run now agree.

- **A queued run's tools can read your own tenant scope: `IHostTenantScope`.** The job worker opened Tracon's `AmbientTenantScope` for a job and left your application's own scope (the current tenant of your multi-tenant framework) as it was, so a tool that read your tenant-filtered data read the rows of no tenant. The workaround was to open the framework's scope in every tool. Register `IHostTenantScope` (`services.AddSingleton<IHostTenantScope, YourScope>()`) and the worker calls `Begin(tenantId)` for every job, after it opens its own scope and before it creates the container scope, and disposes the result when the job ends. If `Begin` throws, the job fails before it runs with `tracon.job.host-tenant-scope-failed` and is not tried again. Without a registration nothing changes. `HostTenantScopeContract` in `Tracon.Testing.Contracts.Xunit` checks an implementation with five cases: `HostTenantScopeContract.Begin_makes_the_tenant_current_and_dispose_puts_the_previous_one_back`, `HostTenantScopeContract.Disposing_a_scope_twice_does_no_harm`, `HostTenantScopeContract.A_scope_opened_inside_another_restores_the_outer_tenant_when_it_ends`, `HostTenantScopeContract.A_scope_that_ends_in_one_flow_does_not_end_the_scope_of_another` and `HostTenantScopeContract.Two_flows_of_two_tenants_open_at_the_same_moment_each_see_their_own`.
  What to do:
  - **If your tools open the framework's scope themselves, you can remove that code for jobs once you register the interface.** Keep it in a tool that can also run on a streamed A2A turn that outlives its request or on an MCP task-mode call when your framework's scope is bound to the request's `HttpContext`; only the job worker calls the interface.

- **Your own code can validate a definition before it saves it: `IAgentDefinitionValidator`.** `IAgentDefinitionStore.SaveAsync` stores what it is given, so a seed or a migrator saved a definition that could not be compiled (an Anthropic model with a `Temperature`, a tool nobody registered) and the first resolve of the agent failed. The HTTP writers and the import ran the check; your own code had no way to. `ValidateAsync(definition)` returns the same report as `POST /api/agents/validate` (`AgentValidationReport`, `ValidationMessage`, `ValidationSeverity` and `ResponseSchemaReport` are now public types, with the same JSON). It reads the registries and the ambient tenant, writes nothing and calls no model.
  What to do:
  - **If you write definitions from code, call it first and save only a report with `Valid` true.** Read the warnings too.

- **A parameter written in single braces now gets a validation warning: `single_brace_placeholder`.** The placeholder is `{{name}}`; a prompt moved from a system that writes `{name}` compiled, ran and sent the braces to the model. When the instructions of a definition that declares a parameter `customer` contain `{customer}`, validation reports a warning (the definition stays valid) with the path `instructions`. A name the definition does not declare, and text such as a JSON example, stay quiet.

- **A chat client you already have becomes a model provider in one call: `AddChatClientProvider(name, client)`.** It was an `IModelProvider` class to write. A client that carries its own tool-call loop (`UseFunctionInvocation()`) is **refused** with a `TraconException`: Tracon adds the loop above its content guard, and a second loop inside the client runs the tool results beneath the guard. A factory overload `(services, binding) => client` and a model catalog argument exist; a tenant's own key does not reach the client.

- **A replay, an automatic continuation and the reconciler that queues one read the definition the catalog runs.** They read the definition store by name. A custom source that outranks the store (`IAgentSource.Priority`, `IAgentDefinitionSource`), and an agent registered in code, win the name in the catalog, so a run of the source's agent was replayed from an older stored copy of the same name, and an agent only a source holds could not be continued at all. They now take the definition from the same walk the parameter schema uses; the source that holds the name first decides.
  What to do:
  - **If a source or a code registration outranks the store for a name and you relied on the stored copy being replayed, give the stored copy another name.** The replay now runs the agent a run of that name ran.
  - **An agent whose definition a custom `IAgentDefinitionSource` returns can now be continued after an interruption**, with the same value set its run recorded. An agent registered in code, or one an `IAgentSource` builds, still cannot.

- **`POST /api/agents/{name}/run` records the value set the agent was bound with, read once.** The run recorded the set it computed from the definition the early parameter check read, and the catalog bound the agent from its own read a moment later. A source that changed its definition between the two reads left a record of values the run never had. The recorded set now comes from the agent the catalog compiled.

- **A placeholder with spaces inside its braces, `{{ articleContent }}`, is substituted.** The binder read only `{{articleContent}}`. A prompt written for a template engine, which spaces its placeholders, compiled without a word and went to the model with the braces in it and the value nowhere, because the schema check matched with the same pattern and saw no placeholder. Spaces and tabs inside the braces are now allowed, in the binder and in the check, so an undeclared `{{ name }}` is a compile error like an undeclared `{{name}}`. A single-brace `{name}`, a dotted `{{a.b}}` and a placeholder split over two lines are still plain text. This changes the text of an agent that declares parameters and writes a spaced placeholder: it used to be sent as written.
  What to do:
  - **If a definition with parameters carries `{{ name }}` as literal text, rewrite it.** A declared name is now replaced, and an undeclared one fails the compile with the name.
  - **If you move a prompt that uses `{name}`, rewrite the placeholders to `{{name}}`.** Only the double-brace form is substituted.

- **An OpenAI-compatible endpoint that needs no key no longer warns that the configuration key it names has no value.** `ApiKeyConfigurationName` on a key-less compatible server logged `has no usable value for the key` on the first call, though the server asks for none. The warning is kept for a key that was in use and went blank, and for a value that exists and cannot be used.

- **`IAgentDefinitionStore.SaveAsync` refuses a blank name.** An empty or whitespace name was stored, then failed on every read with an `ArgumentException` from the catalog, so the definition could not be read back or deleted by name. It throws `ArgumentException` on save, in the in-memory store and in the three SQL stores; `AgentDefinitionStoreContract.SaveAsync_refuses_a_blank_name` checks it.
  What to do:
  - **If you implement `IAgentDefinitionStore`, refuse a blank name too.** The contract suite now checks it.

- **Breaking, for code that calls or implements `IAgentCatalog.ResolveAsync`: the two overloads are one, and it takes `AgentResolveOptions`.** `ResolveAsync(name, culture, ct)` and `ResolveAsync(name, version, culture, ct)` became `ResolveAsync(name, AgentResolveOptions? options = null, ct = default)`, where `AgentResolveOptions` has `Version`, `Culture` and `Parameters`. Every later resolve input is a property of that record, not a third overload. `null` options resolve the current version with the default instructions, as before.
  What to do:
  - **If you call it, pass the options.** `ResolveAsync(name, culture: null, ct)` becomes `ResolveAsync(name, cancellationToken: ct)`; `ResolveAsync(name, culture, ct)` becomes `ResolveAsync(name, new AgentResolveOptions { Culture = culture }, ct)`; `ResolveAsync(name, version, culture, ct)` becomes `ResolveAsync(name, new AgentResolveOptions { Version = version, Culture = culture }, ct)`.
  - **If you implement `IAgentCatalog` (a test fake, a decorator), implement the one method.** Read `options?.Version` and `options?.Culture`.

- **Breaking, for a host whose custom `IAgentSource` has a lower `Priority` value than the database: `POST /api/agents/{name}/run` runs that source's agent, as the catalog does.** The run endpoint read the parameter schema from the code registrations and then the database, and never from the sources. A stored definition that declared parameters therefore pulled the run away from the source that won the name: the endpoint compiled and ran the stored definition, or refused the run for want of the stored schema's values, even when the request carried no value at all. The queue, a batch item, a replay, an eval run and a workflow step read the schema the same way and are fixed with it. Hosts whose sources do not share a name with a stored definition are not affected.
  What to do:
  - **If you relied on the stored definition running, give it a name that no source holds, or delete the source's agent.** The source with the lower `Priority` value wins a name, as `GET /api/agents` has always listed.
  - **If a request now answers `400 unknownParameters` for a source's agent, the agent declares no parameters.** An `IAgentSource` builds its own agent and declares none. Return a definition from an `IAgentDefinitionSource` (next entry) to give it parameters.

- **A new extension point, `IAgentDefinitionSource`: return an `AgentDefinition` from Git, an object store or your own database, and Tracon compiles it.** Register it with `AddAgentDefinitionSource<T>()`, an instance, or a factory. The agents take parameter values on a run, a queued run, a batch item, a replay and a workflow step; share the compiled-agent cache by the definition's content and the tenant; can be pinned to a version when the source also implements `IVersionedAgentDefinitionSource`; and carry a catalog descriptor Tracon builds from the definition. A definition returned under a name other than the one asked for is refused as an `agent_source_contract` failure. `IAgentSource` is unchanged, and stays the seam for an agent your own code builds; that agent is opaque and takes no parameter values. The contract suite is `AgentDefinitionSourceContract` (with `VersionedAgentDefinitionSourceContract` and `TenantAwareAgentDefinitionSourceContract`) in `Tracon.Testing.Contracts.Xunit`, and `samples/Tracon.Samples.CustomAgentSource` is now a definition source.
  What to do:
  - **If an `IAgentSource` of yours compiles a definition with `AgentDefinitionCompiler.CompileCachedAsync`, return the definition from an `IAgentDefinitionSource` instead.** You drop the compiler, the cache and the descriptor code, and the agent gains parameters.
  - **If you implement `IAgentDefinitionSource`, derive the three suites; their cases are:**
    - `AgentDefinitionSourceContract.Name_is_not_empty`, `AgentDefinitionSourceContract.Priority_is_stable_across_calls`, `AgentDefinitionSourceContract.Unknown_agent_returns_null`, `AgentDefinitionSourceContract.A_fetched_agent_is_listed`, `AgentDefinitionSourceContract.Every_listed_agent_can_be_fetched_under_its_own_name`, `AgentDefinitionSourceContract.Known_agent_returns_a_definition_under_the_name_it_was_asked_for`, `AgentDefinitionSourceContract.Listed_names_are_unique_and_valid`, `AgentDefinitionSourceContract.Listing_is_repeatable`, `AgentDefinitionSourceContract.Listing_is_safe_under_concurrency`, `AgentDefinitionSourceContract.Lookup_is_safe_under_concurrency` and `AgentDefinitionSourceContract.A_pre_cancelled_token_is_honored`.
    - `VersionedAgentDefinitionSourceContract.A_version_of_an_unknown_agent_returns_null`, `VersionedAgentDefinitionSourceContract.Known_version_returns_a_definition_under_the_name_it_was_asked_for` and `VersionedAgentDefinitionSourceContract.Unknown_version_returns_null`.
    - `TenantAwareAgentDefinitionSourceContract.Another_tenants_agent_cannot_be_fetched` and `TenantAwareAgentDefinitionSourceContract.Tenant_lists_do_not_leak_between_tenants`.

- **Your own code can give an agent its parameter values: `AgentResolveOptions.Parameters`.** A caller that resolved an agent from `IAgentCatalog` and ran it in its own code, such as a job worker or an API of its own, had no way to give one run the text its instructions name (`{{articleContent}}`): the two paths that bind a value were internal, and the public `AgentDefinitionCompiler.CompileParameterizedAsync` skipped the decorators, so the run was not recorded. `ResolveAsync(name, new AgentResolveOptions { Parameters = values })` checks the values against the schema with the rules of the run endpoint, compiles for exactly those values, and applies the same decorators as any resolve. The run records the final value set, defaults included, so a replay, a continuation and a tool-approval resume repeat it. A required value that is missing, a name the schema does not declare and a value over `MaxParameterValueLength` throw `TraconParameterException` (error type `invalid_parameters`) before any provider call and before a run row exists; its `MissingParameters`, `UnknownParameters` and `TooLongParameters` list names, never values. A job that fails with it is not retried, and the run error class is decided by its identity, not by the parameter names in its text. `Parameters = null` binds nothing and records nothing, as before; an empty dictionary binds the defaults and records them.
  What to do:
  - **To start a run with values from .NET, pass `Parameters` to `ResolveAsync`.** Do not call `CompileParameterizedAsync` for this; it still skips the decorators.
  - **Catch `TraconParameterException` where you catch `TraconException` for a bad value.** It derives from `TraconException`, so an existing catch keeps working.

- **Breaking, for code that reads `QuotaConsumption`: `QuotaConsumption.RunId` is a `Guid?`, not a `string?`.** Every other Tracon type that names a run carries its identifier as a `Guid`; this one carried the same value as text, so a consumer who compared it to a run or stored it next to one had to parse it. The value is the same run. The quota threshold webhook still sends `runId` as a string, as every webhook payload does.
  What to do:
  - **If you implement `IQuotaStore` or read `QuotaConsumption.RunId`, use the `Guid?`.** Code that called `Guid.Parse` on it drops the call; code that stores it as text writes `RunId?.ToString()`.

- **`UsePostgreSql()` works in Autofac and every other container, not only in Microsoft's.** It registered `IVectorSearchStore` with a factory that returned `null` while `EnableKnowledge` was off, which is the default. Microsoft's container hands that `null` back; Autofac throws "A delegate registered to create instances of 'Tracon.IVectorSearchStore' returned null", so a host built on it (every ABP host, for one) failed on the first agent the catalog compiled. The provider now registers no `IVectorSearchStore`: Tracon reaches the PostgreSQL store internally, and knows from that whether vector search is available.
  What to do:
  - **Remove a workaround that removed the `IVectorSearchStore` registration after `UsePostgreSql()`.** It is no longer needed, and it no longer has an effect.
  - **If your own code resolved `IVectorSearchStore` to reach the PostgreSQL store, use the knowledge endpoints or an agent with `EnableVectorSearch` instead.** Resolving it now returns only a store you registered yourself. A store you register as `IVectorSearchStore` still takes the place of the PostgreSQL one.

- **A host that applies no migration itself warns at start when the schema is not there.** With `AutoApplyMigrations` off the host started with one line at information level and nothing else; a deployment whose schema step did not run found out from the first run, which logged a warning about run recording and a missing table, and answered. The host now reads the migration ledger at start (it writes nothing) and logs a warning that starts `Tracon migrations are not applied automatically`: with the number of pending migrations and the first three names, or, when the database cannot be reached, that the schema was not verified. The read is bounded to ten seconds, the host starts in every case, and a current schema logs the same sentence at information level as before. The pages that said the application "verifies" the schema at start described this; they now describe what the code does.
  What to do:
  - **Watch for the warning in a deployment that applies the schema as its own step.** It means that step did not run for this database.
  - **If an alert matches the old information line, match the warning's first sentence as well.**

- **A provider's key and address follow the configuration keys you name, so a rotated key needs no restart.** `OpenAIProviderOptions` (and so `UseOpenAICompatible`), `AnthropicProviderOptions`, `GoogleProviderOptions`, `AzureOpenAIProviderOptions` and `VoiceOptions` take `ApiKeyConfigurationName` and `EndpointConfigurationName`, and `OpenAILiveOptions` takes `EndpointConfigurationName`. Tracon reads the key and the address together on every call. A compiled and cached agent, a fallback link, the run judge, the loop evaluator, the context summarizer, the model health check, the image generators, the speech clients, a live voice session and the ElevenLabs client use the value that is current when the call starts; a call that started finishes with the key it started with. A value that is missing, blank or unusable leaves the last valid one in place and writes one warning that names the configuration key, never its value. The host still starts with a usable key and address, from your code or from the name. Nothing changes for a host that names no configuration key. Until now the only way to rotate a provider key while the host ran was a binding of the default tenant, which reached agent runs only.
  What to do:
  - **To rotate a key without a restart, name the configuration key and keep the value in a source that reloads.** An environment variable does not reload.
  - **If you wrote a provider that reports `IModelProvider.SetupApiKeys`, nothing changes.** The providers that ship with Tracon report the key in use and the up to three keys it replaced when a key follows a configuration key, and Tracon reads the list again when a failure is written.
  - **On Azure OpenAI, give either a `CredentialFactory` or `ApiKeyConfigurationName`, not both.** A factory wins over a key, so the name would never be read; the host refuses the combination at start.

## [1.0.0-preview.12] - 2026-11-15

This release moves the runtime stack to Microsoft Agent Framework 1.28 and the Model Context Protocol SDK 2.4, and carries 100 entries that fix what reading the run, session, job, store, MCP, A2A and console code against its contracts found. Six entries are breaking, and the first of them includes a database migration with no way back: a trace belongs to one run (`ITraceStore`), an `OAuthCallbackBaseUri` without a closing slash stops the application at the start, a run cut at its output limit or left empty by the provider's filter and a run that ends on its own unmet rule answer `422` instead of `502`, the typed client's data subject export returns the status and headers, and a retention policy, schedule, trigger or webhook subscription built in code without `Enabled` is off. Read those entries before you upgrade; each one says what to do.

- **Breaking, for a custom `ITraceStore`: a trace belongs to one run. `TraceSpanBatch.RunId` is `required`, `RunTrace.RunId` is a `Guid`, and the stores key a trace by tenant and run.** The built-in stores keyed a trace by tenant and W3C trace ID. The caller chooses that ID, and a gateway that sends a `traceparent` header gives every run it starts the same one. Two runs of one tenant that shared an ID shared one stored trace: `GET /api/runs/{id}/trace` answered `404` for the first run and the spans of both for the second, deleting a run or erasing a data subject took the other run's spans or left the run's own, the retention sweep removed the newer run's spans at the older run's cutoff, and a run written under two IDs (a retried job) had two traces and the read picked one. Each run now answers with its own spans and the ID it was written under, and a run written under two IDs keeps one trace with the spans of both and the ID of the last write. The migrations are PostgreSQL `0071`, SQL Server `0064` and SQLite `0059` (`trace_run_key`): they merge the traces that one run has under several IDs, move every span (none is deleted) and swap the unique key; SQLite rebuilds `traces` and `spans`. In `Tracon.Client`, `RunTrace.RunId` is `System.Guid` and not `System.Guid?`; in `@tracon/client` and in the published OpenAPI document `runId` of `RunTrace` is required.
  What to do:
  - **Back up the database before you start the new version, and start the new nodes before you stop the old ones.** The migration has no way back. An old release cannot write a trace into the new shape: on PostgreSQL and SQLite its write fails (`there is no unique or exclusion constraint matching the ON CONFLICT specification` on PostgreSQL) and the collector logs it. The run is not affected, but the trace of a run that ends on an old node is not stored. On SQL Server the old release keeps writing with its old key: a run that shares an ID with a stored trace takes that trace over, as it did before.
  - **Rows that already joined two runs under one ID stay as they were.** The first run still answers `404` and the second still holds both runs' spans; the migration changes no such row, because splitting them would mean guessing which run a span belongs to. New runs are not affected.
  - **On SQLite, drop a view or trigger of your own that names `traces` or `spans` before you start, and create it again afterwards.** The migration drops and rebuilds both tables, and SQLite stops with `error in view …` while a view names a table that is not there; nothing is changed when it stops. The views that `EnableReadViews` adds do not name them. An index of your own on either table is dropped with the table: create it again afterwards.
  - **Allow for the time:** measured with 400 thousand runs (440 thousand traces, 880 thousand spans), the migration took 6.4 s on PostgreSQL and 5.5 s on SQL Server (test containers; SQL Server in an emulated x86-64 one), and with 550 thousand spans in 5 500 traces it took 3.3 s on SQLite. The SQL Server migration runs as one command inside the 30-second command timeout. Larger tables are not measured: on SQL Server, start the new version in a quiet hour and watch the first start.
  - **If you wrote your own `ITraceStore`, or you build a `TraceSpanBatch`, set `RunId`:** it is `required` now. Key your store by tenant and run, keep the ID of the last write when a run is written again, and run `TraceStoreContract`, which has four more cases: `TraceStoreContract.Two_runs_of_one_tenant_that_share_a_trace_id_each_read_only_their_own_spans`, `TraceStoreContract.A_run_written_under_two_trace_ids_reads_back_as_one_trace`, `TraceStoreContract.Two_tenants_that_write_one_run_id_keep_their_own_traces` and `TraceStoreContract.Concurrent_writes_for_one_run_leave_one_trace_with_every_span`.

- **A removed field is refused in a body of any charset, and in the JSON syntax the host allows.** The `400` with the title `Removed field` (an MCP server's `authorizationConfigurationKey`, an agent's `model.allowConcurrentToolCalls` and `callableAgentNames`, an eval case's `expectedTools`) read the body as UTF-8 with the framework's default JSON settings, while the endpoint itself reads it in the charset the request declares and with the host's own settings. A body sent as `charset=utf-16` or `utf-32`, or one with comments or a trailing comma on a host that allows them, was saved with the removed field dropped and answered `200`. The refusal now reads the body the way the endpoint does.
  What to do:
  - **Nothing, unless a client still sends a removed field in one of those bodies.** It now gets the `400` that names the replacement, as a UTF-8 body already did.

- **A JSON body in a charset the runtime does not know is `415`, not an empty `500`.** `Content-Type: application/json; charset=<a name no encoding matches>` made the framework's reader throw on every route that takes a body, including `POST /v1/chat/completions`, `POST /v1/responses` and `POST /api/voice/live/sessions`. The answer is now `415` that asks for UTF-8, in the OpenAI error shape on the OpenAI-compatible routes.
  What to do:
  - **Nothing.** Send the body as UTF-8, or leave the `charset` out.

- **`POST /v1/conversations` reads `metadata` in the charset the request declares.** The body was always decoded as UTF-8, so a value sent as `charset=iso-8859-1` lost every character UTF-8 does not share with it (an accented letter came back as the replacement character U+FFFD) and the answer was still `200`.
  What to do:
  - **Nothing.** A client that sends UTF-8 is not affected.

- **A workflow run no longer fails at the super-step limit because the engine started it in two steps.** The runner sends a run's input and then its turn token. Now and then (measured at 2 starts in 1200 with eight runs at once) the engine's loop took the input alone as its first super-step and the token as a second, so a chain at the limit that needs `N + 1` steps needed `N + 2` and failed with `Workflow exceeded the N super-step limit`. The second step of a fresh start that activates the same executor as the first is no longer counted. A resume and an answer to a request count every step, as before.
  What to do:
  - **If a sequential chain at the limit failed once and then ran, it was this:** nothing changes in what the validator allows (a chain of `agentNames` still needs one super-step more than it has agents).
  - **If a loop that went on with one executor alone stopped at the limit, it stops one step later now:** a split start is forgiven once.

- **A model whose runs report cache-written tokens but has no cache-write price is logged once.** Anthropic bills the tokens it writes into the prompt cache apart from plain input. With no `CacheWriteCostPerMillionTokens` (or `CacheWriteLongCostPerMillionTokens`) for the model, Tracon prices those tokens at the plain input price, as it did before, and nothing said that the cost of the model's runs was below the provider's bill. The resolver now writes one warning for each model and class the first time a run reports such tokens, naming the setting.
  What to do:
  - **If you see the warning, give the model's catalog entry or its `Tracon:Pricing` entry the write price named in it.** The prices of runs already recorded do not change until you recalculate them.
  - **If your logs are collected, expect at most one line for each model and class for the life of the process, and none for a model that has the price.**

- **A retried eval job reports the tokens of the whole job, not of its last attempt.** An eval job that a worker stopped is picked up again and runs only the cases that were left. The total in `inputTokens` and `outputTokens` of the eval run counted only what the last attempt spent, so a job that was picked up again reported less than it cost. The retry now reads the tokens of the cases that were done from the run each of them recorded, the same number a job that was never interrupted adds up.
  What to do:
  - **If you compare eval runs by tokens, expect the total of a run that was retried to rise to what it spent.** An eval run that lost a case's run record to retention counts nothing for that case.
  - **If you wrote your own `IEvalStore`, nothing changes:** the handler reads the case results the store already lists.

- **`GET /api/sessions/{id}` lists the requests that still wait in `pendingRequestIds`, and the console shows an approval whose answer was applied as answered.** The session holds a request in its history until the run that applied the answer saves the session, and a run whose caller left saves nothing, so the same approval stayed on screen as waiting and a decision on it was refused with `409`. The console also read the answer in a recorded history as a second request and showed one more card for every approval that was answered. The new field is the requests of `messages` that wait, in order; it is `null` when the history could not be read, as `messages` is.
  What to do:
  - **If you build your own front end on `GET /api/sessions/{id}`, read `pendingRequestIds` to know which approval and tool input requests of `messages` still wait for an answer.** A request that is in `messages` and not in the list was answered. A client that does not read the field sees what it saw before.
  - **If you use the generated `Tracon.Client` or `@tracon/client`, `SessionDetailResponse` has one more property:** `PendingRequestIds` and `pendingRequestIds`.

- **A call to the Responses endpoint that chains with `previous_response_id` is refused with `400` when the agent keeps files for its session.** The run of a chained call loads the session of the earlier response and saves a session of its own under the new response's identifier, and the files of a session workspace sit under the identifier the run loaded. The second turn saw the first turn's files, every later turn started with none, and the files of the turns before stayed under an earlier response that deleting the new session did not reach. The call is now refused before the model runs, and the answer names the way to keep the files.
  What to do:
  - **If a client chains the calls of an agent with a workspace, send `conversation` set to the identifier of the first response and no `previous_response_id`:** the conversation keeps one workspace across the turns. The first call needs no change.
  - **If the agent has no workspace, nothing changes:** a chained call still loads the earlier response's history.

- **An agent run that its process left behind is counted in the quota counter when the reconciliation closes it.** A run writes its share (one run and what its tools reported beyond tokens) when it ends, and a process that stopped never got there; the reconciliation closed the row and wrote nothing, so a workflow that stopped was counted and an agent run that stopped was not. The reconciliation now writes the run and the amount its tools reported, read from the records of its calls, under the agent's name and the run's user. The run's tokens were on the process that is gone and stay out. A process that was only silent and ends its run later adds its tokens and their price and not the run again.
  What to do:
  - **If a quota rule counted runs or cost of agents, expect the counter to rise by the agent runs a reconciliation closed.** Only a run that wrote an event is counted, and only when `Tracon:RunReconciliation:Enabled` is on.
  - **If an agent that did not stream reported tool costs and its process died, those costs are not counted:** such a run writes its calls when it ends.
  - **If you wrote your own `IQuotaStore`, nothing changes:** the entry is one more `AddUsageAsync` with the run id of the closed run.

- **A run keeps conversation memory only for a session whose record it could write.** The record of a session is written when a run ends, after the memory, so a run whose own save then failed (another request opened the same session first, or the store failed) had already stored what the user said under a session that no record named. The delete of a session, the retention policy and the erasure of a data subject all start at the record and could not reach those records. The memory is now written after the record of a new session, and a run whose record is refused answers as usual and does not remember that turn.
  What to do:
  - **If you saw conversation memory of a session that `GET /api/sessions/{id}` answers `404` for, find it with your vector store's own tools:** the records of a run that lost the race are still there, and nothing in Tracon deletes them.
  - **If you wrote your own `ISessionStore`, expect one more write on the first turn of a new session with conversation memory:** a creation before the run's end, then an update at its end, as a session that keeps files has.

- **The in-memory trace store keeps each tenant's spans in the tenant's own trace.** It keyed a trace by its trace identifier alone, so two tenants whose runs shared one identifier (a gateway that sends a W3C `traceparent` gives every run the same one) wrote into one trace: the second tenant's spans joined the first tenant's trace, and the second tenant read no trace of its own. The SQL stores always keyed a trace by tenant and identifier.
  What to do:
  - **If you run the in-memory store with more than one tenant, nothing to do:** each tenant now reads its own spans.
  - **If you wrote your own `ITraceStore` and run `TraceStoreContract`, expect one more case:** `TraceStoreContract.Two_tenants_that_share_a_trace_id_each_read_only_their_own_spans` (two tenants that share a trace identifier each read only their own spans).

- **The error code a `tracon.content` event keeps is cut at 64 characters.** The event's text carries the code of an `ErrorContent` a provider returned, and it is written whether or not tool payloads are recorded. The adapters Tracon ships write a short token there, so nothing changes for them; an adapter that put a message in the code would have written it into the text.
  What to do:
  - **If you read `errorCode` from a `tracon.content` event, expect a code longer than 64 characters to end with the truncation marker.**

- **A Gemini turn that ends on a function call it could not use fails the run instead of completing with an empty answer.** Gemini ends a turn with `MALFORMED_FUNCTION_CALL` when the model wrote a call that did not parse, or with `UNEXPECTED_TOOL_CALL` when it asked for a tool the request did not declare, and the answer holds no call. The agent framework's adapter reports both as a turn of tool calls, so the tool loop had nothing to run and the run ended `Completed` with no text. The run now fails as a provider error (`upstream_error`, class `ProviderError`), and a fallback chain goes on to the next model.
  What to do:
  - **If a Gemini agent returned an empty answer now and then, look for `upstream_error` runs that name `GoogleFunctionCallException`.** They are the same turns, recorded as the failures they were.
  - **If you retry provider errors, nothing changes:** the turn is retried like any other failed model call.

- **An approval or a tool input that a run applied cannot be applied a second time, though the run's client left.** The answer was applied when the run started and saved with the session when the run ended; a client that closed the stream while the approved tool ran cancelled the run before the save, so the history still held the request as pending and the same answer ran the tool again. The request that applies an answer now writes its identity into the session before the run starts. A repeated answer is refused with `409` on the management API and as an invalid resume on AG-UI, and the mailbox that resumes a queued run leaves it out.
  What to do:
  - **If a client retries an approval after a dropped stream, expect `409` (or an invalid resume) when the first attempt reached the tool.** Read the run, then send a new message: the framework rejects the request nobody answered and the conversation goes on.
  - **A tool that was cancelled while it ran is not run again for that approval.** Ask for it again in a message if it has to run.

- **The first file an agent keeps in a session writes the session's record, so a run that fails afterwards leaves nothing a delete cannot reach.** A session's record was written when a run ended, and a run that fails writes none. A write that asks for no approval (a code policy, a rule the user once kept) could put a file under a session that did not exist, and `DELETE /api/sessions/{id}`, the retention policy and the erasure of a data subject all begin at the record. The file is now written after the record, which the run's own save then updates. A sub-agent's file is kept under its root's session and gives the root's session the record. With session ownership on, the user who ran owns the record, and another user's run on the same id is refused before the model.
  What to do:
  - **If your own `AgentFileStore` is registered for session workspaces, nothing changes:** the record is a call to the session store, not to the file store.
  - **If a session id of a failed run was `404` on delete and its files stayed, delete the session now and the files go with it.**

- **A workflow run whose process stopped is counted in the quota counter when the recovery or the reconciliation closes it.** Its run and what its function nodes reported beyond tokens were written only by the process that ran it, so a run that stopped left the counter below what it had spent, and a tenant's quota could be passed without a sign. The closer now writes that share once, after the row is closed, under the workflow's name and the run's user. A run that wrote no event, a step of a workflow and an agent run claimed this way add nothing. A process that was only silent and ends its run later does not write it again.
  What to do:
  - **If a quota rule counted runs or cost of a workflow that was interrupted, expect the counter to rise by the run and what it reported.** The agent steps of the run had added their own tokens before.
  - **If you wrote your own `IQuotaStore`, nothing changes:** the entry is one more `AddUsageAsync` with the run id of the interrupted run.

- **A streamed A2A message that its caller leaves is still saved, under the caller's tenant, key and user.** The A2A library keeps a `SendStreamingMessage` turn running after the caller has gone and saves the session when the model answers, with no request left. The save found no isolation key and the strict store refused it, so the finished turn was lost, and the tenant and the owner would have been read from a request that no longer existed. Tracon now binds all three when the answer to the request starts executing.
  What to do:
  - **If a caller of `SendStreamingMessage` hung up mid-turn, send its next message with the same `contextId`: the finished turn is part of the conversation.** The model call is not cancelled, so the caller is charged for it.
  - **If you registered your own `AgentIsolationKeyProvider`, make it answer without a request.** It is asked at that save, after the request is over; a provider that needs `HttpContext` still loses the turn.

- **A data subject export and erasure find the conversation of a session whose agent is no longer registered.** The conversation's identifier is plain JSON in the session's stored state, so the agent that wrote it is not needed to read it. An export lists the conversation and an erasure deletes it with the session; both used to skip it and count it in `unresolvedConversations`. A state that does not have the shape the agent framework writes is still skipped and counted, and so is a state that a registered agent cannot restore.
  What to do:
  - **If you erased a subject whose agent was deleted or renamed, you no longer need to register the agent again first.** Keep reading `unresolvedConversations` on the answer and the `X-Tracon-Unresolved-Conversations` header: a count above `0` still means a conversation may stay.
  - **If you keep the first answer of an erasure as proof of what was left, expect `0` where such a session was counted before.**

- **Two requests that answer the same pending tool call no longer both run it.** An approval, a tool input or a client tool result resumes a call that the session history says is pending, and the session is written when a run ends. Two requests that read the same version of the session both found the call pending and both ran the tool, and the later save reported the conflict after the tool had run twice. The request that takes the session's version first now goes on; the other one is answered `409` with `errorType: session_conflict` before it applies the answer or runs anything. `AgentSessionManager` gets `ClaimSessionAsync` for this.
  What to do:
  - **If a client can send the same answer twice (a double click, a retry), expect one `409` and treat it as "the other request has it".** Read the session before sending the answer again.
  - **If a run's client disconnects after the answer, a later answer to the same approval is refused.** See the entry on answered approvals below.

- **A2A messages and MCP tool calls refuse an attribution that breaks the limits.** A user identifier over 200 characters, more than 8 labels, a key over 64 or a value over 256 characters used to start an unattributed run over the two external protocols, while the management API answered `400`. They now refuse the call before the run starts, with or without an `IRunAuthorizationHandler`: over A2A the error carries the sentence, over MCP the tool result has `isError` set. The handler is not asked.
  What to do:
  - **If your `IRunAttributionContext` can produce a long user identifier or many labels over these protocols, shorten them.** The sentence names the limit.

- **Deleting an attachment, a session or a data subject is refused when an attachment holds external content and no `IAttachmentStorage` is registered.** The three deletes ran a plain `DELETE`, so the row, which is the only record of where the bytes are, went and the bytes stayed in your store; an erasure reported the subject erased while their files stayed. They now fail with an error that names no location, and delete nothing: not the row, not the session's other attachments, and an erasure fails before it erases the first copy. Retention already kept such rows.
  What to do:
  - **If you removed the `IAttachmentStorage` registration after attachments were saved with it, register it again before you delete.** Rows with their bytes in the database are deleted as before.
  - **If a session delete or an erasure now fails with a message about `IAttachmentStorage`, that is the case above.** The preview (`dryRun`) still counts the rows.

- **`IRunStore` has a `PromoteQueuedRunAsync` member, and a queued workflow run closed while it waited stays closed.** The job of a run that waits for a concurrency slot can be cancelled on another instance, which closes the run's row. The write that took the run out of the queue then wrote `Running` over it. The new member writes only while the row still reads `Queued`; the in-memory and SQL stores decide inside the write, and the run ends `Canceled` without starting its graph. The member has a default implementation, so a store of yours keeps compiling. `RunStoreContract` gets seven cases and two flags, `PromotesQueuedRunsAtomically` and `MarksAStartedRunAlive`, both `false` by default. The cases are `RunStoreContract.PromoteQueuedRunAsync_writes_the_row_when_there_is_none`, `RunStoreContract.PromoteQueuedRunAsync_moves_a_queued_row_to_running_and_keeps_what_the_first_write_knew`, `RunStoreContract.PromoteQueuedRunAsync_stamps_the_row_with_the_tenant_of_the_start_and_another_tenant_does_not_see_it`, `RunStoreContract.PromoteQueuedRunAsync_leaves_a_row_that_already_runs_as_it_is`, `RunStoreContract.PromoteQueuedRunAsync_leaves_a_row_that_was_closed_while_it_waited_as_it_is`, `RunStoreContract.PromoteQueuedRunAsync_never_writes_over_a_closure_that_lands_with_it` and `RunStoreContract.A_run_that_starts_running_is_marked_alive_by_the_write_and_not_judged_by_the_time_it_was_opened`.
  What to do:
  - **If you wrote your own `IRunStore`, nothing is required.** To close the window between the check and the write, override `PromoteQueuedRunAsync` and check the status inside your write, then return `true` from the flag.
  - **If your store shares its database between nodes and marks a run alive in the write that makes it `Running`, return `true` from `MarksAStartedRunAlive`.** A case then checks that the first orphan scan leaves a run started an hour ago alone.

- **A caller's name over 200 characters is shortened, and SQL Server shortens a tool name, a call identifier and a span name over their column.** The name of the authenticated caller comes from a claim that has no bound, and ten SQL Server columns hold it in 200 characters, so a write of `created_by`, `decided_by` or `responded_by` could be refused. The actor resolver now keeps the start of such a name and a digest of the whole, the same on every store. A tool name, call identifier or span name that a model or provider chose is shortened the same way on SQL Server, where it used to fail the write that recorded the run. A name that fits is unchanged.
  What to do:
  - **If you read `created_by` or an audit actor and compare it with a claim, compare with the shortened form for a claim over 200 characters.**
  - **Nothing for the other stores.**

- **A tool of an MCP server whose qualified name is over 64 characters is skipped and no longer takes the server's other tools with it.** A tool is registered as `{server}_{tool}`, the registry takes at most 64 characters, and the exception for a longer one dropped the whole server's tool list. The tool is now left out with a warning that names both rules.
  What to do:
  - **If a tool of an MCP server is missing, read the warning.** A shorter server name makes room.

- **A2A messages and MCP tool calls now ask `IRunAuthorizationHandler` before a run starts.** The two external protocols were the only run surfaces that never asked the handler, so a host's own rule for who may run an agent did not reach them. Every A2A `SendMessage` and `SendStreamingMessage`, and every MCP `tools/call` that names an exposed agent (task mode included), is now put to the handler as `RunAccess.Start` with the tenant, the agent, the user from `IRunAttributionContext` and, for A2A, the conversation's identity. A refused call starts no run and calls no model; a handler that throws refuses the call and is logged. A2A answers the opaque JSON-RPC `-32603` error every refusal on that surface is, and MCP answers a tool result with `isError` set and the reason.
  What to do:
  - **If no `IRunAuthorizationHandler` is registered, nothing.** The built-in default allows every call.
  - **If a handler is registered and refuses some callers, expect it to refuse them over A2A and MCP too.** A key that speaks for several users needs `IRunAttributionContext` bound so the handler can tell them apart.

- **The items of a conversation list the images and files a turn carried.** `GET /v1/conversations/{id}/items` listed only the text of a message, so an image or a file a user sent was missing from the history. They now come back as `input_image` and `input_file` parts of the message item, in their place among its other parts. `image_url` and `file_url` point at the attachment through the address `GET /api/attachments/{id}` serves (or at the remote link the user sent), `detail` is `auto` unless the part said otherwise, and `filename` is there when the file has a name; the bytes are never embedded. Because a part is no longer always text, `ItemContent.text` is optional and can be null in the OpenAPI document, in the generated C# client (`ItemContent.Text` is `string?`) and in `@tracon/client` (`text?: null | string`), and the part gains `image_url`, `detail`, `file_url` and `filename`.
  What to do:
  - **If a client reads the `text` of an item's content, check the part's `type` first.** Only `input_text` and `output_text` parts carry text.
  - **If a client rebuilds a transcript from the items, read `image_url` and `file_url`.** Fetch the address with a credential that may read attachments to get the bytes.

- **A file's name and an image's detail survive the later turns of a conversation.** An attachment is kept in the history as a small reference. The first turn resolved it with the file's name and the image's `detail`, but a later turn read the history back from the session store and sent the file unnamed, with an internal property leaking to the provider. A later turn now sends what the first one did.
  What to do:
  - **Nothing.**

- **A name or identifier that is too long for its column is now a `400` at the request, on every store.** SQL Server holds an identifier in 200 characters (a configuration name, a path or a file name in 400, a URL in 2000) and the other stores kept any length, so the same request got `400 Value too long for the store` with no field name on one store and `200` on the others. The HTTP API now refuses the value before any store is asked. A name in the path of a `PUT` (`/api/agents|evals|experiments|mcp-servers|schedules|skills|triggers|webhooks|workflows/{name}`, `/api/retention/{target}`, `/api/tenants/{tenantId}/providers/{provider}`) over 200 characters and an upload file name over 400 answer `400` with the title `Value too long`. The text fields of a body that the store keeps in such a column answer `400` with the title `Invalid request body`: the `name` of an agent definition, API key and skill (and its resources and scripts), the `model` and `provider` of a model binding, an experiment variant `name`, a tenant `displayName`, an approval rule's `agentName` and `toolName`, the `agentName` of an eval suite, experiment and quota, a schedule's `targetName`, `cron` and `timeZone`, a trigger's `targetName`, `signingSecretConfigurationName` and `payloadPath`, a webhook's `url` and `secretConfigurationKey`, an MCP server's `endpoint`, `oAuthClientId` and `oAuthClientSecretConfigurationKey`, a tenant binding's `apiKeyConfigurationName` and `endpoint`, a skill script grant's `skillName` and `scriptName`, and a feedback `messageId`; the same names inside a definition bundle. The `detail` names the field and its limit and never repeats the value. A `GET` or `DELETE` with a name that long is still a `404`.
  What to do:
  - **If a client or a script sent a name over its limit, shorten it.** PostgreSQL, SQLite and the in-memory stores used to keep it; they now refuse it as SQL Server always did.
  - **If a test of yours expected `Value too long for the store` for one of these fields, expect the new title and detail.** That store answer remains for a field no input bounds.

- **A tenant's rotated provider key now replaces the old client instead of leaving it behind.** The `Tracon.OpenAI`, `Tracon.Anthropic`, `Tracon.Google` and `Tracon.Azure` packages kept the SDK client of a tenant's own key in a cache keyed by the key's value. A rotation built a second client, the old one (with its HTTP connection pool) stayed for the life of the process, and the old key stayed in memory as a dictionary key. The cache now keeps one entry for each tenant binding (the tenant and the provider), replaces it when the key or the endpoint changes, and holds only a SHA-256 fingerprint of the key. The replaced client is not disposed, because a run that began before the rotation may still use it; it is released once that run ends. Two tenants that hold the same key value now get a client each, where they shared one before.
  What to do:
  - **Nothing.** Change the value the binding's configuration name points at; the next run uses it.
  - **If you wrote a provider that implements `ITenantCredentialModelProvider`,** the contract is unchanged: the same credential still gives the same client. The credential does not carry the binding name to your code, so keep your own cache bounded as before.

- **A content filter that leaves the final turn empty now fails the run, even after tool calls.** The finish-reason check counted a tool call or text from an earlier turn of the tool loop as content of the answer, so a run whose last turn the provider filtered with no text completed with a `tracon.output.filtered` event and an empty answer. It now judges the final turn alone: the run is `Failed` with error type `content_filtered`, the agent run endpoint, `/v1/responses` and `/v1/chat/completions` answer `422` (an `error` frame on a stream) instead of `200` or `response.incomplete`, and no `tracon.output.filtered` event is written. A final turn that wrote text still completes with the event.
  What to do:
  - **If an alert or a client treated such a run as a success,** read `content_filtered` as a failure: the run status is `Failed` and the HTTP status is `422`.
  - **If a dashboard counted `tracon.output.filtered` events for these runs,** count `content_filtered` run errors as well.

- **The loop iteration event keeps its payload when `RunRecording:RecordToolPayloads` is off.** The `LoopIterationCompleted` run event holds counters, flags and criterion kinds, never feedback or answer text, and the `loop.iteration-completed` frame of the agent stream is that event; with the option off the frame reached the client with a `null` payload, so the playground drew no iteration separator and a client could not find the iteration that holds the answer. The payload is now written whatever the option says. This changes recorded data: a run recorded with the option off now stores the loop payload, and `GET /api/runs/{id}/events` serves it.
  What to do:
  - **If you turned the option off for privacy,** nothing sensitive is added: the payload names the iteration number, flags and criterion kinds, and the judge model or reviewer agent of a criterion.
  - **If a client skipped the iteration frame because its payload was `null`,** read the payload; it is always there now.

- **Retention keeps attachment rows that point at external content when no `IAttachmentStorage` is registered.** A retention run in an application that had dropped its attachment storage deleted those rows with a plain `DELETE`, and the bytes stayed in the external store with nothing that names them. The rows are now kept: the run still deletes the attachments whose content is in the database, the preview does not count the kept rows, and the last batch of a run logs one warning with the number of rows kept (never a tenant or a location).
  What to do:
  - **If you removed the `IAttachmentStorage` registration and kept the database,** register the storage that wrote the bytes again; the next run deletes the bytes and the rows.
  - **If the warning appears and you no longer need those attachments,** delete the rows and their bytes yourself.

- **A sub-agent now runs with the culture of the run that calls it.** `AgentRunScope.Culture` (new, additive) carries the culture a run was requested with, and every callable agent below it resolves its `InstructionsByCulture` with it: in tool mode, in background mode, as a loop reviewer, as a bound workflow step, and a sub-agent of a sub-agent. A callable agent with no entry for the culture runs with its default instructions, as a root run does. Before this, a Turkish run handed its work to a sub-agent that ran with default instructions.
  What to do:
  - **If a multilingual agent calls other agents,** give those callable agents their own `InstructionsByCulture` entries; until now they always ran with their default instructions.
  - **If you read `AgentRunScope` in your own tool,** `Culture` is `null` for a run requested with none.

- **A workflow step that fails on its child's answer no longer leaves the child's run `Canceled`.** On the streaming path, the handoff that crosses `maxHandoffs` (and a tool approval a step cannot host) failed the step while the child's stream was still open, so the child's run closed `Canceled` for a call nobody cancelled. The step now reads the child's stream to its end first, so the child's run closes `Completed` (`Failed` for an approval request) as it already did on the one-answer path. The workflow still fails with `handoff_limit_exceeded`, and the handoff past the limit is still never passed up.
  What to do:
  - **If you look for handoff-limit failures through `Canceled` child runs,** read the workflow run's error type instead.
  - **If a dashboard counted the `Canceled` child run of such a step,** the count now moves to `Completed` (handoff) or `Failed` (approval).

- **Playground shows a loop's feedback to the model as its own note.** The feedback a looping agent gives the model between two iterations is now a muted "Feedback to the model" note under the iteration divider, and no longer opens the next answer's paragraph. The Run screen's transcript does the same for a recorded run whose iteration events kept their payload.
  What to do:
  - **If you read the `update` frames of the native run stream yourself,** treat an `update` whose `role` is `user` as the loop's feedback, not as part of the reply.

- **The `tenant_id` guard of the migration runner tells the operator what to do with the files of a session workspace.** The guard that stops the runner on a `tenant_id` outside lower-case ASCII letters, digits, `_`, `.` and `-` sends the operator to rename the rows. The rows of `agent_files` whose `path` has a `/~workspace/` segment cannot be renamed that way: the path of such a file starts with the tenant and holds a key computed from it, so a file whose `tenant_id` alone was renamed is not found again, and SQL cannot compute the key. When `agent_files` is among the tables it names, the message of the guard, and the persistence page, now say so. What the guard checks and refuses did not change.
  What to do:
  - **If the guard stopped an upgrade on `agent_files`,** rename the rows whose `path` has no `/~workspace/` segment as before; export the files of the rows that have one, then delete those rows.
  - **Otherwise,** nothing.

- **`POST /api/workflows/runs/{runId}/resume` answers `409` while the run, or the last continuation of its chain, is `Running` or `Queued`.** A queued workflow run that an interruption stopped is continued by its job, which closes the interrupted run and opens a continuation. A resume an operator started from the interrupted run in the same minutes was taken for the newest link of that chain: the recovery closed it as `interrupted` while it ran and counted it against `MaxResumeAttempts`, and two runs could work from one checkpoint. The same call on a run that is really running would do its work twice. The chain is read forward from the source run, as recovery reads it. The published document lists the `409` for the operation.
  What to do:
  - **If a script resumed a run that was still `Running`,** wait for the run to end, or cancel it (`POST /api/runs/{id}/cancel`) and resume again. A run that stopped without anyone closing it (a process that died with run reconciliation off) is cancelled the same way.
  - **If you use `Tracon.Client` or `@tracon/client`,** the operation's `409` is a problem document like its other refusals.

- **The published OpenAPI document lists the `403` that the four OpenAI-compatible conversation operations answer a refused role with, and no schema carries `"examples": [null]` any more.** `POST /v1/conversations`, `GET` and `DELETE /v1/conversations/{id}` and `GET /v1/conversations/{id}/items` answer a refused role with the OpenAI error envelope (the chat and responses operations listed it already); the document now says so, and `Tracon.Client` and `@tracon/client` are generated from it. Seven schemas whose XML documentation holds a C# sample (`LoopSettings`, `SkillSettings`, `SubAgentSettings`, `WorkspaceSettings`, `CallableAgentReference` and the two `headerConfigurationKeys`) were written with an empty example; the repository's own document drops it, and the sample stays in the XML documentation where the examples are compiled.
  What to do:
  - **If you call these four operations through `Tracon.Client`,** a refused role now throws `TraconApiException<OpenAIErrorEnvelope>` (status `403`) where it threw the client's untyped exception. A catch of `TraconApiException` still sees it.
  - **If your own application generates its OpenAPI document,** the empty `examples` of those seven schemas is the generator's output for a C# sample under `<example>`; remove it with a schema transformer as `samples/Tracon.Api/OpenApi/PublishedDocumentCorrections.cs` does, if it matters to you.

- **A queued workflow resume or answer whose job is cancelled before the engine wrote its run no longer stays `Queued` for good.** The queue opens the run's row before the engine does. The cancel endpoint closes a queued row only when the run is not registered on a node; a run the engine had registered was left to close its own row, and a stop that came before the engine wrote it left the row as the queue wrote it: no heartbeat, so reconciliation did not claim it, and the job was cancelled, so no attempt came back. The handler closes the row `Canceled` when the job was cancelled (a worker that is stopping still leaves the row to the next attempt).
  What to do:
  - **Nothing.** A row you saw stuck at `Queued` after cancelling a resume can be cancelled through `POST /api/runs/{id}/cancel`.

- **A stored skill that is switched off keeps a skill of the same name under a skill root away from the agents of its tenant, in a run as the catalog already said.** The catalog and the validator treat a disabled record as owning its name ("disabled") and do not look on disk for it; the run composed the store source (enabled records only) with the disk source behind it, so the disabled record left its name free and the run offered the disk skill. Switching the record off is the one way a tenant takes an installation-wide skill away from its agents, and it did not work on the path a run takes. The disk source now offers no skill whose name a record owns, enabled or not.
  What to do:
  - **If a tenant switched off a stored skill and relied on the disk skill of the same name still reaching its agents,** delete the stored record instead (a name with no record is served from disk).

- **A request that took an answer under `SingleAnswer` stays answered when a later run names a version that opens a branch for every answer.** A resumed run publishes its pending requests again under the same session and request id. The gate decided the mode from the version of the run being answered, and in `Branch` mode it never read the claim, so `POST /api/workflows/runs/{id}/resume` with `definitionVersion` set to a `Branch` version (an `Operator` or `Admin` call) made an answered request open again: a second, different answer started another run. The gate reads the claim first now and treats the request as single-answer when one exists.
  What to do:
  - **Nothing.** A request that was never answered, and a workflow that is `Branch` throughout, behave as before. A second answer to a request that was claimed answers `409` (a different answer) or follows the first run (the same answer), as in `SingleAnswer`.

- **A model call that a function node of a workflow makes no longer writes `ModelFallbackUsed` onto the workflow run's event stream when its binding falls back; the switch is logged instead.** The workflow run has no model attribution (`runs.model_id` and the cost belong to the agent runs of its steps), so the event told "the model of this run fell back" about a run that has none, and nothing else in the run's record changed with it. A side-channel call (the compaction summarizer, an `aiJudge` judge) was already handled this way.
  What to do:
  - **If a dashboard or an alert counts `ModelFallbackUsed` on workflow runs,** read the `Tracon.ModelProvider` log category for the node's switch; the events of the agent runs of the workflow's steps are unchanged.

- **The in-memory run store returns its event, tool-call and non-token-usage records with `TenantId` empty, as the SQL stores do, and `RunStoreContract` has a case for it.** The expected tenant of a write guards the write and is not stored; the in-memory store kept the object it was given, so a record written with `"Tenant-A"` read back with `"Tenant-A"` there and with nothing in SQL. Nothing in Tracon read the field back; a consumer that did saw the difference between a test on the in-memory store and a deployment.
  What to do:
  - **If you wrote an `IRunStore` and run the contract,** `RunStoreContract.Records_written_with_an_expected_tenant_read_back_without_it` fails when your store returns the tenant it was handed. Store the record without it (the field is `[JsonIgnore]` and documented as write-side only).

- **An MCP server deleted and created again under the same name no longer takes the token of the deleted one, and no longer loses its own to the cleanup of a refresh that was running.** The token cache was found by the server's name, and its binding held the endpoint and the client id only. A server created again with the same name, endpoint and client id was handed the token nobody had issued to it; and a server created and authorized while a refresh ran was forgotten as "deleted", because the refresh had listed the servers when the name was free. The binding carries the identifier of the server definition now, and the cleanup forgets a token only when the entry still has the binding of the server it saw deleted.
  What to do:
  - **If you use `OAuthTokenStore = DistributedCache`,** the tokens stored before the upgrade are written without the identifier and match no server: authorize each OAuth server once more. The in-memory mode holds nothing across a restart and needs nothing.

- **The OpenAI live voice sideband socket opens the address the egress guard judged, not an address the operating system resolves a second time.** The socket was checked before it was opened (`EgressSocketGuard.ValidateAsync`) and then connected by `ClientWebSocket` on its own, which resolved the name again: a name that answered differently the second time was judged on one address and opened on another. The socket is now connected through the guard's own handler, so the guard resolves the name once and connects to that answer. The refusal the caller reads is unchanged (`TraconException` that names `AllowPrivateNetworkTargets`).
  What to do:
  - **If the sideband reached the live endpoint through a proxy set in the environment** (`HTTPS_PROXY`), it no longer does: the guard's handler never uses a proxy, as for every other outbound call of Tracon, because the connect callback would judge the proxy's address and not the target's. Give the live endpoint a direct route.

- **A host that reloads its configuration and writes a value the options validation refuses no longer ends the loops that depend on the single-executor lease, the metrics scrape of the gauges, or the drain at shutdown.** Only a host that adds its own change token source can reach this (Tracon registers none). The lease guard read its options on every scan tick and every renewal, outside any `try`; the monitor throws on every read after a refused reload, so the five scan loops (canary evaluation, run reconciliation, model provider health, approval expiration, workflow request expiration) ended, and a service whose loop throws stops the host. While the options cannot be read, an instance does not act as the executor, a renewal tick does not call the store, and a lease it held runs out by its own duration; the first read of a valid value puts it back to work. A gauge scrape returns the last snapshot, and a shutdown drains nothing instead of failing.
  What to do:
  - **Nothing.** The warning is written once per refusal, as for the other loops.

- **A run that called `search_knowledge` or `search_conversation_memory` is continued automatically after an interruption.** Tracon adds the two searches to a run itself, so they are not in the tool registry, and the reconciler read "not in the registry" as "its effect can no longer be read" and refused to continue the run (`RunContinuationBlocked`). Both only read: a repeat has no effect to undo. A tool that is registered, and a tool that is no longer registered, are judged as before.
  What to do:
  - **Nothing.** With `RunContinuation` on, a run that was blocked only because of a search now continues; the search is not replayed from the record but runs again, and costs one embedding.

- **An agent with a harness and `Memory.EnableConversationMemory` now reads and writes the conversation memory of its user.** The harness builds its context providers in a list of its own, and the conversation memory provider was in the list of the chat agent only: the setting was accepted and did nothing, and no validation said so. A chat agent is unchanged.
  What to do:
  - **If you turned the setting on for a harness agent,** its model now sees the `## Memories` of the user and the search tool when the mode is `OnDemand`. The cost is the one a chat agent pays for it. Turn the setting off to keep the old behaviour.

- **Google image generation refuses a `mediaType` before a request leaves, with a message that says to leave it out.** The Gemini API in API-key mode rejects `ImageConfig.OutputMimeType` for every value ("only supported in Gemini Enterprise Agent Platform mode"), and the SDK raised `NotSupportedException` from inside the call; `Tracon.Google` builds its client with an API key only, so no value could work. The model chooses the format and the response carries it. `/api/images/generate` and `generate_image` never sent a media type, so only a caller of `IImageGenerator` with `ImageGenerationOptions.MediaType` set sees the change.
  What to do:
  - **If you set `MediaType` on a Google image request,** remove it and read `DataContent.MediaType` from the response. The refusal is a `TraconException`, like the one for `ImageSize`.

- **Twenty-five more concurrent-writer cases of the shipped contracts now hold a store to the race over many rounds, and the run input case can see a second writer overwrite the first.** `AgentDefinitionStoreContract` (two saves cases), `AuditLogContract` (the plain and the keyed chain), `EvalStoreContract.AddCaseAsync_concurrent_promotions_produce_distinct_seq`, `RateLimitCounterStoreContract` (both increment cases), `RetentionPolicyStoreContract` (save and progress), `RunInputStoreContract.Writes_of_one_run_that_arrive_at_once_are_all_ignored_but_the_first`, `RunStoreContract` (cost update beside a completion; two writers that start one run), `RunScoreStoreContract` (one target; summary beside a write), `SkillScriptGrantContract.Racing_grants_and_revocations_leave_one_record_for_the_key`, `TenantToolPolicyStoreContract.Concurrent_saves_for_one_tenant_leave_one_whole_policy`, `WebhookStoreContract` (save, failure counter, disable at the threshold), `WorkflowDefinitionStoreContract.Concurrent_saves_of_one_name_get_distinct_versions_and_each_keeps_its_own_content`, `WorkflowRequestStoreContract.Concurrent_expiries_close_each_row_exactly_once`, `QuotaStoreContract` (rule save; threshold claim), `IdempotencyStoreContract.Only_one_of_several_requests_that_race_for_an_expired_reservation_takes_it` and `ApiKeyStoreContract.A_revoked_key_stays_revoked_while_its_last_use_is_being_recorded` started their calls once, as two tasks, a gate or a loop beside one call; an in-memory store finished one call before the next began, and a store that checks and then writes in two steps passed them (measured with the in-memory stores made non-atomic: 20 of 24 cases failed in 10 or fewer of 20 runs, nine of them in none). Each case now starts its callers on dedicated threads that spin on one flag, so they enter the store together, repeats for 10 to 40 rounds with a fresh key in each round, and names the round in its message. The run input case only checked that the kept message started with `writer `, so a store that overwrote the row silently passed; every writer now reads the row back after its own write, and all of them must see the text the row ends with. Now 23 of the 24 that can be measured fail in all 20 runs, the last in 13. The cases that already used `SimultaneousCalls` are released the same way.
  What to do:
  - **If you wrote a store for one of these interfaces and run its contract,** a failure with `round N: …` means the store lets two callers through one check or one read-then-write. Make the check and the write one atomic step (a unique key, a conditional update, an atomic increment or a lock).
  - **`IAuditLog`:** the chain is read in the order the writes landed; a store that sorts it by `CreatedAt` reports a gap when two writers land in another order than they stamped their entries.

- **The in-memory audit log no longer reports a gap in an intact chain when writers land in another order than they stamped their entries.** `VerifyChainAsync` sorted the chain by `CreatedAt`, which the caller stamps before the write. Two writers that stamped one entry before the other and landed in the opposite order made an unbroken chain read as `AuditChainStatus.Gap`: the shipped `AuditLogContract` case of twenty writers released together failed in 10 of 10 runs against the in-memory log. The SQL stores read the chain by the sequence of the write and were not affected. The in-memory log now verifies the chain in the order it was written.
  What to do:
  - **Nothing.** A chain that was reported as a gap only because of the order of the instants now verifies as `Valid`; a chain that was altered or cut is still reported as before.

- **Breaking: an `OAuthCallbackBaseUri` whose path does not end with a slash stops the application at the start, and the message shows the address it would have become.** The callback address of an MCP server is this address followed by a relative path, so `https://app.example.com/tracon` gave `https://app.example.com/api/mcp-servers/{name}/oauth/callback`: the last path segment was replaced, a provider that had the address with the prefix registered refused the redirect, and nothing said why. The documentation has always asked for the slash. The address is refused and not completed, because completing it would change the address a provider was registered with without saying so.
  What to do:
  - **If the application now stops with `must end with a slash`,** write the address the message gives (`https://app.example.com/tracon/`) and register that address with the provider. A value without a path (`https://app.example.com`) is fine.

- **A factory agent that declares a provider nobody registered fails to compile like a definition agent: with `TraconCompilationException`, and a text that names the agent.** The declared model is built by the registry before the factory runs, and its failure left the catalog as a plain `TraconException` whose text names no agent. Over A2A and MCP that was the one compile failure answered with the library's bare internal error, because those surfaces recognise a compile failure by its type; over HTTP the `400 Agent compilation failed` did not say which agent. A tenant's refusal keeps its type (`TraconTenantProviderRefusedException`) and gains the same text. The `GET /api/agents/{name}` description of `definition: null` now names `AddAgent(name, model, factory)` next to `AddAgent(name, factory)`.
  What to do:
  - **Nothing.** `TraconCompilationException` derives from `TraconException`; a catch of the base type still sees it.

- **Breaking: a run that is cut at its output token limit, or that the provider's filter leaves empty, is answered `422` with its error type, not `502`, on every endpoint that answers before a stream begins.** The provider had answered and the request was understood, so a `502` sent the caller to the wrong system and carried no `errorType`; sending the same request again ends the same way. The agent run endpoint answers a problem document with `errorType` (`output_truncated`, `content_filtered`) and the failed run's id in `runId`; Chat Completions and Responses answer the OpenAI error envelope with `type` set to the same value; the replay endpoint answers the problem document with the new run's id. A run that fails for any other reason still answers `502`, and the run endpoint now lists the `502` in the published document (it answered it before without saying so). The streamed answers are unchanged: the stop arrives as an error frame inside the stream. The internal list of the stops that are the run's own is now one place, where four endpoints each kept a copy.
  What to do:
  - **A client that retried or alerted on `502` for these runs** should treat `422` with these error types as the agent's own limit or the provider's filter: raise `ModelBinding.MaxOutputTokens`, shorten the conversation, or review the input; a retry of the same request will not change it.
  - **A test that expected `502`** for a cut or filtered run expects `422`.

- **An A2A call that Tracon refuses carries the reason to the caller, on `SendMessage` and `SendStreamingMessage` alike.** A process that is draining, a name that has no agent in the catalog, an agent that needs a parameter a message cannot carry and a turn that stops at a tool approval all reached the caller as the bare `-32603 "An internal error occurred."` (measured on both methods), so a caller could not tell a shutdown it should retry from an agent it should not call again. The proxy now raises the protocol's own error with Tracon's text (`The process is draining in-flight runs before it stops; … Retry shortly.`, `There is no agent named '…' in the catalog.`, the parameter names, `… cannot respond to an approval request.`). The code stays `-32603`, as for an agent that cannot be compiled; the texts name no configuration. The MCP server was not affected: it already answered these as tool errors with the same texts.
  What to do:
  - **Nothing.** A client that matched `-32603` finds the same code with a text; a client that matched the generic text should read the code and show the message.

- **A host with content protection on and a database provider stops at the start when the active key has no value.** The key was read when the first protected value was written. Measured on SQLite with the key name configured and no value: the run answered `200` with the failure as a frame inside the stream, its record and its input were lost on a best-effort write (a warning in the log), and no session was saved. The start now refuses, before the migration creates the database, with a message that names the configuration key and never carries a value. A host on the in-memory stores still starts with the key name alone, as does a host that switched protection off or registered a protector of its own with `AddContentProtection<TProtector>()`. A key kept only for old rows is still not read.
  What to do:
  - **If a host with SQLite, PostgreSQL or SQL Server now stops with `which has no value, and a database store is registered`,** set the value the message names (`dotnet user-secrets` or an environment variable), or set `Tracon:ContentProtection:Enabled` to `false`. The runs were failing to record already.
  - **`samples/Tracon.Api`:** a database connection string in `Staging` or `Production` needs `Tracon__ContentProtection__RawKeys__sample`, because `user-secrets` are not loaded there.

- **The production profile asks the content protector whether content is protected at rest, not the `Tracon:ContentProtection:Enabled` flag.** `AddTracon()` registers a protector that writes the text unchanged and only `AddContentProtection(...)` replaces it, so a host that set the flag and never made the call stored clear text while `UnencryptedContentAtRest` read as answered. The check now reads `IContentProtector.IsEnabled`, the member the SQL stores read before they protect a column. The other direction is fixed too: a protector registered with `AddContentProtection<TProtector>()` that reports itself on answers the decision whatever the flag says. The failure text now says that the flag alone installs no protector, and the MCP token store start check gives the same advice.
  What to do:
  - **If a host with `RequireProductionProfile()` now stops on `UnencryptedContentAtRest`,** it was storing clear text: call `AddContentProtection(options => ...)` with an active key id, or call `AddContentProtection()` and keep `Tracon:ContentProtection:Enabled` true.
  - **A host that already calls `AddContentProtection()`** is unaffected.

- **Six concurrent-writer cases of the shipped contracts now hold a store to the race over many rounds, so a store that passed them by luck can fail.** `SessionStoreContract.TryCreateAsync_only_one_concurrent_call_with_the_same_id_wins` and `TryUpdateAsync_only_one_concurrent_call_from_the_same_version_wins`, `RunScoreStoreContract.Concurrent_writes_of_the_SAME_name_leave_exactly_one_row` and `Concurrent_writes_with_null_and_empty_MessageId_leave_exactly_one_row`, and `WorkflowResponseStoreContract.Concurrent_answers_to_one_request_leave_exactly_one_claim` and `Concurrent_replacements_of_one_record_leave_exactly_one_claim` started two tasks once, which an in-memory store finished one after the other; a store that checks and then writes in two steps passed all six. Each case now starts eight dedicated threads at one barrier, for twenty rounds (ten for the response cases) with a fresh key in each round.
  What to do:
  - **If you wrote an `ISessionStore`, `IRunScoreStore` or `IWorkflowResponseStore` and run these contracts,** a failure with `round N: …` means the store lets two callers through one check. Make the check and the write one atomic step (a unique key, a conditional update or a lock).

- **A body sent with a content type the endpoint does not take is answered `415` with a problem document that names the content type it takes, and the published document lists the `415`.** The routing layer matches a route that declares its body (`Accepts<T>("application/json")`) on the request's content type before any code of Tracon runs, and answered a request with another type with an empty `415`, no body and no content type, in every environment: 46 operations answered a caller who sent XML to `POST /api/agents` with a status line only, while the same mistake on a route that reads its body by hand got a message. A middleware now writes the problem document (title `Unsupported media type`, the detail names `application/json`, or `multipart/form-data` for the attachment upload; the OpenAI error envelope on `/v1/*`) for a `415` that the routing layer wrote under Tracon's prefix. A route of your own application, and the MCP and A2A endpoints, keep what they answered. The OpenAPI document lists `415` on every operation that takes a body, so each generated client method gains a typed exception for it.
  What to do:
  - **Nothing.** A client that matched the empty `415` finds a problem document with the same status.

- **A query parameter that cannot be read as the number, flag, GUID or date it stands for is answered with a problem document that names it.** For a nullable parameter the framework marks the request `400` and says nothing, in every environment: `?startedAfter=yesterday` got a bare `400` with no body. An endpoint filter on the group, the sibling of the one for enums, now answers `400` `Invalid request parameter` with a detail such as `'take' must be a whole number.`, `'startedAfter' must be a date and time in ISO 8601 format, for example 2026-11-12T08:00:00Z.` or `'parentRunId' must be a GUID.`; the OpenAI-compatible routes answer in their error envelope. A parameter that is not nullable keeps the framework's own sentence in Development.
  What to do:
  - **Nothing.** A client that matched the empty `400` body finds a problem document; the status is the same.

- **Breaking (`Tracon.Client`, binary): the `TraconApiClient` method `TraconExportDataSubjectAsync` returns the exported document with the status and the response headers (`TraconApiResponse<JsonElement>`), and the published document lists the export's answers.** `GET /api/data-subjects/{id}/export` (`GET /tracon/api/data-subjects/{id}/export` under the default base path, as the published document names it) declared `200` with no body schema, so the generated client returned `Task` and the document could only be read by a hand-made request. The document now lists the JSON answer (`application/json`, an open schema), the `409` problem an installation with no `IDataSubjectResolver` answers, and the `X-Tracon-Unresolved-Conversations` response header. The TypeScript schema carries all three; the C# client raises the `409` as `TraconApiException<ProblemDetails>`. The header is the count of sessions whose conversation the export could not look up, so it tells a caller whether the document is complete; the export is the only operation of the document that names a response header, and the only method of the C# client that returns the wrapper (`Result`, `Headers`, `StatusCode`).
  What to do:
  - **Source that awaited the call as `Task` or read the document by hand** reads `response.Result` for the document and `response.Headers["X-Tracon-Unresolved-Conversations"]` for the count. A build against the old `Task` signature as a delegate type or an interface does not compile.

- **Breaking: a run that ends because its own rule was not met is answered `422` with its error type, not `502`, on every endpoint that answers before a stream begins.** A loop that reached its ceiling with a criterion unsatisfied (`TraconLoopUnsatisfiedException`) and an answer that is not the structured response the agent asked for (`TraconStructuredResponseException`) fell into the default branch: `502 Bad Gateway` with no `errorType`, which says "the provider is broken" and sends the caller to the wrong system although the provider answered. The agent run endpoint (with `Idempotency-Key`), Chat Completions, Responses and the replay endpoint now answer `422` with `errorType` `loop_unsatisfied` or `structured_response_invalid`; the problem document and the replay answer name the failed run in `runId`, and the OpenAI-compatible endpoints use their error envelope. A streamed answer still tells the refusal in an SSE `error` frame, unchanged.
  What to do:
  - **A client that retried or alerted on `502` for these runs** should treat `422` with these error types as the agent's own rule failing: a retry with the same input will not change the rule, and the failed run holds the detail.
  - **A test that expected `502`** for a loop that cannot be satisfied or a rejected structured answer expects `422`.

- **A call to an agent that cannot be compiled is answered with a text that says so, over A2A and MCP.** A tenant provider binding whose key has no value, or an egress policy that no longer allows the provider, makes the catalog refuse the agent. The A2A endpoint answered `-32603 "An internal error occurred."` and the MCP server `An error occurred invoking '<tool>'.`, the libraries' own sentences, which a remote caller cannot tell from a failure that a second try would cure. Both now answer `Agent '<name>' cannot be run: it could not be compiled (<error type>). This is a configuration error on the server and a retry will not succeed. (ref: <id>)`; the A2A code stays `-32603`. The text names no configuration key, and the full failure is in the server log under the reference.
  What to do:
  - **A client that matched the library sentence** should match the error type or the phrase `a retry will not succeed`.

- **Added `ModelProviderSettings.ReadChoice(binding, key, accepted)`, the way for a provider outside this repository to refuse a setting value by name.** The registry in front of a provider answers a caller with the message of an exception Tracon raised itself and replaces any other exception, a `TraconException` raised by provider code included, with a generic upstream error. A third-party provider that rejected `contoso.mode: turbo` therefore showed the caller (and `POST /api/agents/validate`) only "the model provider request failed", without the key. `ReadChoice` matches the accepted values without regard to case and raises the exception the registry lets through, with a message that names the key and the accepted values and never the value given. The Anthropic provider uses it for its own closed-set settings; the text of its refusals is unchanged.
  What to do:
  - **A provider that refuses a value of a closed-set setting** should read it with `ReadChoice` instead of throwing its own exception.

- **An interrupted run with no recorded input, or whose parameter values were not recorded, is refused before a continuation exists.** The reconciler queued a continuation for it, and the continuation job then refused it after a `Queued` placeholder run had been opened: `GET /api/runs` listed a `Failed` run that never started and the interrupted run learned nothing. The reconciler now reads the recorded input and applies the same rules, and writes a `RunContinuationBlocked` event on the interrupted run.
  What to do:
  - **Nothing.** A filter that expected a `Failed` continuation row for these runs finds the `RunContinuationBlocked` event on the interrupted run instead.

- **A host with content protection on stops at the start when its active key has a value that cannot be a key.** The key was read when the first protected value was written, and a recording write is best effort: a key of 31 bytes made every run answer `200`, left every protected column empty, and showed only in a counter. A value that is not base64, or that does not decode to 32 bytes, now stops the start with a message that names the configuration key and never the value. Only the active key is read, and only when it has a value: a key kept for old rows can still be missing during a rotation, and a host on in-memory stores can still start with the key name and no material.
  What to do:
  - **If a host now stops with `Content protection key '…' …`,** fix the value the message names: it was already failing on every write, silently.
  - **A custom `IContentProtector`** registered with `AddContentProtection<TProtector>()` is not asked for a key.

- **The call graph check follows the version a callable agent is pinned to.** It read the names of the callee's current version for every reference, so `a` pinned to `b@1` was saved although version 1 of `b` calls `a` (the run then spent model calls up to the depth limit), and `a` pinned to a `b@1` that calls nobody was refused with a cycle that the current version of `b` closes but the pin cannot run. A reference now follows the stored version it names, and an unpinned one follows the current version with the pins that version carries. The refusal names the pin in its path (`a -> b@1 -> a`), for a save, an import and `POST /api/agents/validate`.
  What to do:
  - **If a save that worked is now refused with `cycle`,** pin another version of the callee, remove the call from the pinned version's successor, or leave the pin out. Agents already saved are not re-checked; the depth limit still stops a cycle that was stored before.
  - **A custom `IAgentDefinitionStore`** is asked for `GetVersionAsync` of each pinned callee on a save and for `GetAsync` of an unpinned callee that calls other agents.

- **The console's token breakdown draws cache writes as a slice of their own.** The bar split the input into "cache hit" and "input", and the tokens a run wrote to the provider's cache (short and long retention together) are counted inside the input total, so they were drawn as plain input. The bar now has five slices (cache hit, cache write, input, reasoning, output), the cache write is cut out of the plain input like the cache hit is, and the legend names it in English and Turkish.
  What to do:
  - **Nothing.**

- **The console refuses a quota or retention limit it cannot send exactly, instead of rounding it or saving it as no limit.** The quota form's `maxRuns` and `maxTokens` and the retention form's `maxAgeDays` and `maxRows` are 64-bit numbers on the server and JavaScript numbers in the browser. `9223372036854775807` went out as `9223372036854775808`, and text that is not a number (`abc`, `-5`) became an empty field, which the server reads as no limit at all, so a typo removed the limit. Each field now shows a message (English and Turkish) and the save button stays disabled until the field is empty (no limit) or a whole number from 0 up to 9007199254740991.
  What to do:
  - **Nothing.** A limit already stored above that number reads back rounded by the browser, as it always did, and now fails the same check until it is replaced.

- **The job worker gives up on a lease call, and on a schedule's store calls, that never answer.** The poll loop's `LeaseAsync` and the scheduler's `ListDueAsync`, `TryClaimNextRunAsync` and `EnqueueAsync` had no time limit, so a store call that hung stopped the loop (no job was leased, no schedule dispatched, for every tenant) for as long as the store took. SQL Server's command timeout (`CommandTimeoutSeconds`, 30 s by default) bounded it there; a custom store, or PostgreSQL, did not. Each call is now given one lease duration (`Tracon:Scheduling:LeaseDuration`); when it is spent the worker cancels the call's token, logs it and goes on to the next tick, and a due schedule whose claim was given up is tried again on the next tick. A lease the store grants after the worker gave up on the call belongs to nobody: it ends with its duration and the job is leased again then, with its attempt count one higher.
  What to do:
  - **A custom `IJobStore` or `IJobScheduleStore` should honor the token** these calls get; a call that ignores it still ends with its answer, and a lease it grants late is the case above.

- **A host that registers Google speech or images without `UseGoogle` fails when it starts.** `UseGoogleSpeech` and `UseGoogleImages` share the authenticated client that `UseGoogle` registers and resolve it when something first uses them, so a host that forgot `UseGoogle` started, and `GET /api/voice/providers` then answered `500` for every provider with an `InvalidOperationException` that named an internal type (`GoogleModelProvider`). A start-up check (an options validator registered with `ValidateOnStart`) now fails the host with `UseGoogleSpeech needs the Google provider, and UseGoogle(...) was not called. Add UseGoogle(...) to the same AddTracon() chain (before or after this call)`. The order of the calls on the chain is still free.
  What to do:
  - **Add `UseGoogle(...)` to the chain** of a host that now fails to start with this message. A host that never used the speech or the images it registered has to remove the call or add the provider.

- **Breaking: a retention policy, a job schedule, an inbound trigger and a webhook subscription built in code without `Enabled` are off, and the console forms open them off.** The save requests of the HTTP API already default `enabled` to `false` (a policy deletes rows and the other three start work, so a body that only named the target started it), but the records themselves (`RetentionPolicy`, `JobSchedule`, `InboundTrigger`, `WebhookSubscription`) still defaulted to `true`, so code that built one and said nothing about `Enabled` started it, and the console's retention policy, schedule and trigger forms opened with the box checked. The record defaults are `false` now and those forms open unchecked; the webhook form gained the checkbox it lacked (it sent `true` on its own) and opens unchecked. A quota stays on by default.
  What to do:
  - **If your code builds one of these records and expects it to run, set `Enabled = true`.** A record read from a store is not touched: the value stored is the value read.
  - **A test that saves a webhook subscription and expects the publisher to deliver it** needs `Enabled = true`; `FindForEventAsync` returns only enabled subscriptions.

- **A repeated single-answer request follows a job that runs its run a second time under the same id.** With workflow recovery off, a queued answer whose first attempt ended is leased again and runs the same run id: the row goes back to `Running` and its events continue the sequence. The stream that follows the answer had read the run to its end and then waited for a continuation run that never comes, so it ended with `done` without a word of the second attempt. It now looks for events it has not written (and for a row that is running again) while the job is unfinished and reads on from its last event, without announcing a second `run` frame.
  What to do:
  - **Nothing.** A client that followed such a request now receives the second attempt's events before `done`.

- **A single-answer request is no longer locked by a run row the server could not close.** A streamed answer opens the run's row before the engine takes over; when the engine fails first, the endpoint closes that row. A store error in that close escaped after the response headers had been sent, so the caller got an exception for an answer the server had already refused. It is now logged (`Run … opened for a streamed answer that never started, could not be closed`) and the response ends with its `error` frame. A queued answer whose job ended while its run stayed `Queued` (a close that failed) made every repeat of the same answer follow that run for ever; a repeat now closes such a run as `Failed` and starts the work again.
  What to do:
  - **Nothing.** A run row left `Queued` by a failed close is `Failed` after the next repeat of its answer.

- **An interrupted run whose agent cannot be continued is refused before a continuation exists.** The reconciler queued a continuation for any root agent run it had closed, and the continuation job then refused agents with skills, callable sub-agents, agent extensions or a session workspace (their calls do not pass through the tool playback a continuation relies on) and agents with no stored definition. The refusal came after a `Queued` placeholder run had been opened, so `GET /api/runs` listed an extra `Failed` run that never started, and the interrupted run itself learned nothing. The reconciler now reads the definition and applies the same rules first: no second run is opened and the interrupted run gets a `RunContinuationBlocked` event that names the agent and the reason. The job still applies the rules to a job queued earlier or by hand, and the parameters check (it needs the recorded input) stays in the job.
  What to do:
  - **Nothing.** A filter that expected a `Failed` continuation row for these agents finds the `RunContinuationBlocked` event on the interrupted run instead.

- **A refusal Tracon raises as a plain `TraconException` is no longer filed as a timeout or a rate limit because its message contains those words.** The default error classifier reads the words "timed out" and "rate limit" (and `429`) from the message of an error that has no stable identity, and the message of a Tracon refusal names what it is about: `Agent 'timeout-bot' has no persistent definition` was classified `Timeout`. A workflow node's retry policy treats `Timeout` and `RateLimited` as worth another try, so such a refusal was retried although it could never succeed, and the `GET /api/stats` bucket of timeouts counted it. For an error whose type is exactly `Tracon.TraconException`, the type decides and those three words in the message do not; the quota and tool patterns still read the message, and every error with a stable identity (the timeout and rate-limit exceptions among them) keeps its class.
  What to do:
  - **Nothing, unless a dashboard or an alert counted a plain `TraconException` as a timeout or a rate limit.** It is `Unknown` (or `ToolError` or `QuotaExceeded` when the message says tool or quota) from this version on; a row written before keeps its class.

- **A filtered or cut-off answer that a fallback model gave is reported once, in the fallback's name.** A fallback model is built through the same pipeline as the primary, so it judges its own answer (a content filter, an output cut off) and writes the `tracon.output.filtered` or `tracon.output.truncated` run event naming itself. The detector outside the fallback chain then saw the same answer and judged it again as the primary, so the run held a second event whose `provider` was the model that had failed. The chain now marks an answer a fallback gave and the outer detector leaves it alone. An answer the primary gave is judged once, as before; the error a fallback's empty filtered answer raises is unchanged.
  What to do:
  - **Nothing, unless a dashboard counted the second event.** A run that fell back and was filtered or cut off holds one event now, not two.

- **Two uploads of the same source to the PostgreSQL knowledge store no longer fail on its unique key.** `PgVectorSearchStore.UpsertAsync` deletes the source's chunks and inserts its own in one transaction. Two uploads of one source at once both deleted what they could see and then inserted the same `(tenant, collection, source, chunk index)` keys, so the second to commit failed with `23505` and the caller got an exception for a valid upload. The upload now takes a transaction-scoped advisory lock on the source, so the second waits for the first and replaces it; another source is not affected. The transaction also runs through the same store context as the other stores, so a deadlock victim is run again whole.
  What to do:
  - **Nothing.** A host that caught the unique violation and uploaded again can drop that code. The constructor of `PgVectorSearchStore` is internal.

- **The schedule, inbound trigger and skill a SQL store returns from a save are the rows it stored.** `PUT /api/schedules/{name}`, `PUT /api/triggers/{name}` and `PUT /api/skills/{name}` answered with the record the caller sent, with only the id and the creation time taken from the row. The text and the times could differ from the `GET` that follows: U+0000 is stored as U+FFFD, PostgreSQL keeps microseconds, and a `jsonb` payload or parameter schema loses its spaces. The schedule and the trigger statements now return the whole row, and the skill's resources and scripts are read back in the transaction that wrote them, so the response and the next `GET` agree. The stores of the other write paths already did this.
  What to do:
  - **Nothing, unless a client compares the body of a save with what it sent.** It sees the stored text and times now. The new cases `JobScheduleStoreContract.The_saved_schedule_is_the_schedule_a_read_reports`, `InboundTriggerStoreContract.The_saved_trigger_is_the_trigger_a_read_reports` and `AgentSkillStoreContract.The_saved_skill_is_the_skill_a_read_reports` apply to a custom store: the record it returns from a save must be the record it reads.

- **In memory, two callers that add the same approval rule at once keep one rule, and a checkpoint is no longer lost to a delete of its session.** `InMemoryToolApprovalRuleStore.AddAsync` looked for an equal rule and then added, so two simultaneous "do not ask again" answers could both find none and keep two rules. The look and the add are now one step, as the unique key of the SQL stores makes them. `InMemoryWorkflowCheckpointStore.CreateAsync` could add a checkpoint to the list of a session that a delete had just removed, and answer success for a checkpoint that nobody could read; it now starts again on the list that is there, and a delete counts the checkpoints it removed under the list's lock. `InMemoryJobStore.EnqueueAsync` publishes the job and its items together.
  What to do:
  - **Nothing.** The SQL stores were not affected.

- **A webhook subscription that a failed delivery switched off is reported in the log even when the write's answer was lost on the way back.** The delivery that reaches the failure threshold asks the store to count it, and the store answers whether this call switched the subscription off. When the call committed and the connection dropped before the answer arrived, the write was tried again, the store found the subscription off already and answered `false`, and the `Webhook subscription '…' was disabled` warning was never written. After a write that threw once, the handler now reads the subscription back and writes the warning when it is disabled. The failure counter can still be counted twice in that case (the second try is a second count); that part is unchanged.
  What to do:
  - **Nothing.** A log alert on that warning now fires in the case it missed.

- **In memory and on SQLite a run that keeps its heartbeat is not closed as orphaned because the wall clock stepped forward.** The heartbeat was stamped with the wall clock and aged with the wall clock, so a clock moved ahead by a time service or a resumed virtual machine made every beating run look older than the threshold, and the next orphan pass closed it `Failed`. It is now stamped and aged on the reading a step of the wall clock does not move, the same one the lease stores already use. A run that never beat is still aged by its start time on the wall clock, because that time belongs to the run's own record. PostgreSQL and SQL Server are unchanged: they read the database server's clock.
  What to do:
  - **A test that expires a heartbeat by advancing a fake `TimeProvider` has to advance the monotonic reading (`GetTimestamp`) as well as `GetUtcNow`**; `Microsoft.Extensions.Time.Testing.FakeTimeProvider` does. A fake that moves only `GetUtcNow` no longer ages a heartbeat.
  - **Nothing else.** A custom `IRunStore` is not affected; the dialect types are internal.

- **The two events of a tool call in a run that does not stream carry the time the call ran, and a failed run's calls are laid out by the run clock.** A run that does not stream reads its tool calls from the messages of the answer, after the calls are over, so the `ToolInvoking` and `ToolInvoked` events of a call were both stamped at the moment they were written and showed no duration, while the row of the call already carried the real one. The two events now take the time the tool chain noted (the same time as the row). A run that streams is unchanged: it stamps each event as the content arrives. The calls a run that failed or was cancelled had made are written when the run closes, and their order was read from wall-clock times, so a wall clock corrected backwards between two calls wrote the second call first. The order now comes from the run clock, which does not go backwards; the `timestamp` of an event is still a wall-clock label, and the order of the events is their sequence number.
  What to do:
  - **Nothing, unless you compute a duration from the two events.** It is now the real duration of the call. An event's timestamp can be earlier than the timestamp of an event with a lower sequence number written beside it, as it already could for a call the ledger wrote after a failure.

- **A model judge whose model rejects sampling stops the host at start.** `AddModelRunJudge` and `AddEvaluatorJudge` with options take a `ModelBinding`, and the binding could set `Temperature` or `TopP` on a model whose catalog entry says it rejects sampling; the host started and the judge failed on its first sampled run with the provider's `400`, so the scores stopped. The same rule an agent definition has now applies to the judge, and a binding that breaks it fails `ValidateOnStart` with the model named.
  What to do:
  - **If a host fails at start with `ModelRunJudgeOptions.Model sets Temperature or TopP`**, remove the two fields from the judge's binding. A judge that never set them, or one on a model the catalog does not mark as rejecting sampling, is not affected.

- **The time limit of a sub-agent call runs on the `TimeProvider` registered in the container.** The limit a workflow step or a sub-agent call puts on its child, and the hard cutoff behind it, were armed on the real clock whatever `TimeProvider` the host registered. They now follow the registered one, as the rest of Tracon's timers do.
  What to do:
  - **Nothing, unless you registered a `FakeTimeProvider`** (a test host, usually) and relied on the real clock to end a slow child. Advance the registered clock past the limit instead.

- **A run that fails before it starts records the same error type and class as one that failed while running.** A queued agent run, a continuation, an approval resume, a workflow recovery and the reconciliation pass close a row that never started, and they wrote the short CLR name of the exception (`TraconTenantProviderRefusedException`) as `error.type` and no class, so `GET /api/runs?errorType=tenant_provider_refused` and the `Unknown` bucket of the statistics told the wrong story. They now write what every other path writes: the `ErrorType` of a Tracon exception, the full name of any other, and the class and fingerprint of the built-in classifier.
  What to do:
  - **A filter or an alert that matches `error.type` on those rows** by the short name (`InvalidOperationException`) matches the full name (`System.InvalidOperationException`) from this version on; a row written before keeps the old value.

- **A response-cache read that fails is counted as `error`, not as `miss`.** The `tracon.model.cache` counter tagged a lookup whose read of the distributed cache threw as `miss`, so an unreachable cache store looked like a cold cache and moved a hit-ratio dashboard the same way a miss does. `tracon.model.cache.result` now also takes the value `error`; the call still goes on to the model, as before.
  What to do:
  - **A panel or alert that divides `hit` by all lookups** now sees fewer lookups when the store is down. Add `error` to the denominator if you want it counted, or alert on it by itself.

- **The run row of an MCP task carries the user and labels of the request that created it.** `UseMcpServer` with `EnableTasks` opens a queued row for the task inside the request, and that row had neither. A task that the server turned away before its agent started (an approval-requiring tool, for one) never got them later, so `GET /api/runs` filtered by `userId` or a label did not list it. The row now takes the attribution the request resolved, through the same reader the other queued rows use.
  What to do:
  - **Nothing.** A task whose agent ran keeps the user and labels the run recorded.

- **A queued continuation of an interrupted run carries the user and labels of the run it continues.** The recovery pass opens a queued row for the continuation before a worker takes the job, and that row had neither, so `GET /api/runs` filtered by `userId` or a label did not list it while it waited, nor when it closed without ever running. The worker already recorded both once the run started; the queued row now says so from the start.
  What to do:
  - **Nothing.** A continuation that already ran keeps the user and labels the worker wrote.

- **The in-memory run store takes a group of events whose tenant differs only in letter case as one group.** `AppendEventsAsync` compared the tenant of each event as written, so a group that spelled one tenant two ways (`Tenant-A`, `tenant-a`) was refused as mixed tenants, while the SQLite, PostgreSQL and SQL Server stores fold the tenant first and wrote it. The in-memory store now folds the tenant the same way; a group of two different tenants is still refused. The run writer stamps one tenant on a group, so a host that records through Tracon is not affected.
  What to do:
  - **Nothing, unless you wrote an `IRunStore`.** A store that overrides `AppendEventsAsync` and compares the tenants of the events as written must fold them (`AmbientTenantScope.Normalize`). New contract test, which a store that compares them as written fails: `RunStoreContract.AppendEventsAsync_takes_tenant_ids_that_differ_only_in_letter_case_as_one_tenant`.

- **The run page's thumbs and comment box wait for the run's scores.** The feedback control of the embedded console took a click before the list of the run's scores had come back, so it did not know the reviewer's own row: a thumb pressed in that window added a second `Binary` score where it should have removed the first. The two thumbs and the comment box are now disabled until the list has loaded.
  What to do:
  - **Nothing.** The control is part of the console that `Tracon.UI` embeds; a host that talks to the API with `@tracon/client` is not affected. A run that already carries duplicate scores keeps them; remove the extra rows through the feedback endpoint.

- **`Tracon.Cli` carries the notices of the packages it bundles.** The `tracon` tool ships its whole publish output: Npgsql, `Microsoft.Data.SqlClient`, SQLitePCLRaw, Google.Protobuf and
  the Microsoft libraries beneath them travelled inside the package as assemblies and native libraries, without the package that held their licence. `THIRD-PARTY-NOTICES.txt` now sits at the
  package root with the licence text of every one of them (MIT, BSD-3-Clause, Apache-2.0, the PostgreSQL licence, and the SQL Server network library's own terms). The release build derives it
  from the tool's own dependency manifest and fails when a package is added to the tool without its notice.
  What to do:
  - **Nothing.** A licence scanner that read the tool package as "MIT, with unnamed binaries" now finds the licence of each binary.

- **A rate limit counter store that keeps rows removes the windows that are over, and the SQL providers do.** `SqlRateLimitCounterStore` kept one row per partition and nothing deleted it. The partition key carries the tenant, so an installation that accepts any tenant identifier let a caller add a permanent row for each one it made up; the in-memory store already removed its entry when the window was over. `IRateLimitCounterStore` gets `RemoveEndedWindowsAsync`, a default member that removes nothing, so a store of yours keeps compiling. `DeploymentRateLimiter` asks for it about once per longest window (at least a minute) with the time minus that window, and a failure never fails the request that triggered it. The three SQL dialects delete the rows whose window started strictly before the cutoff.
  What to do:
  - **Nothing, unless you wrote an `IRateLimitCounterStore` that keeps rows.** Override `RemoveEndedWindowsAsync` to delete the rows whose window started before the cutoff and return how many it removed, and return `true` from `RemovesEndedWindows` in your contract class to run the three new cases: `RateLimitCounterStoreContract.A_window_that_started_before_the_cutoff_is_removed_and_its_partition_counts_from_one_again`, `RateLimitCounterStoreContract.A_window_that_started_at_the_cutoff_or_later_keeps_its_count` and `RateLimitCounterStoreContract.A_removal_leaves_the_other_partitions_alone_and_removing_nothing_reports_zero`.
  - **If you run a SQL provider, expect the rate limit table to stop growing:** the limiter removes the rows of windows that have ended about once per longest window, and the first removal deletes what had piled up before the upgrade.

- **Dependencies move to the newest releases of the runtime stack.** Microsoft Agent Framework `1.26.0` to `1.28.0` (Hosting `1.28.0-preview.261106.1`, Hosting.OpenAI `1.28.0-alpha.261106.1`, `A2A.AspNetCore`
  `1.0.0-preview4`), `ModelContextProtocol` `2.3.0` to `2.4.0`, the .NET 10 platform packages `10.0.14` to `10.0.15`, `Anthropic` `13.3.0` to `13.8.0`, `Google.GenAI` `1.27.0` to `2.1.0` (a major), `Azure.Core` `1.64.0` to `1.65.0`, `Microsoft.Data.SqlClient` `7.1.1` to `7.1.2` and `Microsoft.ML.Tokenizers` `2.0.1` to `3.0.0` (a major). `OpenAI` stays at `2.14.0` and `Microsoft.Extensions.AI` stays at
  `10.11.0`: its 11.0 release belongs to .NET 11 (on `net10.0` it asks for the 11.0 platform packages) and Agent Framework 1.28 still stands on 10.11. A project that references `Microsoft.Extensions.AI` 11.0.0 next to the
  Tracon packages restores, starts, and runs an Agent Framework agent turn over a chat client written against it, which the package tests now keep. `Tracon.SqlServer` no longer references `System.Security.Cryptography.Pkcs` itself: SqlClient 7.1.2 pulls a patched one (`9.0.21`).
  What to do:
  - **Raise your own `Microsoft.Agents.AI*` references to 1.28.0 or later.** `Tracon.AspNetCore` is built against the 1.28 Hosting packages, and a host that keeps a 1.26 Hosting package fails to restore (`NU1608`/`NU1107`).
  - **A project that references `Google.GenAI` 1.x directly moves to 2.1.0 or later, and one that references `Microsoft.ML.Tokenizers` 2.x moves to 3.0.0 or later.** The floors of `Tracon.Google` and `Tracon.Core` rose with them.
  - **Do not raise `OpenAI` to 2.15.0 yet.** 2.15.0 changed the return type of `ResponsesClient.CreateResponseStreamingAsync`, and `Microsoft.Extensions.AI.OpenAI` (10.11.0 and 11.0.0, the newest) calls the old one: the `openai-responses` provider then fails at its first streamed call with a `MissingMethodException` (measured). Tracon declares no upper bound, so restore does not stop you.
  - **Nothing else, for the same behavior.** The measurements behind each version are in the entries below.

- **A workflow's span is named `invoke_workflow <workflow name>`, and a workflow's executor input and output are never written.** Agent Framework 1.28 renamed `workflow_invoke` and tags the span with `gen_ai.operation.name`
  and `gen_ai.workflow.name`; it also stopped writing `executor.input` and `executor.output` whatever the telemetry option says (the option is obsolete). A stored workflow keeps its `workflow.session` and
  `executor.process <step>` spans.
  What to do:
  - **A dashboard, an alert or a trace query that matches the span name `workflow_invoke` matches the name that starts with `invoke_workflow` instead.**
  - **Nothing for the content setting.** `RecordSensitiveData` still drops the two keys, and a store that kept the executor payloads of an earlier run keeps them.

- **A call to an Anthropic model that thinks records its thinking tokens as reasoning tokens.** Anthropic SDK 13.8 reads `output_tokens_details.thinking_tokens` of the response into the usage, where 13.3 left it empty. The run's
  `usage.reasoningTokens` is now filled for such a call (it is part of `usage.outputTokens`, as the API reports it, not an addition to it). The cost does not change: Tracon prices the output tokens it was told about and does not
  price the reasoning counter separately.
  What to do:
  - **Nothing, unless you added `reasoningTokens` to `outputTokens` yourself.** A report that did so counts the thinking twice from now on.

- **An Anthropic structured response whose JSON schema names no required property is now held to the schema.** Anthropic SDK 13.3 sent a response format's schema only when it held both `properties` and a `required` array, so a schema with
  nothing required went out as plain text. 13.8 sends it whenever there are properties.
  What to do:
  - **Nothing, unless an agent relied on the answer not being constrained.** The request carries the schema as `output_config.format`, as it does for a schema that names a required property.

- **An MCP server whose authorization server publishes no metadata cannot be authorized.** ModelContextProtocol 2.4 fails the authorization before it asks for a code when the authorization server metadata cannot be
  discovered, where 2.3 fell back to the 2025-03-26 default endpoints (`/authorize` and `/token`). The fallback exists behind a process-wide switch that is off, and Tracon does not turn it on. A metadata document that names no `S256`
  was refused before and still is.
  What to do:
  - **Make the authorization server publish its metadata** (RFC 8414 or OpenID Connect discovery), with `code_challenge_methods_supported` that includes `S256`. A server that already does is not affected.

- **A Magentic workflow that waits for plan review ignores an ordinary turn and says so with a warning event.** Agent Framework 1.28 also refuses a plan review answer that arrives when the orchestrator is not waiting for one
  (`InvalidOperationException`). A checkpoint taken before the upgrade resumes in the state it was in.
  What to do:
  - **Nothing.** Tracon answers a plan review only for a request that is pending.

## [1.0.0-preview.11] - 2026-11-11

This release moves every package to the MIT licence and changes the error body of the OpenAI-compatible routes for the refusals that come before a route's own code. It also closes two gaps: a quota period that could end before the instant it was asked about, and a job store call that could hold a worker's slot for ever. One shipped store contract test no longer fails a correct store now and then. Only the error body of those refusals changes the shape of a response; no public .NET type is removed.

- **Every package is MIT.** From this version on, all NuGet packages and `@tracon/client` on npm ship under the MIT licence. The `.nuspec` declares
  `<license type="expression">MIT</license>` instead of `<license type="file">`, no package asks for licence acceptance on restore, and `LICENSE.md` at the package root is
  the MIT text. `LICENSE-MIT.md` is gone; there is one licence file. `1.0.0-preview.10` and earlier keep the PolyForm Small Business 1.0.0 terms they shipped with.
  What to do:
  - **Nothing.** A licence scanner that held a PolyForm package for review now reads `MIT`.

- **The OpenAI-compatible routes answer every refusal in the OpenAI error shape, not as `application/problem+json`.** `POST /v1/chat/completions`, `POST /v1/responses` and
  the `/v1/conversations` routes already answered a refused role and their own errors as `{"error":{"message":…,"type":…}}`, which is what the OpenAI SDKs parse and what the
  published document lists for them. The refusals that come before the route's own code did not: an API key that is unknown, expired or lacks the scope of the route (`401`,
  `403`), a malformed or rejected tenant (`400`, `403`), an `Idempotency-Key` the route cannot honour (`400`, `409`, `422`, `501`), a request over the rate limit (`429`), a store
  that cannot answer or refused a value (`503`, `400`), a blank path value (`404`) and a malformed body (`400`) came back as `ProblemDetails`. They now come back as an OpenAI
  error with the types `authentication_error`, `permission_error`, `invalid_request_error`, `not_found_error`, `rate_limit_error` and `service_unavailable`. The status code and the
  `Retry-After` and `WWW-Authenticate` headers are unchanged, and the native `/api` routes still answer `ProblemDetails`.
  What to do:
  - **Nothing, if the client is an OpenAI SDK.** It reads this shape already.
  - **A client that matched `application/problem+json` or the `title` of a refusal from these routes reads `error.type` and `error.message` instead.**

- **A quota period can no longer end before the instant it was asked about.** In a time zone whose rule set the clock back just after midnight, the last hour of a date is on the clock twice
  and the next midnight falls between the two passes. A request in the second pass was already past the earlier midnight, so the `Retry-After` header and the `ResetsAt` field of the refusal
  came out zero or negative. They now name the next instant the zone puts on the next date. A request in the first pass still ends at the earlier midnight, and a counter is still never
  written to the wrong date. Across 1990 to 2040 only `America/St_Johns` and `America/Goose_Bay` (a change at 00:01 until 2010) and `America/Moncton` (until 2006) had such a rule.
  What to do:
  - **Nothing.** The case shows for an instant from the years those zones used the rule, and for a custom `TimeZoneInfo` that sets the clock back after midnight.

- **A job worker bounds the store calls it makes before it starts renewing a lease.** Until the renewal starts nothing keeps the lease alive, and a call to `IJobStore` that never answered held the
  worker's slot for ever while the job went back to another worker. The call that marks the job running, the status read, the item listing and the call that fails a job without running it now
  get one `TraconSchedulingOptions.LeaseDuration` each. The same budget applies to the item report and the cancel check of a running handler, to the read of the outcome and to the read after a
  refused renewal; the calls that close a job already had it.
  What to do:
  - **Nothing, unless your own `IJobStore` can take longer than `LeaseDuration` to answer one of these calls.** A call that exceeds the budget ends the wait with a `TimeoutException` that the
    worker counts as any other store error, and the call is cancelled through the token it was given, as the closing calls already were. Raise `LeaseDuration` or make the store answer sooner.

- **The run store contract no longer expects a store clock that steps by less than a millisecond.** `RunStoreContract.ClaimOrphanedRunsAsync_takes_only_a_threshold_inside_the_range` claimed a run
  once with the shortest threshold (one millisecond) and expected it back. A database clock moves in steps (SQL Server's UTC clock on Linux steps about four milliseconds), so the mark of a run
  started a moment before had not always been passed yet, and a correct store failed the test now and then: 12 to 23 percent of repeated runs on a local SQL Server 2025 and 2022. The test now asks
  again until the clock has passed the threshold, for at most ten seconds.
  What to do:
  - **Nothing.** A store that passed the test passes it now. A store whose clock never moves past the mark fails it after ten seconds instead of at once.

## [1.0.0-preview.10] - 2026-11-11

This release is small. Hosts that register their own `TimeProvider` get that clock for the waits that used the system clock, and `@tracon/client` tells `onUnauthorized` which token the refused request carried, which fixes a console that dropped a token it had just been given. Neither breaks source.

- **`@tracon/client`: `onUnauthorized` now receives the token the refused request carried, and the console no longer drops a token it has just been given.** The callback is called with
  `{ token }`, where `token` is the bearer token of the request the server answered 401 (`null` when the request carried none). The console sends one request without a token on load
  and is answered 401 by design; on a slow machine that answer arrived after the user had entered a token, and the console threw the new token away and said the server rejected it.
  What to do:
  - **Nothing, unless you use `onUnauthorized` to drop a stored token.** A callback that takes no argument still compiles and runs as before. Drop the stored token only when it
    equals `token`, so a late answer to an older request does not remove the token that is current.

- **A host that registers its own `TimeProvider` now gets that clock for waits that used the system clock.** The wait between two tries of the OpenAI, Azure OpenAI and Anthropic clients
  (a `Retry-After` date is read against it too), the poll of the run-event and the workflow follow streams, the pause between retention batches, the retry of an MCP or A2A tool
  catalog listing, a tool's timeout, and the MCP connection and catalog limits all run on it.
  What to do:
  - **Nothing, unless the registered `TimeProvider` only moves when told to.** With `TimeProvider.System` (the default) nothing changes. A host or a test that registers a clock it
    advances by hand must advance it for these waits to end. The Anthropic client library sleeps on the system clock and does not follow it.

- **The Aspire guide pins Aspire `13.6.5`.** The guide and the sample showed `13.6.4`, which carries a high severity advisory (GHSA-f7vh-h5g3-7jrh). Aspire is not part of any Tracon package.
  What to do:
  - **If you copied the AppHost project from the guide, move `Aspire.AppHost.Sdk` and `Aspire.Hosting.PostgreSQL` to `13.6.5`.**

## [1.0.0-preview.8] - 2026-11-08

This release hardens the run store and the leases that several nodes share, prices a prompt-cache write as the fourth term of a run's cost, and gives a deployment
more controls before the surface freezes: an audit chain that can be signed, a rate limit that holds for the whole deployment, a tool policy for each tenant, bounded
caches, and MCP OAuth on two instances. On SQL Server the identifiers a client chooses, the name of a definition and the name of a lease owner are compared by their
characters, as they already were on PostgreSQL and SQLite. A host answers its first request faster, and a streamed reply is written to the store in groups. Every
package now targets `net10.0` only. The release adds migrations to every SQL provider and breaks source in several places, and a database that applied any earlier
preview migration refuses to start: read Upgrading from 1.0.0-preview.6 first.

### Upgrading from 1.0.0-preview.6

- **Migrations.** PostgreSQL `0066`–`0070`, SQL Server `0054`–`0063` and SQLite `0053`–`0058`, and a second migration (a third on SQLite) for the optional read views.
  With `AutoApplyMigrations` (the default) they run at startup. The SQL Server migrations from `0059` on change the collation of the columns that hold an identifier a client
  chooses and close their tables to reads and writes while they run; the entries below say what each migration touches and how long it took.
- **A database that applied any earlier preview migration refuses to start.** The checksum of 177 migration files changed; only comments did. A preview line has no upgrade
  path for stored data between previews: recreate the database (see the entry below).
- **Every package targets `net10.0` only.** A project on `net8.0` or `net9.0` cannot restore this release; `1.0.0-preview.6` is the last one that carries them.

- **A host answers its first request faster, and a host with the rate limit off no longer wakes up ten times a second.** Measured on a bare host (Apple M1 Pro, Release): the first HTTP request after a start fell from about 430 ms and 16 MB to about 146 ms and 2.8 MB. The request delegates of the endpoints are now generated when the package is built, where each used to be built by reflection on that first request (a request that answered 404 paid the same cost). A web host with `MapTracon` and the rate limit off, which is the default, also woke the thread pool about 14 times a second while idle; it now wakes about once a second, as a host without Tracon does, because the limiter is built when the first request needs it. `AddTracon()` registers 10 hosted services instead of 21: the start-up checks run in one service, and a background loop that is switched off is not built.
  What to do:
  - **Nothing, unless your code enumerates `IEnumerable<IHostedService>`.** The list is shorter, and the Tracon types in it are internal.
  - **A loop that is switched off is not built, so its dependencies are not resolved at start.** That covers the loops that are off by default (provider health refresh, the quota and queue-depth gauges, run reconciliation and its heartbeat, canary rollback) and the job worker of a host that sets `Scheduling:RunWorker` to `false`. A registration that only a switched-off loop needed no longer fails the start. The quota and queue-depth gauges create their instruments only when they are switched on, so a meter listener sees the instrument names from the start after they are enabled.
  - **The start-up checks run in one service, before any Tracon loop starts, and a check that fails still stops the host.** Four of them (agent sources, tool registrations, the non-persistent storage warning and the missing-guard warning) used to run after the loops had started; a failure of the first two now stops the host before any loop has run. A warning check that throws is logged and does not stop the host.
  - **An enum query parameter the binder rejects (`?bucket=day`) answers `400` with a problem document that names the parameter and lists the members, in every environment.** It was a bare `400` in Production. **Any other nullable query parameter that cannot be read (`?from=garbage`) answers a bare `400` in Development too**, as it always did in Production; Development used to throw and Tracon turned the exception into a problem document. Neither answers `500`.
  - **`POST /api/attachments` with no body answers `415` with a problem document.** A body that is not `multipart/form-data` still answers a bare `415` from the framework's own content type match.
  - **`Tracon.AspNetCore.dll` grows by about 1.1 MB** of generated code.

- **A streamed reply is written to the store behind the stream, in groups, and a process that dies loses the chunks still queued. `IRunStore` gains `AppendEventsAsync`.** Every text chunk of a streamed reply used to be written to the store before the next chunk reached the caller: one connection and one statement for each chunk, and a network between Tracon and the database paid its round trip once for each. A chunk (a reasoning chunk too) is now numbered and handed to every `IRunEventSink` at once, and its store write is queued; the chunks that queue while the previous write is on its way go out together in one `IRunStore.AppendEventsAsync` call, which the SQL stores make one statement. There is no timer and no batch size: a slow store gets larger groups, a fast one smaller. Any other event (a tool call, an approval, a custom event, the end of the run) first waits for the queue and is then written before its own call returns, so the store keeps the order of the sequence numbers; the end of the run writes the queue whichever way the run ends and takes no cancellation from the caller. At most 1,024 chunks (256 K characters) are waiting for the store at a time, the group being written included; past that the stream waits for the store, as before. The end of the run gives up on a store that does not answer within five seconds (one count at the `event` stage). Measured on a real database (a SQLite file; PostgreSQL 18 and SQL Server 2022 in local containers) behind a simulated 2 ms round trip, 400 chunks: the stream was held up 985 ms (SQLite), 2,441 ms (PostgreSQL) and 3,902 ms (SQL Server) before, and 0.9, 1.2 and 0.1 ms now, with every chunk in the store when the run ended (17, 66 and 74 ms in all). On SQLite, 200 chunks as one group cost 6.7 µs and 1.1 KB each, against 76 µs and 7.2 KB written one by one. **The cost:** the text of a reply is recorded in these chunks and nowhere else, so a process that is killed while chunks are queued loses them. With `kill -9` on SQLite, a store that kept up lost 0 or 1 chunk of 115; a store that could not write for 5.5 seconds lost 164 of 200, the text produced while it was stuck. What the store holds is the start of the reply with no gap in the sequence numbers, and reconciliation closes the run as `orphaned`. A group the store refuses is lost whole and turns recording off for that run, as a refused write always did (one count at the `event` stage; the log entry says how many chunks).
  What to do:
  - **A custom `IRunStore` needs nothing.** `AppendEventsAsync` is a default interface method that calls `AppendEventAsync` for each event, in order, so the store pays one call for each chunk as before. Override it to write a group in one call: the events are one run's, carry one tenant, arrive in ascending `Sequence` order and the list is reused after the call returns (do not keep it). `RunStoreContract` gains these cases, which a store that folds a group, loses a field or skips the tenant check fails: `RunStoreContract.AppendEventsAsync_accepts_a_group_far_larger_than_any_statement_parameter_limit`, `RunStoreContract.AppendEventsAsync_cannot_append_to_a_nonexistent_run`, `RunStoreContract.AppendEventsAsync_continues_where_an_earlier_group_and_a_single_event_left_off`, `RunStoreContract.AppendEventsAsync_does_not_write_with_the_wrong_expected_tenant`, `RunStoreContract.AppendEventsAsync_keeps_text_that_looks_like_the_wire_format`, `RunStoreContract.AppendEventsAsync_rejects_a_duplicate_sequence`, `RunStoreContract.AppendEventsAsync_rejects_a_sequence_repeated_inside_the_group`, `RunStoreContract.AppendEventsAsync_stores_a_NUL_character_in_a_text_or_fails_in_neither_direction`, `RunStoreContract.AppendEventsAsync_with_no_event_writes_nothing_and_is_not_an_error`, `RunStoreContract.AppendEventsAsync_without_an_expected_tenant_performs_no_tenant_check`, `RunStoreContract.AppendEventsAsync_writes_every_event_of_the_group_and_keeps_its_fields`. It also gains a `protected virtual bool AppendsEventGroupsAtomically` (default `false`) that a store writing a group whole or not at all overrides to `true` to turn on the half-written-group cases. See [Write your own store](/guides/write-your-own-store/#write-events-in-a-group).
  - **A host that needs every chunk in the store before the stream continues sets `Tracon:RunRecording:WriteDeltasBehind` to `false`.** The cost of one store call for each chunk, and an empty crash window, come back with it. The setting changes nothing when `RecordMessageDeltas` is off.
  - **A custom `IRunEventSink` that reads the run back from the store must not expect to find the chunk it was just given.** A sink is called for a chunk before the store holds it; for every other event the store already has it. `IRunEventSink` says so now.
  - **A custom `IRunStore` is called for a chunk without the caller's execution context**: no ambient tenant (the expected tenant travels on the event, as it always did) and no current `Activity`, so the spans a database driver's instrumentation makes for the write are not children of the run's span.
  - **A test that reads events from a `RunEventWriter` straight after appending a chunk** may not find it until the next other event or `CompleteAsync`: `CompleteAsync` writes the queue first.

- **Breaking, for a custom `IRunStore`: `TouchHeartbeatAsync(IReadOnlyCollection<Guid> runIds, DateTimeOffset at, CancellationToken)` loses the `at` parameter.** The time was a mark on the *caller's* clock; PostgreSQL and SQL Server ignored it (the statement reads the database server's clock), the in-memory store and SQLite wrote it, so the same call stamped with two clocks depending on the store. The store now marks the row with its own clock: the database server's where the database is shared, the `TimeProvider` it was given in one process. Shipped callers (`RunHeartbeatWriter`, the workflow runner) are updated; no other shipped code passed a time.
  What to do: change the signature to `TouchHeartbeatAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken = default)` and mark the rows with your store's own clock; the same clock must age them in `ClaimOrphanedRunsAsync`. `RunStoreContract` calls the new signature.

- **A run that is running is marked as alive in the statement that writes it (PostgreSQL, SQL Server).** `StartRunAsync` wrote a new `Running` row with no heartbeat, and the orphan sweep aged it by `started_at`, which is the clock of the node that started it. A node whose clock was behind the database's by more than `RunReconciliation:OrphanThreshold` (5 minutes by default) had its new run closed as `orphaned` by the first scan, before its heartbeat writer had beaten once. Measured on PostgreSQL 18 and SQL Server 2022, the same on both: a node 301 s, 600 s and 3600 s behind lost the run, and in the two-node acceptance scenario (the node that started the run an hour behind, another node scanning every 200 ms) the scan closed it on both. The row is now born with `heartbeat_at` set by the server's clock when its status is `Running`; a `Queued` row stays unmarked (the job queue owns it) and is marked by the write that makes it `Running`; a mark the row already has is kept. The `COALESCE(heartbeat_at, started_at)` fallback stays for rows an older version wrote, so such a row does not remain `Running` for ever. Nothing migrates.
  What to do: a custom `IRunStore` that ages a `Running` row by `StartedAt` keeps working. `RunStoreContract.ClaimOrphanedRunsAsync_does_not_touch_a_Queued_row_that_has_just_started_running` and `RunStoreContract.StartRunAsync_a_second_time_leaves_the_heartbeat_the_run_already_has` are new; four existing `ClaimOrphanedRunsAsync_*` scenarios no longer rely on a start time ten minutes back to make a run old (a store that marks a run when it starts ages the mark, not the start time): they wait 400 ms and use a 200 ms threshold, so the run is old by the store's own clock. Their `StartedAt` is still ten minutes back, which a store that keeps no mark of its own ages a run by.

- **In memory and on SQLite a lease ends on elapsed time, not on the calendar.** The in-memory job and single-executor lease stores and SQLite wrote the end of a lease as the wall clock plus the duration and compared it with the wall clock again. A wall clock that a time service stepped forward past the lease while its owner kept renewing made a second worker lease the running job (measured with two slots: the job ran twice, `attempt` 2) and made two single-executor guards both believe they were the executor; a clock stepped back kept a lease alive past its span. The end is now the wall clock at start plus the monotonic time that has passed (`SteadyClock`); `scheduled_for`, `started_at` and the end of a retry delay stay on the wall clock, since a job scheduled for a time is ready when the calendar says so. The SQLite migration lock wait is measured the same way. The in-memory job store also applied `scheduled_for` to a job whose lease had ended, as no SQL store does, and kept an abandoned job waiting after a wall clock step back; it now follows the SQL rule. PostgreSQL and SQL Server read the database server's clock and are unchanged.
  What to do: a test that expires a lease by advancing a fake `TimeProvider` has to advance the monotonic reading (`GetTimestamp`) as well as `GetUtcNow`; `Microsoft.Extensions.Time.Testing.FakeTimeProvider` does. A fake that overrides only `GetUtcNow` moves the calendar and leaves the lease alive, so the test that waited for the lease to end now fails. Nothing else changes for a host. A lease row an older process left in a SQLite file is read on the new process's line: an older lease ends at most as much too early or too late as the wall clock stepped between the two starts.

- **A host that registers its own `TimeProvider` gets its clock where a decision or a stamp read the system clock.** `Retry-After` of a quota rejection subtracted the system clock from a reset time the registered clock produced; the idempotency reservation time that the store compares with the one it holds, the pending-authorization window of the MCP OAuth coordinator, and the stamps of the eval and batch job handlers, the workflow answer gate, the approval, trigger and eval endpoints and the audit entries those paths write were the system's. `WallClockSiteTests` now holds every remaining direct read of the wall clock to a named file with its count and its reason, so a new one fails the build of the tests.
  What to do: nothing; a host that registers no clock is unchanged. Rows a host with a fake clock writes now carry that clock's time.

- **A store refuses a lease duration, a retry delay or an orphan threshold outside one range, and the shipped contracts check it.** The four stores answered the same input in two ways. `TryAcquireAsync`, `RenewAsync`, `LeaseAsync`
  and `RenewLeaseAsync` wrote a duration of zero or less (`Timeout.InfiniteTimeSpan` is minus one millisecond, not "never") as a lease that is over at once; half a millisecond was written as zero by PostgreSQL and SQL Server (a lease over at once)
  and kept by the in-memory store and SQLite; PostgreSQL and SQL Server also cut `TimeSpan.MaxValue` to a little over 68 years and held the lease. `ClaimOrphanedRunsAsync` with a threshold of zero or less counted a run that was beating as orphaned (the documentation said it was
  not rejected), and `TimeSpan.MinValue` failed with an `OverflowException` on the SQL stores. A lease, a renewal and an orphan threshold are now from **1 millisecond to `2147483647000` milliseconds** (a little over 68 years: the farthest
  SQL Server's `DATEADD` reaches in whole seconds), and a `retryAfter` is `null` or from zero to the same maximum. Every store throws `ArgumentOutOfRangeException` for anything else, before it looks at the cancellation token and before
  it writes, so a refused call changes no row and spends no attempt. The shipped `RunReconciliation:OrphanThreshold` and `Webhooks:RetryDelays` check the range at startup, and the worker brings a `JobRetryException.RetryAfter` outside it into
  range (a negative delay to "at once", a longer one to the maximum) and logs a warning, so a handler's request is never an error of the store.
  What to do:
  - **Breaking, for a custom `ISingletonLeaseStore`, `IJobStore` or `IRunStore`: refuse the range yourself.** The new cases fail on a store that writes or cuts the value:
    `SingletonLeaseStoreContract.TryAcquireAsync_refuses_a_duration_outside_the_lease_range_and_writes_nothing`, `SingletonLeaseStoreContract.RenewAsync_refuses_a_duration_outside_the_lease_range_and_keeps_the_lease`,
    `SingletonLeaseStoreContract.A_refused_duration_is_reported_before_a_cancelled_token`, `SingletonLeaseStoreContract.The_two_ends_of_the_lease_range_are_accepted`,
    `JobStoreContract.LeaseAsync_refuses_a_duration_outside_the_lease_range_and_spends_no_attempt`, `JobStoreContract.RenewLeaseAsync_refuses_a_duration_outside_the_lease_range_and_keeps_the_lease`,
    `JobStoreContract.ReleaseForRetryAsync_refuses_a_delay_outside_the_retry_range_and_keeps_the_job_leased`, `JobStoreContract.ReleaseForRetryAsync_accepts_every_delay_in_the_retry_range`,
    `JobStoreContract.A_refused_duration_is_reported_before_a_cancelled_token`, `JobStoreContract.The_two_ends_of_the_lease_range_are_accepted`,
    and `RunStoreContract.ClaimOrphanedRunsAsync_takes_only_a_threshold_inside_the_range`. Check the duration first in `TryAcquireAsync`, `RenewAsync`, `LeaseAsync` (`request.LeaseDuration`), `RenewLeaseAsync`, `ReleaseForRetryAsync` (`retryAfter`) and `ClaimOrphanedRunsAsync` (`staleAfter`), and throw
    `ArgumentOutOfRangeException` with the parameter name. The guide [Write your own store](/guides/write-your-own-store/) states the range.
  - **A caller of a store that passes zero, a negative value or `TimeSpan.MaxValue` now gets the exception.** The shipped callers do not: the options validators already refuse zero and below, and the two upper bounds above are new.
    A host that set `RunReconciliation:OrphanThreshold` or an entry of `Webhooks:RetryDelays` above the maximum stops at startup with a message that names the setting.
  - **The worker no longer waits for ever on a lease renewal.** A renewal call that neither returned nor failed (a store call with no command timeout, a network that dropped the answer) held the renewal loop, and the handler kept running
    past the end of its lease while another worker took the job. The worker now waits for each renewal no longer than the time left on the lease it can prove (half a renewal interval at the least, for a renewal that follows a missed one), cancels the call, and tells the handler the lease is lost, as it does when
    renewals fail. Nothing is written for that attempt.

- **A store that leaves a lease on a cancelled job now fails the contract, and the concurrent-writer cases of the shipped contracts hold a store to more races.** `IJobStore.CancelAsync` already
  cleared `LeaseOwner` and `LeaseUntil` on the four built-in stores; a custom store that kept them showed a closed job as one somebody still holds. `JobStoreContract.A_cancelled_job_shows_no_lease_owner_or_end`
  fails such a store (for a leased job and for a running one). The three concurrent-writer cases, `JobStoreContract.Only_one_of_two_concurrent_completions_of_the_same_lease_is_applied`,
  `QuotaStoreContract.Concurrent_increments_lose_no_increment` and `IdempotencyStoreContract.Concurrent_reservation_of_the_same_key_only_one_gets_Reserved`, now release their callers from threads of their own, together,
  and repeat the race many times. Measured on an in-memory store made non-atomic on purpose: the earlier cases failed it in 19 of 20 runs for the completion and in none of 20 for the counter and the key; these fail it in 20 of 20.
  A store that is atomic passes both versions.
  What to do: a custom `IJobStore` clears `LeaseOwner` and `LeaseUntil` in `CancelAsync`, as the built-in stores do; a custom `IQuotaStore` and `IIdempotencyStore` need no change if their writes are atomic.

- **`TraconApiClient.TraconMcpOAuthCallbackAsync` returns `Task<string>` instead of `Task`, and `@tracon/client` types the callback's `200` as `text/html`.** The published document said the OAuth callback answers "200, no content", and a client generated from it returned nothing for an HTML page. The document now lists `text/html`, so the .NET method returns the page as text and the TypeScript operation has `content: { "text/html": string }`. Nothing but the OAuth redirect from the provider calls this operation, so most code is unaffected. What to do: a call that awaited the old `Task` still compiles; read the result only if you want the page.

- **On PostgreSQL and SQL Server a lease ends on the database server's clock, not on the clock of the machine that wrote it.** Every lease row used to carry the instant the writing node computed from its own clock,
  and every node that read it compared it with its own, so two nodes that disagreed about the time disagreed about when a lease ended. Measured on PostgreSQL 18 and SQL Server 2022, with the same result on
  both: a node whose clock ran more than two thirds of the lease ahead (more than 20 seconds, on the 30-second single-executor lease that was measured) took the lease while its owner still held it, and both ran as the executor until the
  owner's next renewal; a node whose clock ran a job lease ahead (five minutes by default) took a job another node was **running**, the owner's renewal and completion were refused, and the job ran twice
  at the same time (a queued agent run, which has one attempt, was failed by the node that took it without running it, so the run that was healthy lost its result). The lease statements now read the server's clock
  (`statement_timestamp()` on PostgreSQL, the UTC clock on SQL Server) for the comparison, for the stamp and for the end of the lease, which is passed as a number of milliseconds. The same clock measures a
  retry delay and decides whether a job is due. SQLite and the in-memory stores keep the clock of the process, as one process is the only place they run in.
  What to do:
  - **Before you roll a deployment that runs two versions, check the clocks of your nodes (NTP), then roll.** For as long as a node of the older version and a node of this version run side by side, a lease the older node wrote
    is read against the server's clock: with a healthy clock on the older node nothing differs, a lease written by an older node whose clock was an hour fast stays live for that hour on the newer nodes, and one written by a node an hour
    behind reads as over at once. Keep that window short.
  - **A node whose clock is wrong no longer takes a lease it should not, and the clocks of your nodes no longer matter for leases.** They still matter for the deployment rate-limit windows, which each instance cuts from its own clock,
    and for the time an instance writes when it queues a job to run at once (a job is due when the server's clock passes it, so an instance that is ahead queues its jobs that much late).
  - **The database server's clock is now the one to keep right.** After a failover to a server whose clock differs, the leases the old server held are read on the new server's clock.
  - **A run that is beating is no longer closed as orphaned by a node whose clock is ahead.** The same shape held for the run heartbeat: the node that runs a run marked `runs.heartbeat_at` with its own clock, and the node that
    closes orphaned runs compared the mark with its own clock minus `OrphanThreshold`. Measured on both servers: a run that kept its heartbeat stayed `Running` with the scanning node 0, 240 and 299 seconds ahead and was closed
    `Failed` (`orphaned`, Infrastructure) with it 301 and 900 seconds ahead, with the defaults (a beat every 30 seconds, a threshold of 5 minutes). On PostgreSQL and SQL Server the mark and the age now both read the database server's clock.
    In memory and on SQLite, which run in one process, the mark and the age both read the registered `TimeProvider` (the system clock when none is registered), so a host that registers its own clock ages a run on it.
    A `Running` row that never sent a heartbeat is still judged by the time its own node wrote when it started.
  - **Breaking, for a custom `IRunStore`: `ClaimOrphanedRunsAsync` takes an age instead of an instant.** `ClaimOrphanedRunsAsync(DateTimeOffset staleBefore, int max, …)` is now `ClaimOrphanedRunsAsync(TimeSpan staleAfter, int max, …)`:
    a store that shares its database between nodes can only measure the age on the clock it marked the heartbeat with. Compute the instant inside the store (`now - staleAfter`). `RunStoreContract` no longer backdates a heartbeat; it lets a
    short age pass in real time. `TouchHeartbeatAsync` keeps its `at`: the in-memory store marks with it, and the SQL stores that share a database ignore it.
  - `TestData.Job()` in `Tracon.Testing.Contracts.Xunit` is due a minute ago instead of now: a job that is due "now" on the test process's clock is not yet due on a database server's clock that runs a few milliseconds behind it.

- **The compiled agent cache holds at most 4096 agents and drops one that is unused for an hour.** It kept one agent for every tenant, agent, definition version and culture for the life
  of the process, so an installation that takes the tenant from a header and lists no `AllowedTenants` let the caller choose how much memory it held: a compiled agent weighs 8.3 KiB with no tools
  and a short instruction and 42 KiB with sixty tools and an 8 KiB instruction (measured; the instruction counts about four bytes per character). An agent that leaves the cache is not
  disposed: a run that holds it keeps using it, and the next run compiles it again, which took 46 to 138 µs and allocated 20 to 66 KiB per agent in the measurement, against the seconds of a model call.
  What to do:
  - **A host with more than 4096 (tenant, agent, definition version, culture) combinations in use at once can raise `Tracon:AgentCache:MaxEntries`.** The default holds 900 entries for a single
    tenant with a hundred agents, three cultures and three live versions of each without reaching it. A cache whose `CompiledAgentCache.Count` sits at the limit all the time is the sign.
  - **`Tracon:AgentCache:IdleLifetime` (one hour) is what removes the entry of a definition version that was saved over.** Raise it for agents that run once a day and must not compile again;
    the value is at most 30 days. The cache has no timer: the check runs while the cache is in use.
  - Nothing else changes: the empty `AllowedTenants` default, the cache key and what a tenant can see are the same.
- **On SQLite, a cost reads back as it was written, and a total, a tree and a quota counter are added exactly.** Seven columns of `runs` were declared `NUMERIC` (`cached_input_cost`, `non_token_cost` and the five unit prices), so SQLite turned the text of a cost into a double and kept 15 digits of it: `999999999.999999` read back as `999999999.99999905`. The addition was the second half of the same fault: `SUM` and `+` read a text column as a double, so the total of three runs of `6765.18`, `99.99` and `0.0008977361` came back `6865.1708977361004`, and a quota counter that added `0.1` and `0.2` kept `0.30000000000000004`, which moves `MaxCost` by the last digit (a counter of `0.7 + 0.1` read `0.79999999999999993`, below a cap of `0.8`). Migration `0058_decimal_columns_as_text` makes the seven columns `TEXT`, like the other cost columns, and two functions that Tracon registers on every SQLite connection it opens (`tracon_decimal_sum`, `tracon_decimal_add`) add as `decimal`. PostgreSQL and SQL Server were exact already and do not change.
  What to do:
  - **Plan the upgrade window.** The migration rewrites `runs` once per column in one transaction, and the table is closed to writes until it commits. Measured on Apple Silicon (SQLite 3.53, a busy machine): 1.9 s over 100 000 runs (with 200 000 run events), 22 s to 30 s over a million runs with two million events, which can exceed the default `CommandTimeoutSeconds` of 30 and is not cut short (SQLite does not stop a running statement; a second process that waits for the lock does give up). Apply it in your own deployment step (`AutoApplyMigrations = false`) before you start the new instances. The file grew by 3 % to 11 % in these measurements (WAL included) until `VACUUM`.
  - **A stored value keeps its 15 significant digits.** SQLite never kept more than 15 digits of a number written into a `NUMERIC` column. A value written with 15 digits or fewer, which is every real cost and price, comes back digit for digit. A value written with more is the 15-digit decimal of the double it had become (`1234567890.1234567890` is `1234567890.12346`). The quota counters the old addition left a float tail on (`0.30000000000000004`, or `3.0e-05` for a small amount) are rounded the same way.
  - **Drop a view or a trigger of your own over one of the seven columns, or over `runs_v1`, before the migration, and create it again after.** SQLite refuses to drop a column that a view names (`error in view … after drop column`), and it refuses to drop a view that another view reads from, which the migration does to `runs_v1` before it builds the view again (`error in view <yours>: no such table: main.<prefix>runs_v1`). In both cases the migration stops, is rolled back and changes nothing.
  - **`runs_v1` is dropped by the migration and built again** when `EnableReadViews` is on (`views` set `0003`). `cached_input_cost` and the five prices are still numbers in the view (cast to `REAL`); `total_cost` is still a `REAL` sum and can differ from `IRunStore` in the last digits. A database that had `EnableReadViews` on and later switched it off loses the view that was left behind.
  - **On SQLite, the data subject export and the retention archive write these seven fields as JSON strings.** Both write a row's columns with one writer, and a text column leaves as a string: `"cached_input_cost": "0.5"` where the export used to say `0.5`. `input_cost`, `output_cost` and `cache_write_cost` were strings on SQLite already; PostgreSQL and SQL Server hold these columns as `numeric` and write numbers, so a reader of the archive that parses the numbers of those two providers has to accept a string from SQLite.
  - **A query of your own that adds these columns adds them as doubles.** `tracon_decimal_sum` exists on the connections Tracon opens, not on yours. A `DbDataSource` you supply through `UseSqlite(o => o.DataSource = …)` keeps working: Tracon puts the functions on the `SqliteConnection` it opens from it (a connection that is not a `SqliteConnection` cannot carry them).

  A custom store keeps its own arithmetic. New contract tests, which a store that adds an amount as a double fails: `RunStoreContract.Every_decimal_a_run_holds_reads_back_digit_for_digit`, `RunStoreContract.Every_cost_total_is_the_exact_sum_of_its_terms`, `QuotaStoreContract.Cost_added_in_small_steps_is_the_exact_sum`, `QuotaStoreContract.Ten_steps_of_a_tenth_add_up_to_one`, `QuotaStoreContract.A_counter_that_reaches_its_cost_cap_reads_as_the_cap` and `QuotaStoreContract.Cost_with_ten_decimals_is_added_without_losing_a_digit`.

- **Hosts that restart on a timer to get memory back can restart less often.** Before this release the telemetry agent of every run stayed in memory, about 7 KiB per run, and a periodic restart (or a memory limit that recycled the container) was the only thing that returned it. Measure the live heap over a day before you lengthen the interval. The telemetry itself is the same: spans, attributes and metrics are not renamed or reshaped.
  - **If you export `gen_ai.client.operation.duration` and `gen_ai.client.token.usage`, do not work around the old leak by disposing the agent.** With the OpenTelemetry SDK 1.20.1 a meter disposed after its run retired its series: each run became a series of its own that held one measurement, and a collection while idle returned none. Measured with a collection after every 20 runs: 20 series of count 1 for disposed meters, one series of count 200 for meters that stay alive. The pool therefore keeps its lanes while the host lives and disposes them when the host stops.
  - A stream your code never disposes (a hand-written `GetAsyncEnumerator` that is dropped without `DisposeAsync`) still holds the lane it took. Use `await foreach`, which disposes it.

- **On SQL Server, the names of definitions are compared by their characters, letter case included. `Support` and `support` are two agents, as they already
  were on PostgreSQL and SQLite.** SQL Server compared them by the collation of the database, and its default ignores case, so saving `support` after `Support`
  replaced the first row without a sign (every definition is written by an upsert), a read by either spelling returned the other's content, and the runs, the
  sessions and the statistics of the two agents were listed and counted as one. Migration `0060_ordinal_definition_names` gives `Latin1_General_BIN2` to the name of every
  definition (agents and their version counters, workflows and their versions, skills with their resources and scripts, eval suites, experiments, inbound triggers,
  schedules, MCP servers, webhook subscriptions) and to every column that repeats an agent, workflow, skill, script or tool name: runs, sessions, conversations, voice
  sessions, workflow requests, quotas and their usage, approval rules and pending approvals, tool invocations, run events, agent files, the target a job, a schedule or a
  trigger names, and the `entity` of an audit entry (`agent:Support`, which the audit list filters on). No value changes and no row is merged: names that were distinct stay distinct. Left alone: provider and tenant names (the library folds those to lower
  case before it stores them), handler and lane names, and the labels a span or a workflow node carries.
  What to do:
  - **Plan the upgrade window.** The migration is one command in one transaction and each table it rebuilds is closed to reads and writes until the whole
    migration commits. Measured in an emulated amd64 container on Apple Silicon (slower than native): 1.3 s over 100 000 runs (with 200 000 run events), and 5.1 s over
    a million runs with 2 million run events, half a million tool invocations and 100 000 sessions of 8 KB each (3.6 s of it the three indexes of `runs`). That is
    inside the default `CommandTimeoutSeconds` of 30; raise it for the run that applies the migration if your storage is slower, or apply it in your own deployment step
    (`AutoApplyMigrations = false`). Apply it before you start the new instances.
  - **A request that spells a name differently from the definition no longer finds it.** `/api/agents/support/run` for an agent saved as `Support` ran it on SQL Server and
    answers `404` now, as it does on the other stores. Call every definition by the spelling it was saved with.
  - **Check the SQL you wrote against these tables.** A comparison of one of these columns with a column of another collation fails with "Cannot resolve the collation
    conflict" (error 468). That includes a join of `runs_v1.agent_name` to a column of your own: write `COLLATE Latin1_General_BIN2` on your side to keep the match exact,
    or `COLLATE DATABASE_DEFAULT` on the view's side to ignore case again. The migration refreshes an existing `runs_v1`. A list ordered by a name now sorts by code point,
    capitals before lowercase letters.
  - SQL Server still ignores trailing spaces in every collation, so `Support` and `Support ` remain one name there.
  - **Drop what you built over these columns before the migration, and build it again after.** An index, a statistic, a schema-bound view, a foreign key or a computed column of your own over one of the columns above stops the migration (`ALTER COLUMN` refuses a column something depends on): the host does not start while `AutoApplyMigrations` is on. Tracon's own objects are rebuilt by the migration.

  A custom store must compare these names by their characters too. New contract tests, which a store that folds case fails:
  `AgentDefinitionStoreContract.Names_that_differ_only_in_case_are_two_definitions`, `WorkflowDefinitionStoreContract.Names_that_differ_only_in_case_are_two_definitions`,
  `AgentSkillStoreContract.Names_that_differ_only_in_case_are_two_skills`, `EvalStoreContract.Names_that_differ_only_in_case_are_two_suites`,
  `ExperimentStoreContract.Names_that_differ_only_in_case_are_two_experiments`, `InboundTriggerStoreContract.Names_that_differ_only_in_case_are_two_triggers`,
  `JobScheduleStoreContract.Names_that_differ_only_in_case_are_two_schedules`, `WebhookStoreContract.Names_that_differ_only_in_case_are_two_subscriptions`,
  `QuotaStoreContract.Agent_names_that_differ_only_in_case_are_two_quotas`, `ToolApprovalRuleStoreContract.Tool_names_that_differ_only_in_case_are_two_rules`,
  `SkillScriptGrantContract.Skill_names_that_differ_only_in_case_are_two_grants`, `McpServerStoreContract.Names_that_differ_only_in_case_are_two_servers`, `ToolInvocationContract.Tool_names_that_differ_only_in_case_are_two_tools_in_the_usage`,
  `RunStoreContract.Runs_of_agent_names_that_differ_only_in_case_are_listed_and_counted_apart` and
  `SessionStoreContract.Sessions_of_agent_names_that_differ_only_in_case_are_listed_apart`. `TenantIsolationContract` gains the protected helper
  `TenantIsolationContract.AssertNamesThatDifferOnlyInCaseAreSeparateRecordsAsync`, which they share.

  A store must also page runs that started at the same instant without repeating or skipping one (`RunStoreContract.Paging_through_runs_that_started_at_the_same_instant_lists_each_run_once`): break a tie on the timestamp with the run id.

- **A custom store must treat a tenant that differs only in letter case as the same tenant.** `Acme`, `acme` and `ACME` were already one tenant in the HTTP layer and in the
  SQL stores, but a store that compared the tenant text as written passed every contract. The contract suite now writes a record under one spelling and reads, lists and
  deletes it under another, both ways round, and a store that does not fold the tenant fails. The tenant is the one identifier that is folded: the names and keys a client
  chooses stay as written (see above). What to do: pass every tenant you write, query or delete with, from a parameter, from `ITenantContext` or from inside a record,
  through `AmbientTenantScope.Normalize`; store the folded value, compare it with a bare `=`, and return it in the records you read back. New contract tests, which a store
  that compares the tenant as written fails: `TenantIsolationContract.Tenant_identifiers_that_differ_only_in_letter_case_are_one_tenant` (every store contract derived from it),
  `SessionStoreContract.A_session_written_under_another_letter_case_is_read_back_with_the_canonical_tenant`,
  `RunStoreContract.A_run_started_under_another_letter_case_is_read_back_with_the_canonical_tenant`,
  `IdempotencyStoreContract.A_tenant_spelled_in_another_letter_case_reaches_the_same_reservation`,
  `RunInputStoreContract.A_tenant_spelled_in_another_letter_case_reads_its_own_input`,
  `WorkflowDefinitionStoreContract.A_definition_written_under_another_spelling_is_read_under_the_canonical_tenant`,
  `AgentDefinitionStoreContract.A_definition_saved_under_another_spelling_is_read_under_the_canonical_tenant`,
  `TenantEgressPolicyStoreContract.A_policy_saved_under_another_spelling_is_returned_and_read_under_the_canonical_tenant`,
  `AttachmentStoreContract.An_attachment_written_under_another_spelling_is_read_under_the_canonical_tenant` and
  `JobStoreContract.Lease_with_a_tenant_cap_counts_two_spellings_of_one_tenant_together`.

- **On SQL Server, the identity of a user, the name of an experiment variant and the actor of an audit entry are compared by their characters, letter case included. `Alice` and `alice` are two users, as they already were on PostgreSQL and SQLite.** SQL Server compared them by the collation of the database, and its default ignores case, so the session list of `bS7` returned the sessions of `Bs7` (state included), while a read of one session by id compared the owner exactly and refused it; the run list and the per-user breakdown merged two people, the arms `A` and `a` of an experiment were one arm, and the audit list filtered by one actor returned the entries of the other. Migration `0061_ordinal_identity_columns` gives `Latin1_General_BIN2` to `sessions.owner_id`, `runs.user_id`, `runs.variant` and `audit_log.actor`. No value changes and no row is merged: none of the four columns is part of a key (three indexes hold them, all filtered and not unique), so two spellings that were two rows stay two rows. Left alone: the owner of a singleton lease, which is the identity of a node that the library writes.
  What to do:
  - **Plan the upgrade window.** The migration is one command in one transaction, and the `runs`, `sessions` and `audit_log` tables are closed to reads and writes until it commits. Measured in an emulated amd64 container on Apple Silicon (slower than native), over rows that carry only their required columns: 0.7 s for 100 000 runs (with 10 000 sessions of 8 KB and 100 000 audit entries), 5.4 s for a million runs (with 100 000 sessions of 8 KB and a million audit entries). That is inside the default `CommandTimeoutSeconds` of 30; raise it for the run that applies the migration if your rows are wider or your storage slower, or apply it in your own deployment step (`AutoApplyMigrations = false`). Apply it before you start the new instances.
  - **Check the SQL you wrote against these columns.** A comparison of one of them with a column of another collation fails with "Cannot resolve the collation conflict" (error 468): write `COLLATE Latin1_General_BIN2` on your side to keep the match exact, or `COLLATE DATABASE_DEFAULT` on the column's side to ignore case again.
  - SQL Server still ignores trailing spaces in every collation, so `Alice` and `Alice ` remain one user there.
  - **Drop what you built over these columns before the migration, and build it again after.** An index, a statistic, a schema-bound view, a foreign key or a computed column of your own over one of the four columns stops the migration (`ALTER COLUMN` refuses a column something depends on): the host does not start while `AutoApplyMigrations` is on. Tracon's own indexes are rebuilt by the migration.

  A custom store must compare these identities by their characters too. New contract tests, which a store that folds case fails: `SessionStoreContract.Owners_that_differ_only_in_letter_case_are_two_owners`, `RunStoreContract.Users_that_differ_only_in_letter_case_are_two_users` and `RunStoreContract.Experiment_results_of_variants_that_differ_only_in_case_are_listed_apart`.

- **On SQL Server, the name of a worker that holds a job lease and the name of a node that holds a singleton lease are compared by their characters, letter case included. `Worker-A` and `worker-a` are two workers, as they already were on PostgreSQL, SQLite and in memory.** SQL Server compared them by the collation of the database, and its default ignores case, so a worker named `worker-a` renewed, started, completed and released the lease of a worker named `Worker-A` (and a node named `node-a` took over, renewed and released the singleton lease of `Node-A`). The name is yours to choose: `JobLeaseRequest.Owner` and the owner passed to `ISingletonLeaseStore.TryAcquireAsync` are public. Migration `0062_ordinal_lease_owner` gives `Latin1_General_BIN2` to `jobs.lease_owner` and `singleton_leases.owner_id`. No value changes and no row is merged: neither column is part of a key, a constraint, an index or a view, and a lease that is running keeps its owner. Trailing blanks still do not count on SQL Server (`w` and `w ` are one owner there). The library's own worker names (`host-pid-guid`) never differ only in case.
  What to do:
  - **Start the new nodes after the migration has been applied.** It changes the column's collation without rewriting a row (measured: 9 to 30 milliseconds for a million jobs on SQL Server 2022), but it takes a schema lock on `jobs` and on `singleton_leases` until the statement ends, and a worker that leases a job waits for it.
  - **Check the SQL you wrote against these columns.** A comparison of `lease_owner` or `owner_id` with a column of another collation fails with "Cannot resolve the collation conflict"; write `COLLATE Latin1_General_BIN2` on your side.

- **Breaking: a provider name of a tenant binding holds only the ASCII letters, the digits, `_`, `.` and `-`.** `TenantProviderBinding.NormalizeProviderName` folds the name to lower case as before and now
  refuses any other character with an `ArgumentException` that names the index and the code point, never the value; every store (in memory, PostgreSQL, SQL Server, SQLite) refuses it on write, on read and on delete, and
  `PUT` and `DELETE /api/tenants/{tenantId}/providers/{provider}` answer `400`. Outside that alphabet the engines disagreed on what one name is: SQL Server's default collation reads a full-width `ｏ` as `o`, so
  `ｏpenai` and `openai` were one binding there and two elsewhere, and the migrations that folded stored names to lower case turned `É` into `é` on SQL Server and left it alone on PostgreSQL. A caller that holds client text asks
  the new `TenantProviderBinding.TryNormalizeProviderName` first and answers the client.
  What to do:
  - **Check the names you pass.** The built-in providers (`openai`, `azure-openai`, `anthropic`, `google` and the like) are inside the alphabet. A provider you registered under a name with a space, an accent or another script has
    to be renamed, in the registration and in every binding, egress policy and agent definition that names it.
  - **A stored binding outside the alphabet is not read any more.** The call that looks it up throws; delete or rename the row before you roll the new version.

- **A tenant identifier holds only ASCII letters, digits, `_`, `.` and `-`; every other character is refused.** `AmbientTenantScope.Normalize`, `AmbientTenantScope.Begin`, the
  tenant an `ITenantContext` returns and every store now throw an `ArgumentException` (the message names the index and the code point of the first character, never the value)
  for a tenant with a space, an accented letter, a full-width letter, `*`, `:`, a control character or anything else outside that set. The HTTP surface already allowed
  nothing else in a header or a claim (`400` and `403`); the management routes that carry a tenant in the path (`/api/tenants/{tenantId}/…`, `/api/tenants/{slug}`) now answer
  `400` for it too, where a `GET` or a `DELETE` used to reach the store, and `POST /api/triggers/{tenantId}/{name}` answers the generic `401` of an unknown trigger. The reason is the
  database: SQL Server compares a tenant column by the collation of the database, which treats an accented letter written as one character and as two (`é` and `e` plus a
  combining accent) and a full-width letter and its plain one as equal, so two tenants were one on SQL Server and two on PostgreSQL, SQLite and in memory, and they shared
  idempotency keys, API keys and runs. Over this alphabet no collation joins two identifiers that differ after the lower-case fold (measured on SQL Server 2019 and 2022, with the
  default collation and with `Turkish_CI_AS`), so the tenant columns stay as they are.
  What to do:
  - **A custom `ITenantContext` returns an identifier of that alphabet.** One that returns the text of a header, a claim or a subdomain as it came fails on the first store call
    with a `500` for a value outside it. Check the text with the new `AmbientTenantScope.TryNormalize(string?, out string?)` (it applies the same rule without throwing) and answer the
    client yourself with `400`. `samples/Tracon.Embedded` shows it.
  - **`TraconOptions.DefaultTenantId` and `TraconTenancyOptions.AllowedTenants` are checked at startup.** An entry outside the alphabet stops the host with an options validation failure.
  - **Rows an earlier release wrote under such a tenant stop the migration runner.** On every start the runner now names the tables that hold a `tenant_id` outside lower-case
    `a-z`, `0-9`, `_`, `.`, `-`, as it already did for capitals; it changes nothing. `*` in `retention_policies` is the default policy of every tenant and is not a finding. Rename the
    tenant, per table, to its ASCII spelling, except in `audit_log`: the tenant of an entry is part of its hash, so a renamed entry fails the chain verification
    (`GET /api/audit/verify` reports it as broken). For that table export the entries of the tenant, then either remove all of them (a chain belongs to one tenant, so the chains of
    the others stay whole) or rename them and accept that the chain of that tenant fails from the first renamed entry; the runner's message says the same. With `AutoApplyMigrations`
    off the runner does not run, so look before you upgrade: a retention run that reads the tenant of such a row (attachments, sessions when a content eraser is registered, and the
    targets whose key holds the tenant) fails on it and records the failure, and it fails again on every run until the row is dealt with (repeat for every table the first query lists):

    ```sql
    -- PostgreSQL
    SELECT table_name FROM information_schema.columns WHERE table_schema = 'tracon' AND column_name = 'tenant_id';
    SELECT count(*) FROM tracon.runs WHERE tenant_id COLLATE "C" ~ '[^a-z0-9_.-]';
    -- SQL Server
    SELECT t.name FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id WHERE SCHEMA_NAME(t.schema_id) = N'tracon' AND c.name = N'tenant_id';
    SELECT COUNT(*) FROM tracon.runs WHERE tenant_id COLLATE Latin1_General_BIN2 LIKE N'%[^-a-z0-9_.]%';
    -- SQLite (the tables carry the prefix, `tracon_` by default)
    SELECT m.name FROM sqlite_master m JOIN pragma_table_info(m.name) p WHERE m.type = 'table' AND p.name = 'tenant_id';
    SELECT count(*) FROM tracon_runs WHERE tenant_id GLOB '*[^a-z0-9_.-]*';
    ```
  - **A custom store gets one more case.** `TenantIsolationContract.Tenant_identifiers_outside_the_allowed_characters_are_refused` (every store contract derived from it) hands the store
    such a tenant and expects an `ArgumentException` on a write and on a read, with nothing written. Passing the tenant through `AmbientTenantScope.Normalize`, as above, is enough.

- **Behavioural breaking change: a JSON request body longer than 8 MiB answers `413`.** Nothing bounded a body before: a 32 MB `message` was read,
  parsed, recorded with its run and echoed, about thirty times its size in memory at once, and only the server's own limit (30 MB on Kestrel,
  written nowhere) stood in front of it. `TraconEndpointOptions.MaxJsonBodyBytes` now bounds every JSON body under the endpoints, 8 MiB by default,
  counted as the bytes arrive so a chunked body, or one whose length lies, stops at it too. The OpenAI-compatible routes answer in their own error
  shape. A file upload keeps its own limit and the MCP, A2A and AG-UI endpoints are not under it. A client that sends a larger JSON body (the
  definition import takes up to 8 MiB by its own limit and is unaffected at the default) raises the option; set a reverse proxy's limit no higher.

- **Behavioural breaking change: `RequireProductionProfile()` asks one more decision, `UnenforcedQuotaOnStoreFailure`.** With quota enforcement on and
  `Tracon:Quotas:AllowOnStoreFailure` at its default of `true`, a run goes ahead when the quota store fails, so a tenant with a spending
  ceiling goes past it for as long as the database is down. That default is deliberate (an outage that stops every run is its own failure), but it was the
  one fail-open default the profile did not name. A host that calls `RequireProductionProfile()` stops at start until it sets
  `Tracon:Quotas:AllowOnStoreFailure` to `false` or accepts the risk by name with `profile.Accept(TraconProductionRisk.UnenforcedQuotaOnStoreFailure)`.
  A host with `Tracon:Quotas:Enabled` off is not asked, and a host that does not call `RequireProductionProfile()` changes nothing.

- **Behavioural breaking change: `RequireProductionProfile()` asks one more decision, `UnauthenticatedLocalOperator`.** A host that calls it and maps the
  endpoints with no `AuthToken` and no `RequireAuthorization(...)` policy stops at start until it sets one or accepts the risk by name. With neither, a request
  that presents no credential is the local operator with full rights. That is right for a caller on the same machine; a reverse proxy that listens on a
  Unix socket and adds no forwarding header makes every remote caller look local, because a connection of that kind has no remote address, and
  nginx in its default form is such a proxy. An API key does not answer the decision: a request without one is still admitted. A host that does not call
  `RequireProductionProfile()` changes nothing. Answer it with `TraconEndpointOptions.AuthToken` or a policy, or `profile.Accept(TraconProductionRisk.UnauthenticatedLocalOperator)`
  when nothing but the machine can reach the endpoints.

- **Behavioural breaking change: `MapTracon` throws on anything that is not the application, and a time span in configuration must be a clock.**
  - `MapTracon` on `app.MapGroup(...)` (or inside `UseEndpoints(...)`) used to succeed and leave the surface half built: the request body limit, the `Idempotency-Key`
    buffering, the CORS answer, the mapping of a malformed body and of an unreachable store to their problem replies and the WebSocket middleware are added to the
    application's pipeline, which a group does not have, so a request with an `Idempotency-Key` failed with `400 Invalid request body` and a body past
    `MaxJsonBodyBytes` was read. It throws an `ArgumentException` now, naming the fix: call it on the application and pass the path as the `prefix` argument
    (`app.MapTracon("/ops/tracon")`). `MapTraconMcpServer`, `MapTraconA2A` and `MapTraconAGUI` on a group say that they need the application, where they used to ask
    for `MapTracon` that had already run.
  - A time span key (37 options, such as `Tracon:Tools:DefaultTimeout`) is read as `[days.]hh:mm:ss`, with an optional fraction and sign: `00:00:30`, `1.00:00:00`,
    `00:00:00.250`. A bare number and an hour above 23 are refused at start and the message names the key. `TimeSpan.TryParse` read `30` as thirty days and `48:00:00`
    as forty-eight, so a `Tools:DefaultTimeout=30` meant to be seconds was a tool call that could run for a month, and `00:30` was thirty minutes. A key that already
    holds a clock (`00:00:30`, `0:00:30`, `2.12:00:00`) reads as before. A time span in a request body is read the same way, as the schema
    always said (`^-?(\d+\.)?\d{2}:\d{2}:\d{2}(\.\d{1,7})?$`): `"timeout": "30"` on a workflow node and `"runTimeout": "00:30"` are a `400` that names the field,
    where `System.Text.Json` read them as thirty days and thirty minutes (it already refused `"48:00:00"`, now with a message that says what is expected). A value the framework wrote (`00:00:30`, `1.00:00:00`, `49.17:02:47.2950000`) reads
    as before, so an exported definition imports unchanged. A custom `JsonConverter<TimeSpan>` registered through `ConfigureHttpJsonOptions` still wins.

- **Behavioural breaking change: an MCP server's response over 16 MiB fails the call, and its resource and prompt lists are cut.** The SDK reads a response to its end and builds the
  whole message from it: a 20 MB tool result cost about 500 MB of memory before `DefaultMaxOutputBytes` could trim it, and a server nobody controls can send more.
  `Tracon:Mcp:MaxResponseBytes` (16 MiB) now ends a response that passes it with an error that names the option; a body that declares a larger length is refused without being read,
  and a `text/event-stream` response is counted per event, so the stream a client keeps open for notifications has no limit on its total. It applies when a connection is
  opened. Raise it if a server returns a larger answer on purpose. `Tracon:Mcp:MaxResourcesPerServer` (1000) and `Tracon:Mcp:MaxPromptsPerServer` (100) keep the first resources
  and prompts a server lists, as `MaxToolsPerServer` keeps tools; a resource past the limit is not declared, so reading it answers "not declared". A server with more than 1000
  resources raises the first option.

- **Behavioural breaking change: a tool result over 1 MiB is trimmed unless you say otherwise.** `Tracon:Tools:DefaultMaxOutputBytes` defaulted to unlimited so that an
  upgrade never cut output, but a result reaches the model request, the run's tool-call record and the session state whole: a 20 MB result from an MCP server cost about
  1.6 GB of memory. The default is 1 048 576 bytes now. A longer result is replaced by the same JSON envelope any over-limit result gets (`{"truncated": true,
  "omittedBytes": …, "content": …}`), a `ToolOutputTruncated` event is written, and a tool's own `MaxOutputBytes` still wins. A tool that must return more raises the value,
  or sets `DefaultMaxOutputBytes = null` in code for the old behaviour (a configuration key cannot be `null`: write a large number there). The MCP client still reads a
  server's whole answer before the limit trims it.

- **Behavioural breaking change: an agent that carries more than 128 tools does not compile.** Every tool's definition goes into every model request: 5 000 tools put about
  690 KB of definitions into each one, and OpenAI refuses a request with more than 128. `Tracon:Tools:MaxToolsPerAgent` (128) bounds what the model would be sent (the
  tools the definition selects, the vector search tool and the sub-agent tools); an agent over it fails with an error that names the count and the option, and a run of it
  answers `400`. Raise the option for a provider that accepts more. The value must be at least 1.

- **Behavioural breaking change: `PUT /api/workflows/{name}` refuses a sequential chain that no run could finish.** A chain takes one super-step for each of its steps
  (one more when it is written as `agentNames`), and `Tracon:Workflows:MaxSuperSteps` is 100. A chain of 2 000 steps was saved with a `200` and every run of it ended
  `Failed` at the limit after 11 to 23 seconds; it is a `400` that names the longest chain that fits now. The rollback of a workflow and the definition import apply the same
  rule. A workflow written in code is not checked when it is registered. Shorten the chain, split it into two workflows, or raise `MaxSuperSteps`. The other patterns are not
  counted: they reach the limit through the conversation they hold.

- **Behavioural breaking change: a retention policy saved without `enabled` is saved paused.** `PUT /api/retention/{target}` filled in `enabled: true` when the body left the member out, so a body
  that carried only `maxAgeDays` or `maxRows` saved a policy that removes the rows older than the limit (or beyond the row count) the next time the cleanup job runs, for good, and without a copy when `archive` is `false`.
  The server now fills in `false`. The published document says `default: false`, `Tracon.Client` starts `RetentionPolicySaveRequest.Enabled` at `false`, and `@tracon/client` documents the same default.
  What to do:
  - **A caller that leans on the old default sends `"enabled": true`** (`Enabled = true` in `Tracon.Client`). Look for `PUT /api/retention/…` bodies that name a limit and no `enabled`: they save a policy that
    removes nothing until it is switched on, and `GET /api/retention/preview` shows `enabled: false` for it.
  - **Nothing already saved changes.** A stored policy keeps its `enabled` value, and a body that names `enabled` is read as before. Preview a target before you switch its policy on.

- **Behavioural breaking change: `AddContentProtection(options => …)` turns content protection on.** The call registered the protector and left `Tracon:ContentProtection:Enabled` at `false`, so the example in the
  documentation (a key id and a key name, nothing else) stored user messages, run inputs and session state as plain text, and `RequireProductionProfile()` told the host to call `AddContentProtection(...)` while it
  already had. `Enabled` is now `true` when your delegate runs, after configuration is bound, and the delegate can still write `options.Enabled = false`. A call with no delegate, `AddContentProtection()`, still only
  registers the protector and `Tracon:ContentProtection:Enabled` decides, as in the samples that keep the keys in configuration.
  What to do:
  - **A host that calls `AddContentProtection(options => …)` and left `Enabled` out now encrypts, and starts only with a usable key.** `ActiveKeyId` must name an entry of `Keys` (the application does not start otherwise), and
    the key it names must be 32 bytes of Base64 where the host reads it. Set the key before you upgrade. Only new writes are protected: rows already stored as plain text stay readable and are not rewritten.
  - **A host that keeps the keys in code and switches protection off with `Tracon:ContentProtection:Enabled=false` writes `options.Enabled = false` in the delegate.** The delegate runs after configuration, so the
    configuration value no longer wins over the call.
  - **The `UnencryptedContentAtRest` answer now reads `call AddContentProtection(options => ...) with an active key id, or set Tracon:ContentProtection:Enabled to true together with an active key id`.**

- **Four released migrations call `lower()` with the rules of the database's locale, and a Turkish-locale database that holds rows when it applies one of them is recreated, not upgraded.** In a Turkish locale `lower('OpenAI')` ends in a dotless i (U+0131) instead of the i of `openai`. PostgreSQL `0038` and SQL Server `0025` would then rewrite a tenant's provider binding to a name no agent definition says (the tenant's own key goes unused without an error), and PostgreSQL `0062` would not find a header written as `AUTHORIZATION`, so the key of the column is added beside it and the reader takes that one. SQL Server `0050` makes the same call over a column of binary collation and is not affected. A released migration never changes, so the four files carry the statements of `1.0.0-preview.6`. On a new database they run on empty tables, and a database of the last release does not run them again, so nothing changes there. The limit reaches a Turkish-locale database that holds rows when it applies one of them: a preview database older than the last release, kept alive by hand-patching the checksums it recorded. Recreate such a database. Every other migration is held to the rule by a test that reads each file and refuses a `lower()` or `upper()` without an ordinal collation (`COLLATE "C"` on PostgreSQL, `COLLATE Latin1_General_BIN2` on SQL Server); the four files are named in it as released files and the list does not grow. Two spellings of one provider saved at the same instant are another limit of `0038` and `0025`, on any database: which of the two rows stays is decided by the sort order of the database.

- **On SQL Server, the identifiers a client chooses are compared by their characters, letter case included. `Session-A` and `session-a` are two sessions,
  as they already were on PostgreSQL and SQLite.** SQL Server compared them by the collation of the database, and its default ignores
  case, so a second spelling replaced the first one's row without a sign (an upsert) and a read by either spelling returned the
  other's content. Migration `0059_ordinal_key_collation` gives `Latin1_General_BIN2` to the session id (`sessions.id` and the
  `session_id` of runs, attachments, pending approvals, responses, voice sessions and workflow checkpoints, requests and responses),
  the idempotency key, the agent file path, the workflow checkpoint (its `checkpoint_id`), request and claim ids
  of workflow requests and responses, a run score's author, message id and name, and the rate-limit partition key. Migration `0063_ordinal_request_and_parent_ids`
  gives the same collation to the two ids that no key holds but that name the same thing as one that is: the request id of a pending approval and the
  `parent_id` of a workflow checkpoint (the `checkpoint_id` of an earlier row), so that comparing them never stops with a collation conflict. It takes 10 ms over a
  million checkpoints and half a million pending approvals (emulated container, so slower than native), because the stored text does not change. No value
  changes and no row is merged: ids that were distinct stay distinct. SQL Server still ignores trailing spaces in every collation, so
  `abc` and `abc ` remain one key there while the other stores keep them apart; to make the stores agree on the ids that open a session, the
  run endpoint, `/v1/responses`, the AG-UI endpoint and the branch endpoint (`newSessionId`) answer `400` to an id that starts or ends with
  whitespace. An id that only labels a row (an attachment's `sessionId`, for one) is not checked.
  What to do:
  - **Plan the upgrade window.** The migration is one command in one transaction that rebuilds the keys of 13 tables. While it
    runs those tables are closed to reads and writes, and they stay closed until the whole migration commits. Measured in an emulated
    amd64 container on Apple Silicon, so slower than native: 14 s over 2.5 million rows (1.2 GB), 32 s over a database of 150 000
    sessions with 8 KB of state each and a million runs (2 GB). `CommandTimeoutSeconds` defaults to 30 and bounds that one command: a
    timeout rolls the migration back, and every start repeats it. Raise `Tracon:SqlServer:CommandTimeoutSeconds` (`0` is unlimited)
    for the run that applies it, or apply it in your own deployment step (`AutoApplyMigrations = false`), and do it in a quiet hour.
    Apply it before you start the new instances; an instance of the older release works on the migrated schema once it commits.
  - **Check the SQL you wrote against these tables.** A comparison of one of these columns with a column of another collation
    fails with "Cannot resolve the collation conflict" (error 468). That includes a join of `runs_v1.session_id` to a column of your
    own: write `COLLATE Latin1_General_BIN2` on your side to keep the match exact, or `COLLATE DATABASE_DEFAULT` on the view's side to
    ignore case again. The migration refreshes an existing `runs_v1`, so that its column reports the new collation.
  - **Write each identifier with one spelling** if your code, a client or a stored reference spelled it two ways and relied on SQL
    Server treating them alike: it now reaches two records. A list ordered by an agent file path or a score name now sorts by
    code point, capitals before lowercase letters.
  - The names of definitions (agents, workflows, skills, schedules and the like) kept the collation of the database in this change; the entry above
    ("the names of definitions are compared by their characters") moves them too.

  A custom store must compare these identifiers by their characters too. New contract tests, which a store that folds case fails:
  `SessionStoreContract.Ids_that_differ_only_in_case_are_two_sessions`,
  `IdempotencyStoreContract.Keys_that_differ_only_in_case_are_two_reservations`,
  `AgentFileStoreContract.Paths_that_differ_only_in_case_are_two_files`,
  `WorkflowCheckpointStoreContract.Session_and_checkpoint_ids_that_differ_only_in_case_name_other_checkpoints`,
  `RunScoreStoreContract.Author_message_and_name_that_differ_only_in_case_open_rows_of_their_own`,
  `RunStoreContract.Runs_of_session_ids_that_differ_only_in_case_are_listed_apart` and
  `RateLimitCounterStoreContract.Partitions_that_differ_only_in_case_are_counted_apart`.

- **The voice conversation socket asks an API key for the `RunsWrite` scope, and a socket that your authorization policy
  authenticates opens only from the installation's own origin or from `AllowedOrigins`.** The socket checked a key by hand
  and nothing else, so a key that could only read agents (`AgentsRead`) opened a conversation that runs them, although the
  endpoint that opens a live voice session asks for `RunsWrite`. A key without it now gets `403` before the upgrade; give it
  the scope. Separately, a browser sends its cookie on a WebSocket from any page and a WebSocket is not bound by CORS, so
  when `RequireAuthorization` authenticated the socket with a cookie, a page of another origin could open a conversation as
  the signed-in user and read every frame. The handshake now answers `403` for an `Origin` that is neither the request's own
  nor one of `AllowedOrigins`. A client that sends no `Origin` header (a server, a mobile app) and a socket that presents its
  own token or key in the subprotocol are not judged by origin.

- **A cron expression written as `N/step` counts from `N` to the end of the field, and one that can never match is refused when
  it is saved.** `5/15` in the minute field meant only minute 5 (once an hour); it now means `5-59/15`, minutes 5, 20, 35 and
  50, as Cronos reads it, so a schedule written that way runs more often than before. `0 0 30 2 *` (the 30th of
  February) was accepted and then failed when the next run was computed; it is now a `FormatException` at parse time, and a
  day and month combination that does occur, such as `0 0 29 2 *`, is found even when it is years away (the search looks eight
  years ahead). On the night a clock goes back, a job that runs often (`*/5 * * * *`, or a step in the hour field) runs through
  both passes of the repeated hour; before, it fell silent for that hour and five minutes. A job that names its hour
  (`30 2 * * *`) still runs once, in the first pass.

- **A job's lease is fenced. `IJobStore.RenewLeaseAsync`, `MarkRunningAsync`, `CompleteAsync` and `ReleaseForRetryAsync` take a `JobLease` (job, owner, attempt) and return `bool`, and `JobCompletion.JobId` is removed.** A worker that stalled past its lease (a long pause, a frozen container, a network cut) could come back after another worker had leased the job and still complete it or return it to the queue: the store checked neither the owner nor the attempt on those writes, and the worker never learned that a renewal had been ignored. The job then read `Completed` while the new holder was still running it, or went back to `Pending` and was leased a third time. Each of the four writes is now one conditional statement. It applies only while the job's lease is the one the worker took (same owner **and** same attempt, status `Leased` or `Running`) and otherwise answers `false` and changes nothing. The attempt is part of the key because a worker keeps its owner identity when it leases a job again. The built-in worker cancels the handler's token when a renewal is refused, or when renewals keep failing until it can no longer prove the lease (a third of the lease before it runs out). It then writes nothing for that attempt, counts no job and publishes no `job.completed` or `job.failed`: the worker that holds the job does. `IJobHandler`'s token is cancelled for four reasons now, and a queued workflow run whose job lost its lease keeps its checkpoints for the worker that took the job over. A cancelled job refuses a renewal too and is not treated as a lost lease. Fencing keeps the job's record right; it does not undo what the stalled handler already did elsewhere, so execution stays at-least-once. To upgrade a custom `IJobStore`, take the `JobLease`, check it in the same atomic step as the write, and return `false` when the write did not apply; `CompleteAsync` and `ReleaseForRetryAsync` also answer `false` for a cancelled job. `JobStoreContract` changes the calls it makes to take a `JobLease` and gains `JobStoreContract.A_worker_that_lost_its_lease_cannot_close_the_new_owners_attempt`, `JobStoreContract.A_stale_attempt_of_the_same_owner_cannot_complete_the_new_attempt`, `JobStoreContract.A_worker_that_lost_its_lease_cannot_return_the_job_to_the_queue`, `JobStoreContract.A_released_attempt_cannot_touch_the_attempt_that_replaced_it`, `JobStoreContract.Renewing_a_lease_extends_it_only_for_the_attempt_that_holds_it`, `JobStoreContract.Renewing_the_lease_of_a_cancelled_or_finished_job_returns_false`, `JobStoreContract.Completing_or_releasing_with_another_workers_lease_changes_nothing` and `JobStoreContract.Only_one_of_two_concurrent_completions_of_the_same_lease_is_applied`. The first two fail a store that checks the owner alone, or the attempt alone; a store that reads the lease and writes in a second step passes them, and only the last one can catch it, when its two calls overlap.

- **Four more contract tests catch a store that loses a concurrent update.** `ApiKeyStoreContract.A_revoked_key_stays_revoked_while_its_last_use_is_being_recorded` (a last-use stamp must not bring a revoked key back), `RetentionPolicyStoreContract.Concurrent_progress_appends_all_count` (concurrent progress appends are all counted), `RunStoreContract.A_completed_run_stays_completed_while_its_cost_is_being_updated` (a cost update must not make a finished run read as running again) and `WebhookStoreContract.Failure_counter_counts_every_concurrent_failure` (the failure counter counts every overlapping failure). A custom store passes them when each of those updates is one atomic step rather than a read followed by a write. The shipped in-memory stores were changed to meet them.

- **A conversation identifier is local to the calling tenant. `GET /v1/conversations/{id}`, `GET …/items`, `DELETE …/{id}` and
  `POST /v1/responses` (`conversation`, `previous_response_id`) no longer answer `404` for an identifier that only another
  tenant holds, and `ISessionStore.GetOwnerTenantIdAsync` is removed.** Two tenants can hold the same session identifier
  (a session is keyed by tenant and identifier), but these routes looked the identifier up across every tenant and took
  the first row's tenant as its owner. A tenant could get `404` for its own conversation, and the `404` told a caller that
  another tenant used the identifier. The routes now ask the calling tenant only, and an identifier it does not hold is an
  unused reservation: `GET` answers `200`, the item list is empty, `DELETE` answers `200` with `deleted: false`, and
  `POST /v1/responses` opens a session under it in the caller's own tenant without touching the other tenant's. `404`
  remains for a refusal by `IRunAuthorizationHandler` or by session ownership, and for a custom `ISessionStore` that returns
  another tenant's record. Your `IRunAuthorizationHandler` is now also asked about an identifier that only another tenant
  holds, as it is for any identifier the caller's tenant has not used. The voice endpoints already worked this way. Remove the method from your own `ISessionStore`;
  `SessionStoreContract` drops `GetOwnerTenantIdAsync_returns_null_for_a_never_used_id` and
  `GetOwnerTenantIdAsync_returns_the_real_owner_independent_of_the_ambient_tenant`, and gains
  `SessionStoreContract.Two_tenants_may_hold_the_same_id_and_each_reads_only_its_own`, which a store keyed by the identifier alone fails.

- **A database that applied any earlier preview migration refuses to start: the checksum of 177 migration files changed. No SQL statement
  changed; only comments did.** `MigrationRunner` compares the checksum it recorded for each applied migration with the file's
  checksum, and the comments inside the files carried references that mean nothing outside the repository, so they were
  removed. The failure reads "Migration '…' has been applied to the database but the file's content has changed". The
  preview line has no upgrade path for stored data between previews: recreate the database, or write the new checksum of each
  changed migration into its migration ledger row. From the first release candidate on an applied migration is never edited
  again.

- **`RequireProductionProfile()` asks five new decisions, but only of a host that declares more than one instance with
  `Tracon:Deployment:Instances`. At the default of `1` a host that calls it starts exactly as before.** `TraconProductionRisk`
  gains `InstanceLocalState`, `UnreconciledRuns`, `UnelectedBackgroundWork`, `InstanceLocalRateLimit` and
  `InstanceLocalMcpTokens`, each with its own `Accept` line. Why they were added: Tracon now supports two instances on one
  PostgreSQL or SQL Server database, and the settings that make two instances work are all off by default, so a deployment
  that runs two and forgets one gets no error. With the store in memory or in a SQLite file each instance sees its own runs;
  with run reconciliation off a cancel that reaches the other instance answers `409`; with single-executor election off
  every instance runs the periodic background work; with the rate-limit scope at `Instance` the deployment admits the limit
  once per instance (the inbound trigger limit included, which is always on, so the decision is asked while `Tracon:RateLimit:Enabled` is off too); with the MCP token store in `Memory` an authorization one instance started cannot finish on the other.
  Answer each with the setting the failure message names, or accept it with `profile.Accept(TraconProductionRisk.X)`;
  `InstanceLocalMcpTokens` is accepted when no MCP server uses OAuth. Tracon cannot count replicas, so a deployment that
  runs two instances and does not declare them is not asked. New key: `Tracon:Deployment:Instances` (default `1`, at least
  `1`). New public types: `TraconDeploymentOptions`, `TraconOptions.Deployment`. The guide *Run more than one instance*
  lists what two instances share and what stays per instance.

- **MCP discovery runs on every instance, also with `Tracon:SingletonExecution:Enabled` on.** It ran under the
  single-executor lease, so only the instance that held the lease refreshed its tool catalog and the other instance had no
  MCP tool at all (two instances on one database: 1 tool on the lease holder, 0 on the other, with or without OAuth on the
  server). The catalog is a cache of the process and holds the live connection a tool call goes through, so every instance
  needs its own. Each instance now opens one connection to each server and lists its tools once for each
  `Tracon:Mcp:RefreshInterval`. With one instance, or with singleton execution off, nothing changes. The lease named
  `mcp-discovery` is no longer taken; a row with that name in `singleton_leases` is harmless and expires.

- **`RequireProductionProfile()` asks a new decision: `UnkeyedAuditChain`. A host that calls it and keeps its audit
  trail in a database does not start until the decision is answered or accepted by name.** `TraconProductionRisk` gains
  `UnkeyedAuditChain`. A host that never calls the method sees nothing change. Why it was added: the audit trail's
  hash was a plain SHA-256 of a public form, so anyone who could write to the audit table could change an entry,
  recompute every hash after it and still get `Valid` from `GET /api/audit/verify`. Answer it by putting a random key of at
  least 32 bytes, base64, under `Tracon:AuditChainKeys:<id>` and setting `Tracon:Audit:ChainKeyId` to `<id>`; or accept it
  with `profile.Accept(TraconProductionRisk.UnkeyedAuditChain)`. It is not asked while the audit log is Tracon's in-memory
  one. The failure message names the two settings and carries no value.
- **A name that ends in a line feed is no longer a valid name.** Seven validators wrote their pattern as `^…$`, and in .NET
  `$` also matches before a trailing `\n`, so `"acme\n"` passed. They now end the match at the end of the text: the tenant
  id (`HttpTenantContext.IsValidTenantId`), a custom run event type, a job handler key, a job lane, a knowledge collection
  name, an MCP server or tool name and an agent parameter name (`POST /api/agents/validate` and a save now report a
  parameter name that ends in a line feed as "not a valid identifier"; rename it). A tenant claim that ends in a line feed now answers `403` (`Tenant claim
  malformed`), and a route tenant that ends in one answers `400`. A tenant saved earlier under such a name (only a
  claim or a route segment could carry the character) is unreachable by that name: its rows are still in the database.
  Rename them or save the tenant again under the name without the line feed. `AnchoredPatternTests` fails when a new
  whole-value pattern ends in `$`, whether it is written as `[GeneratedRegex]`, `new Regex("…")` or a static `Regex` call.
- **Migrations for the audit chain key.** PostgreSQL `0067`, SQL Server `0055` and SQLite `0054`. With `AutoApplyMigrations`
  (the default) they run at startup. Each adds one nullable column, `audit_log.key_id`. No row is backfilled and none is
  re-signed: an entry written before the upgrade keeps `NULL` and its plain SHA-256, which the walk still checks.
- **Public types changed.** `AuditEntry` gains `KeyId`, `AuditChainVerification` gains `UnkeyedEntries`, `AuditChainStatus`
  gains `UnknownKey = 3` and `TraconAuditOptions` gains `ChainKeyId`. Code that switches over the three
  `AuditChainStatus` values (a generated client included) must handle `UnknownKey`. A custom `IAuditLog` that computes its own chain
  is not asked to sign. The shared `AuditLogContract` gains the signed-chain cases and two optional hooks,
  `CreateKeyedLogAsync` and `KeyedLogsShareStorage`; an implementation that does not override them skips those cases.
  The new cases: `AuditLogContract.A_chain_signed_by_two_keys_verifies_after_rotation`,
  `AuditLogContract.A_keyed_chain_verifies_as_valid`,
  `AuditLogContract.Concurrent_keyed_writes_for_one_tenant_produce_a_single_valid_chain`,
  `AuditLogContract.Downgrading_a_keyed_entry_is_detected_as_broken`,
  `AuditLogContract.Re_signing_under_another_key_id_is_detected_as_broken`,
  `AuditLogContract.Recomputing_a_keyed_row_without_the_key_is_detected_as_broken`,
  `AuditLogContract.Tampering_a_keyed_row_directly_is_detected_as_broken`,
  `AuditLogContract.The_write_path_sets_the_key_id_and_ignores_a_caller_supplied_one`,
  `AuditLogContract.Turning_the_key_off_keeps_the_entry_and_the_walk_reports_the_downgrade`,
  `AuditLogContract.Two_tenants_keyed_chains_verify_independently`,
  `AuditLogContract.Two_writers_with_a_mixed_key_configuration_leave_the_chain_broken_at_the_unsigned_entry_for_good`
  and `AuditLogContract.Unkeyed_history_before_the_first_keyed_entry_stays_valid_and_is_counted`.

- **A cancel request reaches a run whichever instance takes it. A custom `IRunStore` must implement one new member and one changed signature.**
  `IRunStore.TouchHeartbeatAsync` now returns `ValueTask<IReadOnlyList<RunCancellationRequest>>` instead of `ValueTask`, and
  `IRunStore.RequestCancellationAsync(Guid runId, string tenantId, DateTimeOffset at, CancellationToken)` is new. A store
  that compiled before fails to build (`CS0535`, `CS0738`) until it has both; return an empty list from `TouchHeartbeatAsync`
  and `false` from `RequestCancellationAsync` to keep the old behavior, or implement them as the `RunStoreContract` cases
  describe. `RunStoreContract` gains eleven cases for the two members. New public types: `RunCancellationRequest`, and
  `RunRecord.CancelRequestedAt` (also `cancelRequestedAt` in `GET /api/runs/{id}` and the generated clients).
  The eleven cases: `RunStoreContract.A_request_written_while_Queued_survives_the_upsert_to_Running`,
  `RunStoreContract.ClaimOrphanedRunsAsync_returns_the_cancellation_request_of_the_run_it_closes`,
  `RunStoreContract.RequestCancellationAsync_ignores_another_tenants_run`,
  `RunStoreContract.RequestCancellationAsync_is_false_for_a_terminal_run_and_leaves_the_row_alone`,
  `RunStoreContract.RequestCancellationAsync_is_false_for_an_unknown_run`,
  `RunStoreContract.RequestCancellationAsync_keeps_the_first_time_and_stays_true`,
  `RunStoreContract.RequestCancellationAsync_records_the_request_and_the_next_heartbeat_returns_it_with_the_tenant`,
  `RunStoreContract.RequestCancellationAsync_uses_the_expected_tenant_and_not_the_ambient_one`,
  `RunStoreContract.RequestCancellationAsync_works_on_a_Queued_run`,
  `RunStoreContract.TouchHeartbeatAsync_returns_an_empty_list_when_no_request_was_written` and
  `RunStoreContract.TouchHeartbeatAsync_returns_only_requested_active_rows_with_their_tenant`.
- **`POST /api/runs/{runId}/cancel` answers `202` where it answered `409` for a run another instance executes, when
  `Tracon:RunReconciliation:Enabled` is `true`.** The receiving instance writes the request onto the run's row
  (`runs.cancel_requested_at`) and the owner reads it on its next heartbeat, so the run ends within one
  `RunReconciliation:HeartbeatInterval` (30 seconds by default). With reconciliation off the call still returns `409`, and its
  message now names the setting. A run that belongs to a queued job needs neither: the endpoint cancels the job and the worker
  stops the handler within `Scheduling:PollInterval`. A run whose owner stopped before it read the request is closed `Failed`
  (`orphaned`) by reconciliation and is not continued.
- **A queued run cancelled while it runs now leaves its job `Cancelled`.** The endpoint stopped the handler first and
  cancelled the job second, so the worker took the stop for a failure: the job showed `Failed` and, with
  `AsyncRun:MaxAttempts` above `1`, it was leased again and the run, closed `Canceled`, went back to `Running` and called the
  model a second time. The endpoint now cancels the job first. A job-monitoring script that matched a cancelled run's job on
  `Failed` (queued agent runs showed `TaskCanceledException failed.`, queued workflow runs `tracon.workflow-run.failed`) must
  match `Cancelled`; the `tracon.job.executions` metric counts it under `Cancelled`.
- **Migrations for the cancel request.** PostgreSQL `0069`, SQL Server `0057` and SQLite `0056`. With `AutoApplyMigrations`
  (the default) they run at startup. Each adds one nullable column, `runs.cancel_requested_at`. No row is backfilled and no
  index is added.

- **Migrations for the rate-limit counter.** PostgreSQL `0070`, SQL Server `0058` and SQLite `0057`. With
  `AutoApplyMigrations` (the default) they run at startup. Each creates one table, `rate_limit_counters`
  (`partition_key`, `window_start`, `permit_count`), with no tenant column and no index beyond the primary key. The table
  stays empty and is never written while `Tracon:RateLimit:Scope` is `Instance`, which is the default.
- **New public types for the rate-limit counter.** `IRateLimitCounterStore`, `RateLimitWindowCount` and `RateLimitScope` in
  `Tracon.Abstractions`; `TraconRateLimitOptions.Scope`; `RateLimitCounterStoreContract` in
  `Tracon.Testing.Contracts.Xunit`; `TraconDiagnostics.RateLimitStoreFailureCounterName` and `TraconDiagnostics.Tags.Limiter`.
  A host that registers nothing keeps the in-memory counter, and the setting that uses it is off by default, so nothing
  changes for it.
  A counter store of your own passes the contract's cases:
  `RateLimitCounterStoreContract.A_later_window_restarts_the_count`,
  `RateLimitCounterStoreContract.A_partition_key_is_compared_as_a_whole`,
  `RateLimitCounterStoreContract.A_slow_clock_does_not_move_the_stored_window_back`,
  `RateLimitCounterStoreContract.An_earlier_window_is_counted_in_the_stored_window`,
  `RateLimitCounterStoreContract.Concurrent_increments_are_all_counted`,
  `RateLimitCounterStoreContract.Concurrent_increments_that_open_a_new_window_restart_the_count_once`,
  `RateLimitCounterStoreContract.Increments_in_the_same_window_count_up`,
  `RateLimitCounterStoreContract.Partitions_are_counted_apart` and
  `RateLimitCounterStoreContract.The_first_increment_of_a_partition_counts_one_in_the_given_window`.

- **The `Tracon` package no longer brings PostgreSQL.** It now carries the HTTP API, workflows, MCP, the OpenAI
  provider, and the console, and no storage engine, so a host on SQL Server, SQLite, or the in-memory stores no longer
  takes Npgsql. A host that calls `UsePostgreSql` and references only `Tracon` fails to build (`CS1061`: `ITraconBuilder`
  does not contain a definition for `UsePostgreSql`). Add the package with
  `dotnet add package Tracon.PostgreSql --prerelease`. A project generated with `--persistence postgres` from the new
  template already references it.
- **A project generated from the new template takes the model name from `appsettings.json`, not from `Program.cs`.**
  The generated `Program.cs` no longer carries the `WRITE_MODEL_NAME_HERE` placeholder. It reads
  `Tracon:Providers:<Provider>:DefaultModel` (Azure OpenAI: `DefaultDeployment`) and binds the value to the sample agent.
  A project generated earlier keeps its own `Program.cs` and is not affected. For a new project, pass the model to
  `dotnet new tracon-api --model <name>`, or fill the setting in. With an API key set and no model name the app stops
  at startup and names the setting; with no key it still starts, as before.
- **An agent that sets `Temperature`, `TopP` or `TopK` for the `anthropic` provider no longer builds.** Anthropic SDK 13
  removed the three fields from the Messages request, so the SDK adapter drops them: a definition that set one ran
  without it. Tracon refuses to drop a field without saying so. `POST /api/agents/validate` now reports
  `sampling_field_unsupported` at `model.temperature`, `model.topP` or `model.topK`, a save returns `400`, and a run of
  a stored agent fails with the compile error. The same holds when Anthropic is only a `Fallbacks` link, and for the
  judge model of `AddModelRunJudge`: its first judgment fails with an error that names the field. Clear the
  field. Providers that already sent it (`openai`, `openai-responses`, OpenAI-compatible servers, `azure-openai`,
  `google`) are not affected.
- **A custom `ISamplingSupport` must now name `Temperature` and `TopP`.** `SamplingFields` gains the two members. A
  provider that implements `ISamplingSupport` and reports neither is read as not sending them, and an agent that sets one
  for it no longer builds. Add `SamplingFields.Temperature | SamplingFields.TopP` to `SupportedSamplingFields` if your
  provider sends them. A provider that does not implement `ISamplingSupport` is read as sending both, as before.
- **The Anthropic requests carry a bearer token.** SDK 13 sends the API key as `Authorization: Bearer <key>` with
  `anthropic-version: 2026-10-21` where SDK 12 sent `x-api-key` with `2023-06-01`; the health check
  (`GET /api/models/health/anthropic`) sends the same. The live API accepts both forms with an API key (measured). If an
  `Endpoint` points at a gateway that reads only `x-api-key`, make it accept the bearer form or map the header.
- **Microsoft Agent Framework 1.26.** A host that references `Microsoft.Agents.AI` 1.26 now runs Tracon: 1.26 added an
  abstract `AgentSessionStore.DeleteSessionAsync`, and the `Tracon.AspNetCore` 1.0.0-preview.6 binary can fail to load its
  session store against it (`TypeLoadException`). The packages that depend on Agent Framework now declare 1.26.0 as
  their floor, and `Tracon.AspNetCore` references the Hosting packages `1.26.0-preview.261023.1` and
  `1.26.0-alpha.261023.1` (exact versions, as before). Raise your own `Microsoft.Agents.AI*` references to 1.26.0 or later
  when you upgrade.
- **A saved agent for the `google` provider with a seed outside the 32-bit range no longer builds.** The Google.GenAI
  client library narrowed such a seed without a check (`3000000000` reached the model as `-1294967296`), so a definition
  saved earlier ran with a seed nobody had written. `POST /api/agents/validate` now reports `sampling_value_out_of_range`
  at `model.seed`, and a run of the stored agent fails with the compile error. Change the seed to a value from
  -2147483648 to 2147483647, or clear it.
- **`AddJobHandler` and `UseScheduling` are now methods of the Tracon chain, not of `IServiceCollection`.** They moved
  from `TraconServiceCollectionExtensions` to `TraconBuilderExtensions`. Every other
  capability already was one, and the site taught two entry points. A host that calls either on `builder.Services` fails
  to build (`CS1061`: `IServiceCollection` does not contain a definition for `AddJobHandler`, or for `UseScheduling`). Call
  it on the chain `AddTracon()` returns: `builder.AddTracon().AddJobHandler<MyHandler>("contoso.my-job")` and
  `.UseScheduling(options => options.RunWorker = false)`. The behavior is the same, with one difference in order: a
  handler is registered after `AddTracon()`, because the chain does not exist before it. The key checks, the scoped
  lifetime and the rule that code wins over configuration are unchanged. Tracon's own packages now follow one rule, checked
  by a test: `AddTracon` is the only public extension of `IServiceCollection` or `IHostApplicationBuilder`.
- **The warning for a factory agent now names the way out, and a second case warns.** `AddAgent(name, factory)` declares
  no model, so Tracon wrote one warning when its chat client did not come from `IModelProviderRegistry`. The text now
  says to declare the model with `AddAgent(name, model, factory)`. A factory agent that declares no model and whose client
  does come from the registry (built with the synchronous `CreateChatClient`) now gets a warning too: its calls use the key
  set up at start, skip the tenant's egress policy, and its run records carry no model and no cost. A host that read
  the log for the old text, or treated a warning as a failure, sees the new line once for each such agent name.
- **`AddAgent(name, factory, description)` has two overloads instead of one optional parameter.** The public API
  analyzer refuses more than one overload with an optional parameter, and the new `AddAgent` forms below come in pairs.
  A call with or without a description compiles as before, including `description:` by name.

- **Migrations.** PostgreSQL `0066`, SQL Server `0054` and SQLite `0053`. With `AutoApplyMigrations`
  (the default) they run at startup. Each adds five nullable columns to `runs`: `cache_write_input_tokens`,
  `cache_write_long_input_tokens`, `cache_write_cost`, `cache_write_price_per_mtok` and
  `cache_write_long_price_per_mtok`. No column is dropped and no row is backfilled: a run recorded before the
  upgrade keeps `NULL` in all five, which reads as "the write was not priced apart". A database that turned on
  `EnableReadViews` also gets a second definition of `runs_v1`: its `total_cost` adds the write charge and the
  five columns come last.
- **A prompt-cache write can raise the cost of a run.** With a write price set (see Added), the tokens Anthropic
  wrote into its cache leave the plain input charge and are billed at the write price. A run that wrote
  therefore costs more than it did before, and the cost quota ceiling, the webhook total and the statistics
  follow. With no write price nothing changes.
- **Public types changed.** `RunUsage`, `RunCost`, `RunTreeCost`, `RunStatistics`, `ModelDescriptor` and
  `ModelPriceOverride` gain properties; the wire, the OpenAPI document and both clients gain the same fields.
  Code that adds the cost terms of a `RunCost` by hand must add `CacheWriteCost`: call `RunCost.Total()`
  instead. A custom `IRunStore` must store the new fields and pass the new cases of the shared contract:
  `RunStoreContract.A_run_that_reports_only_a_cache_write_count_still_produces_a_usage_record`,
  `RunStoreContract.Statistics_total_the_cache_writes_of_every_run_beside_the_input_total`,
  `RunStoreContract.The_cache_write_charge_round_trips_with_its_unit_prices_and_counts_toward_every_total`,
  `RunStoreContract.The_cache_write_counters_round_trip_and_stay_null_when_they_were_never_reported`,
  `RunStoreContract.Tree_cost_adds_the_cache_write_charge_of_every_run_in_the_tree`,
  `RunStoreContract.Tree_usage_keeps_a_cache_write_class_nobody_in_the_tree_reported_null`,
  `RunStoreContract.Tree_usage_sums_both_cache_write_classes_across_the_runs_of_the_tree` and
  `RunStoreContract.UpdateRunCostAsync_writes_the_cache_write_charge_and_its_unit_prices`. Two existing
  expectations changed because a total now has four terms:
  `RunStoreContract.Every_cost_total_includes_the_cache_charge` and
  `RunStoreContract.No_cost_total_adds_amounts_in_two_currencies`.
- **`RequireProductionProfile()` asks five more decisions: a host that calls it does not start until each is answered or
  accepted by name.** `TraconProductionRisk` gains `UnregisteredRolePolicies`, `UncheckedToolCalls`,
  `UnrestrictedTenantEgress`, `UnverifiedTenantHeader` and `UnlimitedTenantWorkflows`. A host that never calls the
  method sees nothing change. The startup failure names every open decision with its setting, what it is today and how
  to answer it; accept one with `profile.Accept(TraconProductionRisk.<Risk>)`. Why each was added:
  - `UnregisteredRolePolicies`: an unregistered `Tracon.Reader`, `Tracon.Operator` or `Tracon.Admin` policy adds no role
    check, so any caller that passes the outer layers reaches the endpoint it would have guarded. It was skipped in
    silence unless `RequireRolePolicies` was on. Answer it by defining the three policies in `AddAuthorization(...)`. It
    is asked only of a host that called `MapTracon` before it started: the answer is known there.
  - `UncheckedToolCalls`: the built-in `IToolAuthorizationHandler` allows every call, so any caller of a run can make an
    agent run any tool it has. Answer it by registering your own handler, or with the new
    `Tracon:Tools:RequireTenantPolicy` and a tool policy for each tenant (see below). It is asked of every host,
    single-tenant ones included.
  - `UnrestrictedTenantEgress`: a tenant with no egress policy may call every provider the deployment has. Answer it with
    the new `Tracon:TenantProviders:RequireEgressPolicy` (see below). It is asked only when tenants are separated.
  - `UnverifiedTenantHeader`: with `UseTenancy` enabled, `AllowHeaderResolution` open and no `ClaimType`, any client
    that reaches the endpoint names the tenant it acts as. Answer it by setting `ClaimType`, or by closing the header
    path. Accept it when a gateway in front of Tracon writes the header. A request authenticated with an API key keeps
    that key's tenant either way.
  - `UnlimitedTenantWorkflows`: with `UseWorkflows` and separated tenants, one tenant that starts many runs holds every
    workflow slot. Answer it with `Tracon:Workflows:MaxConcurrentRunsPerTenant`. It is not asked while
    `Tracon:Workflows:Enabled` is `false`.

  A host that does not separate tenants (the built-in single-tenant context, or `UseTenancy(o => o.Enabled = false)`) is
  not asked the egress, header and workflow decisions: they are about one tenant reaching what another should not, so
  they are reported as not applicable.
- **A tenant value that is sent and is not a valid tenant id is now refused, instead of becoming the default tenant.**
  While tenancy is on and the value source is active, a malformed header answers `400` (`Tenant header malformed`) and
  a malformed claim of an authenticated identity answers `403` (`Tenant claim malformed`). Before this the value was
  dropped and the request ran as the default tenant, so a client with a typo in its tenant read and wrote the default
  tenant's data, and `AllowedTenants` did not catch it. A valid id is `^[a-zA-Z0-9_.-]+$` and at most 64 characters. An
  absent header, an empty header and a missing claim are not malformed and still resolve to the default tenant. The
  response never carries the value. The refusal is made by Tracon's endpoint filter, so it covers the endpoints Tracon
  maps; an endpoint you map yourself that reads `ITenantContext` still resolves a malformed value to the default tenant,
  so check it with `HttpTenantContext.IsValidTenantId` there. A client that sends a malformed tenant now sees the `400` or `403`; fix the value, or
  stop sending it. The contract gate does not see this change, because it treats a documented `4xx` as documentation.
  Covered by `TenantValueFormatTests`; the old `TenancyTests.Malformed_tenant_falls_back_to_default` was removed with
  the behavior it asserted.

- **An application or test project that targets `net8.0` or `net9.0` cannot restore this release: every package now
  targets `net10.0` only.** Restore fails with `NU1202`. Move the project to `net10.0`, or stay on `1.0.0-preview.6`, the
  last release that carries `net8.0` and `net9.0`; it stays on nuget.org. The `1.0.0-preview.3` notes announced the drop
  for the first release after Microsoft support for .NET 8 and .NET 9 ends on 2026-11-10; the drop no longer waits for
  that date. The source generator inside `Tracon.Core` now builds against Roslyn 5.0.0, the compiler of the oldest .NET
  10 SDK, so every SDK that can build `net10.0` loads it.

- **Chat completions: a stream that asked for `include_usage` ends with one more chunk.** A client that sends `stream_options.include_usage: true` (the OpenAI .NET SDK always does) gets, after the chunk that carries `finish_reason`, a chunk with an empty `choices` list and `usage`, then `[DONE]`. A client that treats the last chunk as the finish chunk must skip a chunk with empty `choices`. A client that does not send the option sees no change.

- **A custom `IAuditLog` must hash the entry it stores.** New contract tests, which a store that hashes the text as the caller wrote it fails: `AuditLogContract.A_chain_written_under_another_letter_case_verifies` and `AuditLogContract.A_chain_with_a_NUL_character_in_an_entry_verifies`. What to do: fold the tenant with `AmbientTenantScope.Normalize` and apply whatever rewrite your store makes to a field (a NUL character, for one) before you compute the hash, not after.

- **Two requests the in-memory and SQLite stores used to take are refused with `400`.** `PUT /api/quotas` with a `maxCost` of 10 000 000 000 or more (the money columns of the other stores cannot hold it), and `?bucket=` with a number that names no bucket.

- **On SQL Server, a request that stores a value too long for its column answers `400`, no longer `503`.** The identifier columns of the schema hold 200 characters
  (`nvarchar(200)`), and a longer `displayName`, `toolName`, `messageId`, suite `agentName` or `oauthClientId` made the server refuse the write. The host took every
  provider exception for "the store could not answer" and returned `503 Persistence store unavailable`, so a client or proxy that retries a `503` sent the same value again and got
  the same answer, and an operator saw a database alarm for a caller's input. The same applies to a number that does not fit its column (`400`, title `Number out of range for the
  store`); PostgreSQL keeps text of any length, so a number is the only value it can refuse there. Each provider recognizes its own errors: SQL Server `2628` and `8152`
  (text), `8115` (number); PostgreSQL SQLSTATE `22001` and `22003`. A connection that cannot be opened, a schema that is not current, a deadlock and a timeout stay `503`.
  What to do:
  - **Stop retrying `400` for this title.** The body is `application/problem+json` with the title `Value too long for the store`; sending the same request again gives the same answer.
    A client, proxy or queue that retried these as `503` now sees a request it should not repeat. The `detail` and the log name no field, column, table or value: the provider's
    message carries the value that was cut, and a value can be a secret pasted into the wrong field.
  - **The stores still differ.** SQL Server counts UTF-16 code units (100 emoji fit in `nvarchar(200)`, 101 do not); PostgreSQL and SQLite keep text of any length, so the same request
    succeeds there. Validate the length in your own client when the same code runs on both.
  - **A store you wrote yourself is not covered.** Only the SQL Server, PostgreSQL and SQLite providers recognize a refused value; an exception from another provider is still `503`.

- **`Tracon.Client` and `@tracon/client`: a request that sets only the required members is valid, and the OpenAPI document says what the server does.** The generated client wrote every
  property it had, so a caller that set only `Name` and `Model` sent `"providerSettings": null` and got `400`, a `JsonElement` left unset threw `InvalidOperationException` in the
  serializer, and the TypeScript type of a free-form object was `Record<string, never>`, which no key may carry a value. The server now accepts `null` for these members and the document
  and both clients are regenerated. Nothing changes for a caller of the HTTP API, and an older client that sends the `null` today is accepted.
  What to do, for the .NET client (`Tracon.Client`; these types are generated, the server packages do not change):
  - **A free-form dictionary is `IDictionary<string, object>?`, no longer `object`.** `ModelBinding.ProviderSettings`, `AgentDefinitionRequest.Metadata`, `AgentSkillRequest.Metadata`,
    `EvalExpectedToolCall.Arguments` and `ToolInputResponse.Content` are nullable and take a `Dictionary<string, object>`; assigning another object, such as a boxed `JsonElement`, no
    longer compiles. `AgentDefinition.Metadata` and `AgentSkillDefinition.Metadata` (what a response returns) are `IDictionary<string, object>`, no longer `object`; read a value with
    its key.
  - **`EvalSuiteSaveRequest.Checks` and `JobScheduleSaveRequest.Payload` are `JsonElement?`, no longer `JsonElement`.** Code that reads them needs `.Value` or a null test.
  - **A request member the server fills in when it is left out starts with that value.** `McpServerRequest.Enabled` and `RequiresApproval`, and the `Enabled` of `AgentSkillRequest`,
    `InboundTriggerSaveRequest`, `JobScheduleSaveRequest`, `QuotaSaveRequest` and `WebhookSaveRequest` start at `true`, no longer `false`;
    `JobScheduleSaveRequest.TimeZone` starts at `"UTC"` (it was `null`, which the server refused); `RunReplayRequest.ToolMode` starts at `ReplayTools` (it was `NoTools`);
    `AgentSkillResourceDefinition.MediaType`, `CanaryPolicy.MinSampleSize`, `CanaryPolicy.RampInterval` and `ResponseCacheSettings.Lifetime` start at `text/plain`, `20`, `01:00:00`
    and `00:10:00`. **This changes what a call that did not set the member records.** The one to check first is `TraconSaveMcpServerAsync`: a server saved with only an `Endpoint`
    used to be saved disabled with its approval gate off; it is saved enabled with the gate on. Set `RequiresApproval = false` on a server you meant to run without approval.
    The other `Enabled` members change what the saved record does, so read the calls that leave `Enabled` out before you upgrade. Raw HTTP callers and `@tracon/client` never saw a
    change: the server has always filled in `true`, and `enabled` was already optional in the TypeScript types. Only a `Tracon.Client` call that did not set the member sent `false` (`RetentionPolicySaveRequest.Enabled` is not one of them: the server saves a retention policy that leaves it out paused, see the entry on `PUT /api/retention/{target}`):
    - **`TraconSaveWebhookAsync` saves a subscription that delivers events.** Payloads leave for the subscription's URL from the first matching event. Set `Enabled = false` to register one without sending.
    - **`TraconSaveInboundTriggerAsync` saves a trigger that accepts requests**, and each request it accepts starts its agent or workflow. `TraconSaveScheduleAsync` saves a schedule that dispatches on its cron
      expression, and `TraconSaveQuotaAsync` saves a rule that refuses runs once its limit is reached (`429`).
  - **Nine operations list the `501` they have always answered when the capability is not registered**, so the client raises `TraconApiException<ProblemDetails>` instead of the bare
    `TraconApiException`: `TraconVoiceHealthAsync`, `TraconRefreshMcpToolsAsync`, `TraconListMcpPromptsAsync`, `TraconGetMcpPromptAsync`, `TraconListMcpResourcesAsync`,
    `TraconReadMcpResourceAsync`, `TraconStartMcpOAuthAsync`, `TraconGetWorkflowGraphAsync` and `TraconListWorkflowRequestsAsync`. A `catch (TraconApiException)` still catches it.
  What to do, for `@tracon/client`:
  - **A free-form object is `{ [key: string]: unknown }`, `null` or absent, no longer `Record<string, never>`.** A cast to `Record<string, never>` that worked around the old type can
    go; the type also accepts `providerSettings: { 'anthropic.promptCaching': true }` without one. `checks` and `payload` are `unknown | null`, optional.
  - **An enum alias no longer carries `| null`.** `RunErrorClass`, `WorkflowKind`, `EvalCaseSource`, `HostedToolKind`, `RunScoreBucket`, `RunScoreTarget`, `TimeSeriesBucket` and
    `VoiceSessionEndReason` were unions that ended in `null` because one member somewhere was nullable. The member that is nullable says so on its own wrapper
    (`errorClass?: null | RunErrorClass`); a `Exclude<…, null>` written to narrow the alias can go.
  - **A member with a server default stays optional and gains a `@default` note** (`enabled`, `requiresApproval`, `timeZone`, `lifetime`, `minSampleSize`, ...). Omitting it applies the
    server default; nothing about the call changes.
  - The document lists `501` on the nine operations above, so `error` is typed for it.
  The published `tracon.json` is also corrected in three places that a consumer's own document is not: a nullable enum is nullable once, a nullable free-form value is `anyOf` and not
  `oneOf` (a `null` matched both branches), and a dictionary of free-form values names its value schema. The transformer is one file, `samples/Tracon.Api/OpenApi/PublishedDocumentCorrections.cs`.

- **A request body that writes an enum member as a number no member has is refused with `400`.** The converter that reads the enum fields of a body took any integer (and any string of
  digits) as the enum with that number, whether or not a member had it. `POST /api/runs/{runId}/feedback` with `"kind": 0` answered `200` and stored a score of kind `0`
  (`RunScoreKind` starts at `1`); every list that held it then wrote `"kind": 0` where the document says one of four names. It answers `400` now, with the message that lists the members, like an
  unknown name. A number that is a member (`"kind": 1`) is accepted as before, a nullable enum (`sourceKind` of the eval-case promotion body) is refused the same way and still takes `null`, and a `[Flags]` enum still takes a combination. What to do: nothing, unless a client sends numbers; send the name.

- **Behavioural breaking change: the default `Idempotency-Key` limit is 200 characters, not 255.** `Tracon:Idempotency:MaxKeyLength` defaulted to 255, and SQL Server keeps the key in an
  `nvarchar(200)` column, so a key of 201 to 255 characters passed the check and was refused by the store. That refusal is a `400` (the SQL data-fault mapping), but the filter said
  "at most 255" and the other stores took the key, so the same request answered `200` on PostgreSQL, SQLite and the in-memory store and `400` on SQL Server. The default is the width of the
  narrowest column now, and the answer is the same on every store: `400` with "The key may be at most 200 characters". A client that sends keys of 201 to 255 characters (rare: a UUID is 36)
  shortens them, or the host sets `Tracon:Idempotency:MaxKeyLength` back; above 200 SQL Server still refuses the key.

- **A number that names no member of an enum query parameter is refused with `400` on every endpoint.** The binder reads an enum parameter with `Enum.TryParse`, which takes any integer, so `GET /api/runs?status=99`
  answered `200` with an empty page (text that names no member was already `400`). Seven parameters did: `status` and `kind` of `GET /api/runs`, `status` of `GET /api/jobs` and of
  `GET /api/webhooks/{name}/deliveries`, `target` of `GET /api/evaluation/scores/summary`, `kind` of `GET /api/stats/timeseries` and `period` of `GET /api/quotas/usage`; `bucket` of `GET /api/evaluation/scores/summary` and of `GET /api/stats/timeseries` answered `400` since the
  previous release. They answer `400` now, with the message that lists the members, like a name that is not one. One endpoint filter on the endpoint group does it, reading each handler's signature when the endpoint is
  built, so a parameter added later is covered without anyone remembering to ask (and a `[Flags]` enum takes any combination of its members). A number that is a member (`?status=2`) is accepted as before.

- **Behavioural breaking change: a text option made only of white space stops the host at start.** A number, flag or duration key that held only white space was "not given" and kept its default, but a text
  option kept the blanks as its value: `Tracon:Audit:ChainKeyId` of `"   "` named a key called blanks (and stopped the host later, through the hosted start check, with a message about a missing key),
  `Tracon:ContentGuard:Pattern:MaskReplacement` of blanks masked a match with spaces, `Tracon:Pricing:Currency` reported cost in a currency called blanks, and `Tracon:SingletonExecution:OwnerId`
  named an instance with blanks. Twenty-five options are refused now, each by the validator of its options type, from configuration or from code, and the message names the member and says to write a value or
  remove the key: `Audit:ActorClaimType`, `Audit:ChainKeyId`, `ContentGuard:Pattern:MaskReplacement`, `ContentProtection:ActiveKeyId`, `Images:Provider`, `Images:Model`, `Knowledge:EmbeddingProvider`,
  `Pricing:Currency`, `SessionOwnership:ManagementPolicy`, `SingletonExecution:OwnerId`, `Voice:Conversation:VoiceId`, `Voice:Conversation:OutputMediaType`, `Voice:Live:Instructions`,
  `Webhooks:AllowedConfigurationPrefix`, `Mcp:AllowedConfigurationPrefix`, the two prefixes `TenantProviders:AllowedConfigurationPrefix` and `InboundTriggers:AllowedConfigurationPrefix`, and the eight text
  options of the model providers: `Providers:Anthropic:DefaultModel`, `Providers:Google:DefaultModel`, `Providers:Google:ApiVersion`, `Providers:OpenAI:DefaultModel`, `Providers:OpenAI:Organization`,
  `Providers:OpenAI:Live:Voice`, `Providers:AzureOpenAI:DefaultDeployment` and `Providers:AzureOpenAI:Audience` (a provider added with `UseOpenAICompatible` is checked too). The provider options used to keep the blanks: a model
  called blanks was found at the first call, an organization header of blanks went out with the request, an API version of blanks went into the request path. An empty text is still "not given", and the empty string stays the documented way to say that no policy manages another
  user's sessions. What to do: a host whose configuration holds such a value (a template that left `"   "` where a value belongs) removes the key or writes the value. `ConfigurationPermutationTests`
  no longer keeps a list of text options that accept blanks: a new text option that does is a failure.

- **Behavioural breaking change: `Tracon:Workflows` is read like every other section, and its three new refusals stop the host at start.** `UseWorkflows()` read the section with the framework's configuration binder; every other section is read by hand
  and reports the text it cannot read. The difference was measured: `Tracon:Workflows:MaxRunTimeout` of `30` was 30 days and of `24:00:00` was 24 days (every other duration option refuses both, because a limit meant as seconds became a month); `Tracon:Workflows:MaxConcurrentRunsPerTenant` of `abc`
  was a raw `InvalidOperationException` out of the first read of the options, with no list of keys; and an empty value of a number, flag or duration that is not nullable (`Tracon__Workflows__RunTimeout=` set to nothing in the environment, which a template or an orchestrator leaves behind) was the same raw
  exception instead of "not given". All thirteen options are read by the same reader now: text it cannot read stops the host and the message names the full key and quotes the text (`Tracon:Workflows:MaxRunTimeout is '30'`), a key that is empty or blank keeps its default,
  and a value you assign in code after binding wins. What to do: write a duration as a clock time (`00:30:00` for thirty minutes, `1.00:00:00` for a day) and a flag as `true` or `false`; a host that wrote `MaxRunTimeout=30` and
  meant 30 days writes `30.00:00:00`. `ConfigurationPermutationTests` no longer lists workflow options as read by the framework binder, and a key whose empty text throws is a finding of the probe now, where the probe used to skip it.

- **Behavioural breaking change: `Tracon:Workflows` follows no reload, for any reader.** The framework's binder registered a change token source of its own, so a configuration provider that reloads (a file with `reloadOnChange`, a vault) reached the readers that use `IOptionsMonitor` (the run limits a save checks, the resume settings of the job handlers,
  the cap of the request-expiration sweep) and not the workflow runner, which reads `IOptions` and keeps the value it started with. A save could check a new limit while the runner applied the old one. The section is bound by hand now and registers no source: a change to it needs a restart, as for every other Tracon options type, and the save and the runner apply
  the same limits until the next restart. What to do: a host that relied on a reload to change `Tracon:Workflows:RunTimeout`, `MaxRunTimeout`, `MaxSuperSteps`, `ResumeInterruptedRuns` or `MaxResumeAttempts` restarts instead; the change reached the check of a save and the job handlers, and never the runner. A host that registers its own `IOptionsChangeTokenSource<TraconWorkflowOptions>` gets the unsupported half
  of a reload that `TraconOptions` describes. `PackageConfigurationReloadTests` now holds that no Tracon options type has a change token source, and `WorkflowOptionsReloadTests` pins what a reload does to each reader of the workflow options: nothing.

- **Behavioural breaking change: the three limits of `Tracon:InboundTriggers` must be positive.** `MaxBodyBytes` of zero or less refused every request that has a body with `413`; `TimestampTolerance` of zero or less called every request stale and answered `401` to a caller whose signature was right;
  `MaxRequestsPerMinute` of zero or less was raised to one request per minute where it is read. Each looked like a setting that was applied and meant something else, and `ConfigurationPermutationTests` found them the day the section got a name. The options validator refuses them at start, from configuration and from code, and the message names the member and quotes the value.
  What to do: a host that set one of them to zero or below writes the value it meant (`MaxRequestsPerMinute` of `1` is the old behaviour of zero).

- **Behavioural breaking change: four MCP limits of zero or less stop the host at start.** `Tracon:Mcp:MaxToolsPerServer`, `MaxResourceBytesPerResource` and `MaxResourceBytesTotal` of zero or less must now be at least 1, and
  `OAuthTokenSlidingLifetime` must be greater than zero (its documentation already said so and nothing checked it). A tool limit of zero kept no tool (the first tool of a server tripped it, with a warning that quoted the limit),
  a byte limit of zero trimmed every resource to an empty text, and nothing checked the sliding lifetime; nothing said so when
  the host started, and the setting looked applied. `MaxResourcesPerServer` and `MaxPromptsPerServer` keep their documented meaning of zero (keep none).

- **Behavioural breaking change: `RequireProductionProfile()` asks one more decision, `OrphanedRunsAfterRestart`.** A deploy stops the host, and a run in flight gets the cancellation: a model that honours it
  ends the run as canceled, and one that does not leaves the process to end first (the host waits its shutdown timeout, then exits). A crash or a kill does the same. With the state in PostgreSQL, SQL Server or a
  SQLite file, that row is still there when the next process starts, and only run reconciliation closes it; with `Tracon:RunReconciliation:Enabled` at its default of `false` it stays `Running` for ever, counted as
  running and diluting the error rate. The decision list had a row for this only when more than one instance is declared (`UnreconciledRuns`). A host that calls `RequireProductionProfile()`, keeps its state where it
  survives a restart and has reconciliation off stops at start until it sets `Tracon:RunReconciliation:Enabled` to `true` or accepts the risk by name with
  `profile.Accept(TraconProductionRisk.OrphanedRunsAfterRestart)`. It is not asked on the in-memory stores or on a shared in-memory SQLite database (`Data Source=file:<name>?mode=memory&cache=shared`): a restart takes every row with them. It is not asked when `Tracon:Deployment:Instances` is above `1`: `UnreconciledRuns` asks the
  same setting there, so a host that already answered or accepted it is not stopped again. The default does not change (reconciliation writes a heartbeat for every running run, which a development host does not want),
  and a host that does not call `RequireProductionProfile()` changes nothing.

- **A webhook subscription that is already disabled no longer logs "was disabled" for each delivery that fails after it.** `IWebhookStore.RecordSubscriptionOutcomeAsync` answers "this call switched the subscription off", and the
  delivery job writes the warning `Webhook subscription '…' was disabled after N consecutive failed deliveries` when it answers `true`. The PostgreSQL, SQL Server and SQLite statements answered `true` for **every** failed
  outcome of a subscription that was off (an administrator had switched it off, or an earlier failure had), so a delivery that was in flight when the subscription stopped wrote the warning again, with a threshold it had not
  reached. They now answer `true` for the one call that changed `enabled` from `1` to `0`: of 16 concurrent failures at the threshold exactly one answers `true` on every store, and a failure of a subscription that is off is
  counted and answers `false`. The call runs in a transaction on every provider (two more round trips on PostgreSQL and SQL Server, once for a delivery that has run out of attempts).
  What to do: a host that alerts on this warning sees it once per disable instead of once per late failure; nothing to change. A custom `IWebhookStore` that answers `true` for a subscription that was already off fails the four new
  cases of `WebhookStoreContract`.

- **The record a SQL store returns from a write is the row it stored.** `StartRunAsync`, `EnqueueAsync`, `CreateDeliveryAsync` and `IApiKeyStore.CreateAsync` returned the record they had built from the call, and
  `ISessionStore.GetAsync` returned the session with the identifier the caller passed. A SQL store writes a `U+0000` as `U+FFFD`, PostgreSQL keeps microseconds, a JSON column does not keep the caller's spacing, SQL Server reads
  `abc ` as `abc`, and a second `StartRunAsync` of a queued run keeps the first call's `ContinuedFromRunId`; none of that showed in what the call returned, and every later read said otherwise. Each now returns what a read
  an instant later reports (the run's text, start time and continuation link come from the statement's `OUTPUT`/`RETURNING` and the session's identifier from its `SELECT`; the job, the delivery and the API key are read back in the transaction
  that wrote them: the job write, which already ran in a transaction, takes one more statement; the delivery and the API key, which were one statement each, now take a transaction (`BEGIN`, the insert, the read, `COMMIT`).
  What to do: a host that compared the returned record with its input (a `U+0000` in a name, a timestamp with more than six decimals on PostgreSQL) now gets the stored form. The in-memory stores keep the value as given and return it.
  A custom store of any of these five interfaces that returns its input fails the new "returned record equals the record a read reports" cases of the matching contract in `Tracon.Testing.Contracts.Xunit`.

- **The inner exception of a Tracon provider failure is a masked view, and a custom provider reports its keys.** A failure of a model call that has a key to hide used to carry the exception the provider's client threw as its inner exception, so a logger or an error tracker that walks inner exceptions
  property by property (Application Insights, Sentry, Serilog.Exceptions) wrote the text the provider quoted, key included, although `Message` and `ToString()` were already masked. The inner exception of the exception a failed model call ends with (and of the first failure that a
  `TraconProviderUnavailableException` reports for a fallback chain) is now a `Tracon.MaskedFailureView` when the call was made with a key: the full name of the original type, its message and its stack as text with the key replaced, and no exception behind it. A call that has no key to hide (a provider that reports none, a keyless local
  server) keeps the real inner exception. Retry, fallback, the circuit breaker, the workflow node retry and the job worker are not affected: they read the original exception from one place and decide as they did.
  What to do:
  - **If your code catches a Tracon exception and tests its inner exception, test something else.** `ex.InnerException is HttpRequestException` is `false` for a call that had a key; the status, the type and the stack of the original are in the text of the view.
  - **A custom `IProviderRetryClassifier` sees the same shape.** The exception it receives is a copy built for the call with the masked `Message` and `ToString()` and the provider client's own exception as its `InnerException`, so `exception.InnerException is AcmeSdkException` keeps working; the copy was never thrown, so its `StackTrace` and `Data` are empty (read them from `InnerException`). Do not write that inner exception to a log: it holds the provider's text as it was sent.
  - **A provider you wrote overrides `IModelProvider.SetupApiKeys` to be masked.** The member has a default body that returns an empty list, so a provider written before it still compiles, loads and runs, and the key it sends stays readable in a failure's text whenever the service quotes it. Return every static key the provider sends
    when a call has no tenant credential, as it sends it; do not return a token the provider fetches while it runs or a tenant's key. A getter that throws leaves the client without a replacement and logs a warning with the provider name and the exception type. `samples/Tracon.Samples.CustomModelProvider` overrides it.

- **A run that stopped before its row was written is closed without a call to your `IRunStore`; a start with a cancelled token sends nothing.** The writer now knows whether it made the call that opens the row (`StartRunAsync`). A run that never made it still sends its closing event to the event sinks, but no `AppendEventAsync` and no `CompleteRunAsync` follows: the store used to answer "no such run", and the run recording counted a lost record that never existed and waited a quarter of a second before it asked again. A call that was sent counts as sent whatever became of it, so a row the store took before a stop arrived is still closed. `StartAsync` also throws `OperationCanceledException` at once when its token is already cancelled; a store that ignored the token used to open a row for such a run and close it `Canceled`, and the SQL stores already refused it.
  What to do: nothing for a store that honours its token. A custom `IRunStore` that ignored a cancelled token no longer sees `StartRunAsync` and `CompleteRunAsync` for a run cancelled before it began.

### Added

- **`TraconTenantProviderOptions.SectionName` and `TraconInboundTriggerOptions.SectionName`** (`Tracon:TenantProviders`, `Tracon:InboundTriggers`), as every other options type that is bound from a section has. The two sections were bound under a literal in the registration, so the configuration key snapshot and the permutation probe each carried them in a list of their own; both find them by the constant now.

- **`UseProblemDetailsOnDenial()` gives a refused role or policy a `ProblemDetails` body.** The `401` or `403` that a role policy or the base authorization policy produces is written by the ASP.NET Core authorization middleware, and it was empty: the status code and the `WWW-Authenticate` header the scheme sets, with no body and no content type, while Tracon's own refusals (a wrong token, a key without the scope, another tenant) always carried `application/problem+json`. The call wraps the middleware's result handler: the default handler runs first (status, header, a cookie or OpenID Connect redirect and the scheme's challenge events are unchanged) and a `401` or `403` that has nothing written gets a body with a fixed title and sentence that names no role, policy, tenant or user. Only Tracon's management API, AG-UI, MCP, A2A and voice endpoints change (the OpenAI-compatible `/v1/*` endpoints answer in their own error shape, `permission_error` / `authentication_error`); the console shell, the OAuth callback page and your own endpoints answer as before. It is opt-in because `Tracon.Core` registers nothing from ASP.NET Core and `Tracon.AspNetCore` has no registration point that runs in every host; without the call nothing changes. The call may come before or after `AddAuthorization()`, and a result handler you registered yourself wins. The reference host calls it (`Tracon:Demo:ProblemDetailsOnDenial` turns it off).
- **The published document lists the attachment download's wildcard media type, the OAuth callback's HTML page, and the A2A and AG-UI answers.** `GET /api/attachments/{id}` lists `*/*` next to `application/octet-stream` (the stored file's own type is answered), `GET /api/mcp-servers/{name}/oauth/callback` lists `text/html` for its `200` (it listed no content), and in the live document of a host that maps them, the two A2A operations list `application/json` and the AG-UI request lists `threadId` as required. `TraconMcpOAuthCallbackAsync` of `Tracon.Client` therefore returns `Task<string>` (see Upgrading).

- **An upgrade logs each pending migration before it runs and after it ends.** On a database that already holds a migration, the runner writes `Applying migration {Id} {Name} (set {Set})` at `Information` before each pending migration and
  `Applied migration {Id} {Name} (set {Set}) in {ElapsedMilliseconds} ms` after it. A migration that rewrites a large table (a column type change on `runs`) runs for a long time in one statement, and the log used to say nothing between the start of
  the host and the one line `Tracon applied N migration(s)` at the end. A migration that fails has its first line and no second. A new database logs only the closing line, as before.
- **Twenty-three new cases in the store contracts of `Tracon.Testing.Contracts.Xunit`; a custom store runs them with the contract it already derives from.** They pin, in the order of the contracts:
  - `WebhookStoreContract.A_failure_recorded_on_a_subscription_that_is_already_off_does_not_report_a_disable`, `WebhookStoreContract.Exactly_one_of_several_concurrent_failures_at_the_threshold_reports_the_disable`,
    `WebhookStoreContract.A_success_on_an_off_subscription_resets_the_counter_and_reports_nothing`, `WebhookStoreContract.An_unknown_subscription_reports_nothing`: the answer of `RecordSubscriptionOutcomeAsync` is "this call switched the subscription off".
  - `WebhookStoreContract.A_canceled_token_stops_a_delivery_write_and_leaves_no_delivery`, `WebhookStoreContract.A_canceled_token_stops_an_outcome_write_and_leaves_the_counter`, `WebhookStoreContract.Writers_that_save_one_name_at_the_same_time_leave_one_subscription`: a canceled token leaves no trace, and concurrent saves of one name leave one subscription.
  - `WebhookStoreContract.The_created_delivery_is_the_delivery_a_read_reports`, `ApiKeyStoreContract.The_created_record_is_the_record_a_read_reports`, `JobStoreContract.The_enqueued_job_is_the_job_a_read_reports`,
    `RunStoreContract.StartRunAsync_return_value_is_the_run_a_read_reports`, `RunStoreContract.StartRunAsync_return_value_carries_the_continuation_link_the_row_kept`,
    `SessionStoreContract.A_read_by_identifier_answers_with_the_identifier_the_store_holds`: what a write or a read returns is what the next read reports.
  - `JobStoreContract.A_worker_whose_name_differs_only_in_letter_case_does_not_hold_the_lease`, `SingletonLeaseStoreContract.An_owner_whose_name_differs_only_in_letter_case_does_not_hold_the_lease`: a lease owner is compared by code point.
  - `QuotaStoreContract.Writers_that_save_one_scope_at_the_same_time_leave_one_rule`, `RetentionPolicyStoreContract.Writers_that_save_one_target_at_the_same_time_leave_one_policy`,
    `RunScoreStoreContract.Writers_that_score_one_target_at_the_same_time_leave_one_row`, `RunStoreContract.Writers_that_start_one_run_at_the_same_time_each_leave_what_they_know`: concurrent writers of one key leave one record and lose no writer.
  - `RetentionStoreContract.A_sweep_that_names_a_tenant_outside_the_alphabet_is_refused_instead_of_reaching_other_tenants`, `TenantProviderBindingStoreContract.A_provider_name_inside_the_alphabet_is_kept_and_found_in_its_lower_case_form`,
    `TenantProviderBindingStoreContract.A_provider_name_outside_the_alphabet_is_refused_by_every_operation`: tenant and provider names are a closed alphabet.
  - `RunStoreContract.The_non_token_cost_of_a_tree_is_the_exact_sum_of_its_amounts`: the cost a tree reports beyond tokens is the exact sum of its amounts.
- **`Tracon:AgentCache:MaxEntries` (4096) and `Tracon:AgentCache:IdleLifetime` (one hour) bound the compiled agent cache.** When a new entry would pass the limit the entries used least
  recently are dropped, down to a tenth below it, and an entry that was not used for the lifetime is dropped by a check that runs while the cache is in use. A hit takes no lock and allocates nothing.
  Both values are checked when the host starts: zero, a negative value, more than 1,000,000 entries or more than 30 days is refused. New public type `TraconAgentCacheOptions` and property
  `TraconOptions.AgentCache`; the cache stays registered with `TryAdd`, so a registration of your own wins. The two keys are in the `AgentCache` rows of the configuration reference.
- **`Tracon:Observability:MaxTelemetryLaneCardinality` (1024) bounds the provider endpoints and models that get telemetry of their own.** The telemetry of the model calls is kept for each provider, host and port, and the
  telemetry of the agents for each provider, default model, host and port. A tenant administrator who binds a provider endpoint of their own writes the host and the port, and an agent definition names the model, and the
  meters behind them are never disposed (disposing one splits its series): every new value left a set that stayed until the host stopped. Measured live, with a metrics and a trace provider listening (Release, .NET 10): about 9.4 KB for a
  model-call set and about 10.8 KB for an agent set, so 1024 of each is about 20 MiB where the cache of 4096 agents holds about 33 MiB. The model calls and the agents each accept that many distinct endpoints and models. One that comes after
  the limit **keeps its `chat` and `invoke_agent` spans and its metrics and loses its labels**: they name the provider and carry no `server.address` and no `server.port`, the `invoke_agent` span carries no default model (the `chat` span still names the
  model of the call), and every such endpoint is summed into one series for its provider. One `Warning` for each kind names the setting and the limit and never the host, the port or the model. An endpoint that earned its set keeps it for the life of the
  process, so which endpoints carry their labels is decided by which came first and can differ from one start to the next. Everything under the limit is as it was: the span shapes, the attributes and the metrics are unchanged. New public property
  `TraconObservabilityOptions.MaxTelemetryLaneCardinality`; the value is read when the host starts, `0` is valid and labels none, and a negative value or one above 1,000,000 is refused at start.
  What to do: a host whose tenants bind more than 1024 distinct endpoints, or more than 1024 distinct provider, model and endpoint combinations across its agents (one Azure OpenAI resource for each tenant is the likely case), raises the limit; the `Warning` is the sign.
  The limit is separate from `Tracon:AgentCache:MaxEntries`, which bounds compiled agents and not the endpoints they report. A dashboard that groups by `server.address` sees the endpoints over the limit as one series without that label.

- **`Tracon:Idempotency:ReservationTimeout`: a key whose process died is taken over after an hour.** A request reserves its `Idempotency-Key`, runs, and then
  stores its response. A process that died in between left a reservation nobody finished, and every later request with the key answered `409` until
  retention deleted the record. The next request now takes a reservation that is older than `ReservationTimeout` (default one hour, `00:00:00`
  never takes one over), on the memory store and on the three SQL providers; of several requests that race for one expired reservation exactly one
  takes it, and a completed key is never taken over. Keep the value longer than your longest request that carries a key: a request that is still
  running when its key is taken runs a second time. `IdempotencyRequest` gains `ReservationTimeout` for a store you wrote or call yourself;
  New contract tests, which a store you wrote has to pass: `IdempotencyStoreContract.A_reservation_older_than_the_timeout_is_taken_over_by_the_next_request`, `IdempotencyStoreContract.A_reservation_younger_than_the_timeout_is_still_in_progress`, `IdempotencyStoreContract.A_reservation_is_never_taken_over_without_a_positive_timeout`, `IdempotencyStoreContract.A_timeout_longer_than_any_reservation_has_been_alive_takes_nothing_over_and_does_not_throw`, `IdempotencyStoreContract.A_completed_key_is_never_taken_over_however_old_it_is`, `IdempotencyStoreContract.A_taken_over_reservation_belongs_to_the_taker_with_its_own_fingerprint`, `IdempotencyStoreContract.Only_one_of_several_requests_that_race_for_an_expired_reservation_takes_it`, `IdempotencyStoreContract.A_reservation_of_another_tenant_is_not_taken_over`, `IdempotencyStoreContract.A_request_that_was_taken_over_cannot_store_its_response_under_the_new_owner`, `IdempotencyStoreContract.A_request_that_was_taken_over_cannot_release_the_new_owners_reservation`, `IdempotencyStoreContract.A_request_that_was_taken_over_cannot_delete_a_response_the_new_owner_stored`, `IdempotencyStoreContract.The_owner_of_a_reservation_completes_and_releases_it_as_before`.
  `CompleteAsync` and `ReleaseAsync` of `IIdempotencyStore` take an optional `reservedAt`, the `CreatedAt` of the reservation the caller holds: a
  request that was taken over and finishes late changes nothing, so it cannot store its response under the request that took the key or delete
  that request's record. A store you wrote has to take the parameter; `null` keeps the old behavior.

- **`Tracon:RunRecording:SinkTimeout`: a run event sink that does not return no longer stops its run.** Tracon calls each `IRunEventSink` while it holds the
  run's append gate, one event at a time, so a sink that never returned (a lost connection, a full queue it waits on) held every later event
  of the run and the run with them. The writer now waits `SinkTimeout` (default 30 seconds; `00:00:00` waits for ever, which is how it
  behaved, and so does `Timeout.InfiniteTimeSpan` in code, written `-00:00:00.001` in configuration) for one event, then drops that sink for the run as it does for a sink that throws: logged, counted once at the `sink` stage of
  `tracon.run.recording_failures`, the store and the other sinks unaffected. The sink is not told to stop; its call finishes on its own,
  and a failure it ends with is observed rather than reported later as an unobserved task exception. Nothing is remembered between runs: every
  run that meets a sink which does not return waits the whole time on its first event.

- **A stored `Handoff` workflow names who may hand off to whom: `WorkflowDefinition.Handoffs`, with a per-run limit,
  `MaxHandoffs`, that stops a loop of handoffs.** Before, a stored `Handoff` workflow was a star: the first agent could
  hand off to every other agent and none of them could hand off, so a specialist could not return to the coordinator
  and two specialists could not pass a case to each other. The only way out was to leave the stored definition and
  build the graph in code, which loses the console, the versions and the file transfer. `Handoffs` is a list of
  `WorkflowHandoff` (`From`, `To`, an optional `Reason` the model reads as the description of the handoff tool). An empty
  list is the star, so a definition saved before the field existed runs as it did. A save refuses an edge that names an
  agent outside `AgentNames`, an edge from an agent to itself, a pair twice, a blank reason, a first agent with no edge
  out of it and an agent the first agent cannot reach, each with a `400` that names the edge. Edges that let two agents
  hand off to one another can loop and the framework does not count handoffs, so Tracon counts them for each run: the
  handoff past `MaxHandoffs` (10 when left out) is stopped before the framework acts on it and the run ends `Failed`
  with the new error type `handoff_limit_exceeded` (`TraconErrorTypes.HandoffLimitExceeded`, class `QuotaExceeded`).
  A resumed or answered run is a new run and counts from zero. The limit applies to a workflow stored as a definition.
  A `Magentic` definition also takes `MaxStalls` (rounds without progress before a replan, the framework's 3 when left
  out) and `MaxResets` (replans before the task stops, no limit when left out); at the reset limit the run ends
  `Completed` with a message that says it stopped at the limit, in place of the manager's answer. Both are 1 or more:
  a reset limit of 0 stops the task before its first round. The framework's `EnableReturnToPrevious` is not offered:
  a Tracon run starts with no earlier state. The console edits the edges, the three limits and shows the edges in the
  version compare; adding or removing an edge is a different graph for a run that waits, and the editor says so. The
  file of `tracon export` and `tracon import` carries the four fields. New public types: `WorkflowHandoff`, and
  `WorkflowDefinition.Handoffs`, `MaxHandoffs`, `MaxStalls`, `MaxResets`. `MaxIterations` no longer claims to be the only
  guard against a handoff loop.
  A custom `IWorkflowDefinitionStore` keeps the four fields with each version; the new cases:
  `WorkflowDefinitionStoreContract.A_handoff_definition_without_edges_or_a_limit_reads_back_as_the_star_with_no_limit`,
  `WorkflowDefinitionStoreContract.Handoff_topology_and_the_handoff_limit_survive_the_round_trip`,
  `WorkflowDefinitionStoreContract.Magentic_limits_survive_the_round_trip` and
  `WorkflowDefinitionStoreContract.The_handoff_topology_and_the_limits_are_kept_by_the_version_they_were_saved_as`.

- **A definition moves between installations as a file: `GET /api/definitions/export`, `POST /api/definitions/import`,
  `tracon export`, `tracon import`, and a Transfer screen in the console.** Before, an agent built and versioned in a
  development installation could only reach production by retyping it: `GET` returns the detail shape and `PUT` takes
  another, an MCP server's plain header value is never returned, and a version pin carries the source installation's
  number, which names other content in the target. The export writes the agents, workflows, stored skills and remote
  MCP servers of the caller's tenant as one `tracon.definitions` file (format version 1, sorted by name, so the same
  definitions write the same bytes). `?agent=` and `?workflow=` start from named definitions and bring what they need
  (the skills an agent loads, the agents it calls, reviews with or shares instructions from, the MCP servers whose tools
  it uses); `?types=` writes every definition of the kinds named. The import plans every item against the target (`create`,
  `newVersion`, `update`, `unchanged`, `rejected`, `blocked`, `skipped`), validates the whole file as if it were already
  saved, and writes only when no item is refused. `dryRun` defaults to `true`, a dry run needs `Operator` and writes
  nothing (not even an audit line), writing needs `Admin`. Every item passes the **same rules** the save endpoints apply
  (the four rule sets were moved out of their endpoints so both writers call one copy), so an import cannot accept what a
  save refuses. A version pin is translated to the version the target holds, and a pin to a version the file does not
  hold stops the import with `import_pin_untranslatable`. An agent that uses a tool of an MCP server the file would
  create is `blocked` until the servers are imported first (`types=mcpServers`). Importing the same file twice writes
  nothing the second time. A file carries no tenant, history, run, session, `secret`, OAuth token, plain MCP header
  value or script permission; it moves the **names** of the headers and of the configuration keys. A member this version
  does not know, and a `formatVersion` above 1, are refused with `400` that names the path. The stores share no
  transaction: a store that fails part way answers `200` with `partial: true`, and running the import again writes the
  rest. `tracon import` exits `0` valid or written, `1` argument error, `2` could not run, `3` the file is invalid or an
  item is blocked. Nothing in the public API of the server packages changed; `Tracon.Client` and `@tracon/client` gain the
  two operations. The guide *Move definitions between installations* has the rest.

- **A run records the citations the model attached to its answer, and how many of its request's messages each source
  added.** Before, a hosted web search, a file search or a retrieval tool gave the model a source for its claim, and the
  run record kept the claim without the source: an auditor read the record and could not see what an answer rested on.
  Likewise a context provider (conversation memory, a retrieval provider) added messages to the model's request and
  the record held no trace of it. Two reserved `Custom` event types are new in `GET /api/runs/{id}/events`:
  `tracon.citation`, one for each citation, with `title`, `url`, `fileId`, `toolName`, `snippet` and the cited span;
  and `tracon.context`, one for each run, the messages of the first model request counted by source (`External`,
  `ChatHistory`, `AIContextProvider`, with the provider's id). The citation event does not depend on
  `RecordMessageDeltas`, follows `RecordToolPayloads` (a title or a snippet can be personal data), and writes only the
  scheme and host of the address by default: a retrieval tool's citation can point at a signed address whose path or
  query is a credential. New key `Tracon:RunRecording:RecordCitationUrls` (default `false`) turns the whole address
  on; user information (`user:password@`) is never written. The context event carries counts only and is written with
  `RecordToolPayloads` off. A citation shown again by a stream is written once; the OpenAI Responses and Anthropic adapters
  were measured and do not repeat one. Neither event reaches the live run stream. **Every run that calls a model now carries one extra `Custom` event** (`tracon.context`, right after `RunStarted` for a streamed run): a client that counts a run's events, or reads the first `Custom` event as its own, should select by `customType`. New public members:
  `RunEventCustomTypes.Citation`, `RunEventCustomTypes.Context`, `TraconRunRecordingOptions.RecordCitationUrls`.

- **Embedding, image and speech calls and the steps of a workflow are spans of the run trace.** Before, the trace of a
  run held the agent, chat and tool spans and nothing else, so a slow query embedding, a 30-second image or a slow
  workflow step read as one opaque tool span or as a gap. The consumer's `IEmbeddingGenerator` (the `search_knowledge`
  tool, knowledge ingestion), the image generator and a Microsoft.Extensions.AI speech client served as a Tracon speech
  provider now run inside the library's OpenTelemetry ring on the `Tracon` source: an `embeddings` span, and a
  `generate_content` span for an image, a synthesis or a transcription, told apart by `gen_ai.output.type` (`image`,
  `audio`, `text`). A workflow Tracon builds from a stored definition that lists its `nodes` writes `workflow.session`,
  `workflow_invoke` and one `executor.process <step>` span per step; message sends and edge groups are off, because a run
  keeps at most `Tracon:Observability:MaxSpansPerRun` spans. A stored workflow of three steps (two agent steps and one
  function step) keeps 13 spans of the 200. A stored definition that names a pattern (`agentNames` with `Sequential`,
  `Concurrent`, `Handoff`, `GroupChat` or `Magentic`) writes the agents' own spans but no workflow span: the framework
  builds those graphs itself. A graph built in code is the consumer's: Tracon cannot add
  the ring to it, so the trace also listens to the framework's own `Microsoft.Agents.AI.Workflows` source, and a graph
  that calls `.WithOpenTelemetry()` shows its steps while a graph that does not changes nothing. The rings never set
  `EnableSensitiveData`; that switch stays yours, and `RecordSensitiveData` decides what the store keeps. A host that
  already wraps its own generator with `UseOpenTelemetry` sees two spans per call in its exporter, one on its own source
  and one on `Tracon`. An ingestion and the image and voice endpoints run outside any run, so their spans reach your exporter and never a
  stored trace. The rings also publish `gen_ai.client.operation.duration` and `gen_ai.client.token.usage` on the
  `Tracon` meter, as the chat ring already did. No new public type.

- **MCP OAuth works on two instances. Set `Tracon:Mcp:OAuthTokenStore` to `DistributedCache`.** The default, `Memory`,
  keeps today's behavior: a token lives in the memory of the process that obtained it, and only the instance that started an
  authorization can finish it. With `DistributedCache` the token is kept in your `IDistributedCache`, encrypted with
  `IContentProtector`; the key stays in configuration and the token is never written to the Tracon database. The
  provider's redirect may reach either instance: the instance that receives it leaves the code in the cache, the instance
  that started the flow takes it and exchanges it, and the instance that received the redirect shows the result. One
  instance at a time refreshes a token, through a lease in the lease store (`ISingletonLeaseStore`, a SQL provider for a
  lease that two instances share). The application does not start in this mode when no `IDistributedCache` is registered or
  content protection is off, and starts with a warning when the cache or the lease store lives in one process. The new
  `Tracon:Mcp:OAuthTokenSlidingLifetime` (default 30 days) sets how long a token stays in the cache without a read or a write. New public
  types: `McpOAuthTokenStore`, `TraconMcpOptions.OAuthTokenStore` and `TraconMcpOptions.OAuthTokenSlidingLifetime`. In this
  mode the MCP client reads the cache for each HTTP request it sends to the server, because a copy kept in the process
  could refresh with a refresh token the provider has already replaced. Without this setting, a callback that reaches the
  other instance now says that this instance may not have started the authorization and names the setting.
- **The audit trail's hash chain can be signed with a key.** Set `Tracon:Audit:ChainKeyId` to the id of a key whose
  base64 value is under `Tracon:AuditChainKeys:<id>` (at least 32 bytes). New entries are then hashed with HMAC-SHA256 and
  carry the key's id in `keyId`; the key value is read from configuration at start and never written to the database, a
  log, the diagnostics report or a response. A bad key stops the host and the message names the configuration key, not the
  value. `GET /api/audit/verify` checks each entry with the key it names and answers `UnknownKey` for a key the host does not
  hold (a key was removed, or the row's `key_id` was changed by hand; never `Valid`: put the key back and compare the id with your key history), `Broken` for an unsigned entry after a signed one (a downgrade), and counts the
  entries written without a key in `unkeyedEntries`. Entries written before the key was set stay valid and are counted. To
  rotate, add a new key under a new id, point `ChainKeyId` at it and restart, keeping the old value. Turning the key off keeps
  writing entries unsigned and logs one warning per tenant. It protects against someone who can write to the audit table
  but cannot read the host's configuration; it does not anchor the chain outside the database.
- **The rate limit can hold for the whole deployment.** `Tracon:RateLimit:Scope` is new. `Instance` (the default) is
  today's behavior: each process counts in its own memory, so two instances with a `PermitLimit` of 100 admit 200 requests
  per window. `Deployment` counts in the database instead, through the new `IRateLimitCounterStore` (the three SQL
  providers register one that writes the `rate_limit_counters` table), so the limit and its `Tenant` partition hold across
  every instance. One setting covers both limiters, the one on the endpoint groups and the one on the inbound trigger accept
  endpoint, and it costs one database write for each counted request. `QueueLimit` above `0` together with `Deployment`
  stops the application at startup, because a database counter has no waiting line. Without a SQL provider the counter is
  still in the memory of the process and the application logs a warning at startup. If the counter store fails, the
  instance applies its own in-memory limit for that request, the limit is never lifted and no request is refused for it, and
  the new `tracon.rate_limit.store_failures` counter (tag `tracon.rate_limit.limiter`: `endpoint` or `trigger`) counts it.
  The stored window never moves back, so keep the instances' clocks synchronised: a clock that jumps far ahead holds the
  partition's counter until real time catches up, and the application logs a warning when the stored window is more than one
  window ahead of an instance's own.
  To count somewhere else (Redis, for example), implement `IRateLimitCounterStore`; `RateLimitCounterStoreContract` checks
  the atomic count with 64 parallel callers. See [Rate limits across instances](/guides/multiple-instances/#rate-limits-across-instances).
- **The management API and the AG-UI endpoint keep a rate-limit counter each**, with either scope. This was already so and
  is now written down: an AG-UI request does not spend the management API's window.
- **The console's Audit screen has a Verify chain button** that runs the walk and shows the status, the entries checked,
  the unsigned entries and the first failing entry.
- **A tenant can have a tool policy: the tools its runs may call.** `ITenantToolPolicyStore` (in memory by default, and on
  PostgreSQL, SQL Server and SQLite through a new `tenant_tool_policies` table) holds two closed lists per tenant: the
  tool names it may run and the permissions it holds. A call passes when its tool name is listed or the permission its
  tool declares is granted; two empty lists refuse every tool. It is a gate **in front of** `IToolAuthorizationHandler`,
  not a replacement: a call needs both to allow it, and a call the policy refuses is not shown to your handler. It
  covers the tools the handler is asked about (tools registered in code, MCP tools, the `file_access_*` tools of a
  session workspace, `search_knowledge` and `search_conversation_memory`). A refused call is an ordinary tool result
  (`This tool is not enabled for this tenant.`) recorded with `authorizationDenied`, and a store that cannot be read
  refuses the call and logs an error. The policy is read on every call, so a saved policy applies to the next one.
  A tenant with no policy passes, so nothing changes until one is saved. Manage it with `GET`, `PUT` and `DELETE
  /api/tenants/{tenantId}/tools` (`SecurityAdmin`, and platform authority for another tenant; saves and deletes are
  audited as `tenant_tool_policy.save` and `.delete`) or in the tenant panel of the console. The new migration adds one
  table on each provider and changes no existing table.
  A store of your own implements `ITenantToolPolicyStore` and passes the new `TenantToolPolicyStoreContract` in
  `Tracon.Testing.Contracts.Xunit`: `TenantToolPolicyStoreContract.A_policy_is_deleted_whatever_case_the_caller_uses`,
  `TenantToolPolicyStoreContract.A_policy_saved_under_a_different_case_replaces_the_existing_one`,
  `TenantToolPolicyStoreContract.A_tenant_is_matched_case_insensitively`,
  `TenantToolPolicyStoreContract.Concurrent_saves_for_one_tenant_leave_one_whole_policy`,
  `TenantToolPolicyStoreContract.Deleting_the_policy_removes_it`,
  `TenantToolPolicyStoreContract.Each_list_is_kept_apart_from_the_other`,
  `TenantToolPolicyStoreContract.Saved_policy_is_read_back_with_both_lists_in_order`,
  `TenantToolPolicyStoreContract.Tenant_with_no_saved_policy_has_none`,
  `TenantToolPolicyStoreContract.Two_empty_lists_are_a_policy_and_not_the_absence_of_one`,
  `TenantToolPolicyStoreContract.Upsert_replaces_the_existing_policy` and
  `TenantToolPolicyStoreContract.Upsert_returns_the_canonical_tenant`.
- **`Tracon:Tools:RequireTenantPolicy` makes a tenant with no tool policy run no tool.** Off by default. Turned on, a
  tenant without a policy row is refused on every tool the policy covers, and the default tenant needs its own row. The
  refusal text names the setting. Saving a policy is never blocked by it. It is the second answer to the
  `UncheckedToolCalls` decision of `RequireProductionProfile()`, next to registering your own handler; no new risk was
  added, so no host that started before stops. A value the binder cannot read (`yes`) stops the host at startup.
- **`Tracon:TenantProviders:RequireEgressPolicy` makes a tenant with no egress policy call no provider.** Off by default,
  so nothing changes until it is turned on. Turned on, a tenant without a policy row is refused on every path to a
  provider (the agent's model and its fallbacks, the summarizer and loop judge, image, speech, live voice and
  embedding), and a provider binding cannot be saved for it. The default tenant is a tenant too and needs its own row.
  The refusal is the same `TraconTenantProviderRefusedException`, and its message names the setting. An empty policy
  still forbids everything, and a tenant with a policy is judged by its list alone. Set it with the new
  `TraconTenantProviderOptions.RequireEgressPolicy`. It is the answer to the `UnrestrictedTenantEgress` decision above.
  A value the binder cannot read (`yes`) stops the host at startup instead of leaving the switch off.
- **A factory agent can declare its model: `AddAgent(name, model, factory)`.** Tracon builds the chat client for the model,
  with the tenant's own provider key and the tenant's egress policy, and hands it to the factory as
  `AgentFactoryContext.ChatClient` (the new `AgentFactoryContext` also carries `AgentName`, `Services` and `Model`). The
  declared model is the model of the agent in the catalog, so the run record names it and prices the run, the cost quota
  stops the agent, and `POST /api/agents/{name}/estimate` answers (it returned `400` for a factory agent). The factory can
  await: `Func<AgentFactoryContext, CancellationToken, ValueTask<AIAgent>>`. Before, a consumer who built an agent with
  code lost the tenant's key, the egress policy and the cost, and had to write an `IAgentSource` to win them back. A
  request field on the binding (`Temperature`, `TopP`, `TopK`, `MaxOutputTokens`, `Seed`, the two penalties,
  `StopSequences`, `ToolMode`, `AllowMultipleToolCalls`, `ReasoningEffort`, `ReasoningOutput`, `ResponseFormat`) is
  refused when you register, with the field named: the factory builds its own `ChatOptions`, so Tracon would ignore the
  value. Tracon keeps neither the agent nor the client between calls, because the client holds the key of one tenant. It
  warns once for the agent name when the agent does not use the client it was given.
- **A tool can take its dependency at setup: `AddTool(provider => tool)`.** The factory gets the host's service provider
  when Tracon builds its tool registry at start; `AddTool(provider => tool, options => …)` sets the approval, effect,
  permission and the other policy. A tool gets an empty provider at call time, so the way to give it a dependency used to
  be a service registration whose factory returned a `TraconToolRegistration`. A factory that asks for `IToolRegistry`, or for a
  service that needs it, stops the host with an error that names the cause; without that check the host start did not
  finish. A factory that returns `null`, or a tool with an invalid name, stops it as well.
- **A guide for a team that built agents with `AddAIAgent`: [Move an agent from AddAIAgent to
  Tracon](https://tracon.dev/guides/from-maf-hosting/).** It maps `AddAIAgent`, `WithAITool`, `WithSessionStore` and
  `AddWorkflow` to the Tracon call for each, and says what the move keeps and gains. Tracon does not read `AddAIAgent`
  registrations.
- **`dotnet new tracon-api --model <name>` writes the chat model to `appsettings.json`.** The value lands in the
  provider's `DefaultModel` (Azure OpenAI: `DefaultDeployment`), JSON-encoded, so a name with a quote or a backslash
  stays a valid file. It is not a `secret`. The first answer now takes five commands and no code edit:
  `dotnet new install`, `dotnet new tracon-api --model`, `cd`, `dotnet user-secrets set`, `dotnet run`. The template
  README no longer asks for `dotnet user-secrets init`: the generated project file already carries its `UserSecretsId`.

- **A catalog entry can name the request fields its model rejects: `ModelDescriptor.RejectedSamplingFields`.** A model
  decides what it accepts, not the API surface: `openai` sends `stop`, and the three models of the OpenAI account used for
  the measurement answer it with `400 unsupported_parameter`.
  `Tracon:Providers:{Provider}:Models:{n}:RejectedSamplingFields` takes a name or a comma-separated list
  (`"StopSequences"`, `"Seed, StopSequences"`); a name that does not exist, and a number with bits no field owns, stop
  startup. A definition that sets a listed field for that model, on the primary model or on a `Fallbacks` link, does not
  compile; `POST /api/agents/validate` reports `sampling_field_rejected_by_model` at the field's path
  (`model.stopSequences`) and a save returns `400`. Left out (`None`), the catalog checks nothing, as before.
  `GET /api/models` returns the value as a string of names, and `Tracon.Client` has it as
  `ModelDescriptor.RejectedSamplingFields` (`string`). The sample catalog marks the three measured models.
- **A provider can state the value ranges its API surface accepts: `ISamplingSupport.SamplingLimits`.** The new
  `SamplingLimits` record (`MinSeed`, `MaxSeed`, `MaxStopSequences`) states no limit by default, and the member has a
  default body, so an `ISamplingSupport` implementation written earlier compiles and runs unchanged. A definition whose
  seed or number of stop sequences is outside a stated range does not compile, validation reports
  `sampling_value_out_of_range` at the field's path, and a save returns `400`; a `Fallbacks` link is held to the range
  of its own provider. `google` states a 32-bit seed and five stop sequences; `openai` (OpenAI's own service, not a
  compatible server) and `azure-openai` state four stop sequences; `anthropic` and compatible servers state none. The
  Google.GenAI client library does not check the seed: it narrowed `3000000000` to `-1294967296` and the run went on.
  The ranges are not part of `GET /api/models`.
- **A prompt-cache write is priced: it is the fourth term of a run's cost.** Anthropic bills a write to its
  prompt cache apart from plain input, by how long the entry lives (1.25 times the input price for five
  minutes, 2 times for one hour), and Tracon counted the written tokens at the plain input price.
  `RunUsage.CacheWriteInputTokens` and `RunUsage.CacheWriteLongInputTokens` now hold the tokens written with the
  short and the long time to live (both inside `InputTokens`, like `CachedInputTokens`), and
  `RunCost.CacheWriteCost` holds the charge, with the prices that produced it
  (`CacheWritePricePerMillionTokens`, `CacheWriteLongPricePerMillionTokens`). `RunCost.Total()` and
  `RunTreeCost.Total()` add four terms, and so do the cost quota, the webhook total, the statistics, the run
  tree, the read view `runs_v1` and the console. Set the prices with `CacheWriteCostPerMillionTokens` and
  `CacheWriteLongCostPerMillionTokens` on a catalog row (`Tracon:Providers:Anthropic:Models:*`) or a
  `Tracon:Pricing` entry (short keys `CacheWrite` and `CacheWriteLong`). A class with no price keeps its
  tokens in the full-price input charge, so a setup that sets none computes the cost it computed before, to the
  last digit, and no run falls to `Unknown`. `RunStatistics` gains the totals `CacheWriteInputTokens` and
  `CacheWriteLongInputTokens`. `Tracon.Anthropic` reads the split by time to live from the raw usage of every
  call, streamed or not; when an SDK or API leaves it out, the whole write counts under the time to live of
  `anthropic.promptCaching.ttl` (the short one when it sets none) and a warning is logged once.
- **`TraconUsageCounts`: provider-independent keys for cache writes.** A model provider that bills a cache
  write reports it by adding the tokens to `UsageDetails.AdditionalCounts` under
  `TraconUsageCounts.CacheWriteInputTokens` (and `CacheWriteLongInputTokens`, for a provider with a second time
  to live). Tracon reads them in one place, so every provider gets the same pricing.
- **`RunEventCustomTypes.OutputFiltered` (`tracon.output.filtered`): a run records when a provider's content filter
  stops an answer that already has text.** The run still completes with the partial answer. The payload holds the
  `provider` and never the answer, and it survives `RecordToolPayloads = false`. The agent run stream
  (`POST /api/agents/{name}/run`) sends the event as a `custom` frame right before `done`, next to
  `tracon.output.truncated`, with the same data `GET /api/runs/{id}/events` serves; a structured response gets the
  event too, and the structured-response validator still decides whether the document is usable. A filtered answer with
  no content at all still fails the run as `content_filtered`.
- `FakeModelProvider.CallsTool(name, arguments, inputTokens, outputTokens)` and
  `FakeModelProvider.CallsTools(inputTokens, outputTokens, calls)`: a turn that asks for tools reports its token usage,
  so a test of the token budget, the usage or the cost goes through the path a real provider takes.
- A skill script that the run tree's budget refuses writes a `script.denied` audit entry, as every other refused script
  does. The exception and its `run_budget_exceeded` identity are unchanged.

### Changed

- **A data subject export, preview and erasure now count the conversations they could not look up.** A session's internal chat history is found by restoring the session through its own agent. When that agent is no longer registered (deleted or renamed), or the saved session state cannot be restored, the session was skipped with a log line and the call answered `200`, so a caller could read it as "everything is gone". The session is still skipped, and now counted: `DataSubjectErasureResult` has a required `unresolvedConversations` (`int`, an upper bound) in the result of a preview and of an erasure, the `data_subject.erase` audit entry carries it in its `after` text, and an export writes the `X-Tracon-Unresolved-Conversations` response header on every `200` response (`0` included). An erasure deletes the session row and leaves the conversation of such a session; register the agent again and erase afterwards, and the conversation goes with it. A session of another tenant is never counted, so the answer is the one an id that does not exist gets. An agent that is registered but cannot be compiled still fails the whole call with `400` and nothing is read, deleted or written to the audit trail; the `400` is now declared in the OpenAPI document of both endpoints (`TraconExportDataSubjectAsync` and `TraconEraseDataSubjectAsync` throw `TraconApiException<ProblemDetails>` for it), and `@tracon/client` gets `unresolvedConversations` in `schema.ts`. What to do: if you deserialize the erasure result with a strict contract of your own, add the field.

- **On SQLite a list of runs allocates about 0.7 KB more per row.** The total cost of each row is now added as exact decimals by a function of the connection (`tracon_decimal_sum`), which reads the seven cost columns as text, parses them as `decimal` and formats the sum: 200 runs with `Take = 50` measured 50 200 B before and 84 728 B after, 1.02 ms and 1.07 ms. PostgreSQL and SQL Server are unchanged.
- **The job worker's poll and MCP tool discovery wait on the registered `TimeProvider`, and read their interval again on every tick.** Both waited on the system clock whatever `TimeProvider` the host registered, so a test host that registered a fake clock could drive the worker's other timers (a job's time limit, its lease renewal, its cancel watch) but not the poll that leases the job, nor the refresh that lists the MCP tools. A host whose registered provider has manual timers (`FakeTimeProvider`) now advances them by `PollInterval` and `Tracon:Mcp:RefreshInterval`; a host on the system clock sees no difference. The interval is read from the options on every tick and pass, so an options monitor that changes `PollInterval` or `RefreshInterval` applies it to the next wait (a value a timer cannot take is ignored, and the loop keeps the interval it has). Nothing in Tracon reloads these options from configuration on its own.
- **The compatibility page now lists which platforms were run, and which were not.** *Verified platforms* gives, for PostgreSQL 12 to 18 (and 18 with the `tr-TR` ICU locale),
  SQL Server 2017, 2019 and 2022 (and 2022 with `Turkish_CI_AS`), SQLite 3.33 to 3.53 and the process cultures `tr-TR` and `de-DE`, the test project that proves the row, the result
  and the date; Windows, a Linux run on GitHub, PostgreSQL 11 and Azure SQL are listed as not verified. Two exceptions are written out: SQL Server 2017 applies every migration and passes
  all but two tests, which pin an error number that is 2019 and later; SQLite 3.35 applies every migration but fails two tests (a key revoked while its last use is written ends with
  `database is locked`; a stored `1e300` reads back one unit in the last place off) and 3.44 passes all of them; below 3.35 the migrations stop at `0030_job_handler_key`, which needs
  `ALTER TABLE … DROP COLUMN`. Nothing in the packages changed.
- **The run event stream tells a client that reconnects on its own how long to wait.** `GET /api/runs/{runId}/events` opens with a `retry: 3000` block, with or without
  `Last-Event-ID`, so every client of an instance that restarted waits the same, known time instead of the default of its own browser. The block carries no data and dispatches no
  event: `readSse`, the `Tracon.Client` stream readers and every reader that follows the SSE rules drop it. Before this release the `Tracon.Client` raw-frame reader
  (`<operation>StreamAsync`) yielded a block that only sets `retry:` as a frame of its own; it skips it now, like a keep-alive comment. The streamed answer of
  `POST /api/agents/{name}/run` and the workflow follow stream are not resumable and do not send it. The `: waiting` comment on every idle poll is unchanged.
- **A project pinned to `LangVersion` 9 can compile the files the source generator writes.** The wrapper the generator added for a `[TraconTool]` method used a file-scoped
  namespace, which is C# 10, so a project on C# 9 built against every Tracon package and failed on that one generated file (`CS8773`). It uses the block form now. The
  lowest language version the packages accept is 9 (the public API uses init-only setters); see *C# language version* in the compatibility reference.
- **The two SQL lease stores read their clock through `TimeProvider`.** `SqlSingletonLeaseStore` and `SqlJobStore` take the clock a host registers, as `SqlApiKeyStore`
  already did; a host that registers none keeps the system clock. Nothing changes by default. A lease is still stamped and compared with the clock of the node that
  runs the statement, and measurement on PostgreSQL 18 and SQL Server 2022 shows what that costs when two nodes disagree about the time: a single-executor lease is
  taken from its live owner only past two thirds of the lease in skew, and a **running job** is taken (as attempt 2, the first node's completion refused) by a node
  whose clock is ahead by more than the time left on the job lease. The measurement took a freshly leased job (five minutes by default); the owner renews every third of
  the lease, so the time left is between two thirds of the lease and all of it. Keep the clocks of every instance that shares a database synchronized.
- **The in-memory stores fold the tenant identifier the way the SQL stores do.** `Acme`, `acme` and `ACME` are one tenant in every store now, and the sessions, runs,
  definitions and other records the in-memory stores keep carry `acme`. Before, 28 in-memory stores compared the tenant as written, so a host that used them (the default of `AddTracon()`, `TraconTestHost`, a local job) saw
  a different tenant per spelling where the same code on PostgreSQL, SQL Server or SQLite saw one. The HTTP layer already resolved the tenant to the folded form, so a
  request through the endpoints is unchanged; the difference shows in code that calls a store with a tenant it spelled itself. The in-memory job store counts the leases of
  a tenant for `TenantCap` by the folded form, and its comparison no longer ignores case, since the stored value is already folded.
  A custom `ITenantContext` that returns a spelling the rule would change (`Acme`) now gets `acme` back in the records, where the in-memory stores used to return its
  own spelling; the services that compare a record's tenant with the context's as text (`ConversationBranchService`, `RunReplayService`, `ChildAgentInvoker`) refuse the
  record, as they already did with the SQL stores. Return the folded form from the context.
- **The knowledge-base errors name the package that supplies the store.** The `501` answer of the knowledge
  endpoints, the `TraconException` of the knowledge service and the compile error of an agent that asks for semantic
  search now say "the `Tracon.PostgreSql` package, `UsePostgreSql()`". The status code and the title are unchanged. The
  production warning about non-persistent storage and the warning about a session workspace on the in-memory file store
  name the package of each `Use*` call they suggest.
- **Every example reads the provider key from `Tracon:Providers:*`.** The XML examples, the package READMEs and the
  guides read the key as `OpenAI:ApiKey` straight from the configuration, a key nothing binds. They now use the section overload
  (`GetSection(OpenAIProviderOptions.SectionName)`) or the key `Tracon:Providers:OpenAI:ApiKey`. Pages that call
  `UsePostgreSql` now name the `Tracon.PostgreSql` package, and the root README no longer says "two lines".
- **Dependencies move to the newest releases of the runtime stack.** Microsoft Agent Framework `1.25.0` to `1.26.0`
  (Hosting `1.26.0-preview.261023.1`, Hosting.OpenAI `1.26.0-alpha.261023.1`), the .NET platform packages `10.0.13` to
  `10.0.14`, `Anthropic` `12.58.0` to `13.3.0`, `Google.GenAI` `1.26.1` to `1.27.0` and `Azure.Core` `1.63.0` to `1.64.0`.
  Anthropic 13 is the one that changes behavior; see Upgrading. The test and build tools stay where they are.
- **`SamplingFields` has two more members, `Temperature` and `TopP`,** so a provider can say that its API surface does not
  send them (the `anthropic` provider does not). `GET /api/models` and the configuration value of
  `RejectedSamplingFields` accept the two names as well.
- **`POST /v1/responses` reports a cut-off or filtered answer as `incomplete`.** Microsoft Agent Framework wrote
  `status: "completed"` (and `response.completed` on a stream) for every finish reason. An answer the model cut off at
  its output token limit or its context window now has `status: "incomplete"` and
  `incomplete_details.reason: "max_output_tokens"`; an answer a content filter stopped after it wrote text has the
  reason `content_filter`. The message item that was cut is `incomplete` too, and a stream ends with
  `response.incomplete` in place of `response.completed`, as OpenAI's own stream does. Only the answer's final model
  call decides, so a tool turn or an earlier loop iteration that hit the limit changes nothing, and the status does not
  depend on run recording. **Upgrade note:** a client that took `status == "completed"` to mean a whole answer now sees
  the truth for these answers. The OpenAI Python SDK's `stream.get_final_response()` now raises `RuntimeError` when the
  stream ends with `response.incomplete`, as it already does against OpenAI's own incomplete stream: read the `response`
  of the last event of the stream instead.
- **The `custom` frames of the agent run stream come from a list of three types.** `tracon.output.filtered` joins
  `tracon.output.truncated` (always) and `tracon.quota.threshold` (with `PublishThresholdToRunStream`). A client that
  reads frames by name and ignores an unknown `customType` needs no change; a client that assumed the list holds two
  types should handle a third.
- `FakeModelProvider.CallsTool(string, object? = null)` is now two overloads, `CallsTool(string)` and
  `CallsTool(string, object?)`. Existing calls compile and bind as before, and the compiled signature of the
  two-argument call is unchanged.
- The description of `GET /api/runs/{runId}/tools` and the documentation of `ToolInvocationRecord.Duration` no longer
  say that a run that does not stream has no duration (no schema change).
- Diagnostic and validation message text no longer names decisions, phases or documents. The `TRC0007` message, the
  instance-method error of `AddToolsFrom`, the two schema-name validators (`TraconPostgreSqlOptions.SchemaName` and
  `TraconSqlServerOptions.SchemaName`) and the descriptions of the `tracon.run.cost`, `tracon.judge.cost` and
  `tracon.judge.score` instruments say the reason in a clause instead. The codes, severities and metric names are unchanged;
  a test or an alert that matches the old message text needs the new text.

- **Documented: a change to the configuration needs a restart, for every options type.** Tracon binds its options by hand when the host starts and registers no `IOptionsChangeTokenSource`, so a configuration provider that reloads (a file with `reloadOnChange`,
  a vault) changes `IConfiguration` and not the options Tracon reads. Several readers look an option up on every call, which looked like live reconfiguration; it never was. The configuration reference says so now, and so does the
  XML documentation of `TraconOptions`, `TraconWorkflowOptions`, `TraconModelConcurrencyOptions` and the circuit breaker's `Enabled`. `UseWorkflows()` read its section through the framework's configuration binder and was the one exception; it is bound by hand now (see *Upgrading*), so the
  statement holds without one. A host that registers its own change token source for a Tracon options type gets an unsupported half of it: the monitor sees the new value, the model concurrency limit keeps the semaphore of its first call, and
  a new value that fails validation makes every later read of that options type throw (every model call, for `Tracon:ModelConcurrency`). `ConfigurationReloadTests`, `PackageConfigurationReloadTests` and `WorkflowOptionsReloadTests` pin all of it, so a release that supports reload has to
  decide each reader and change the documentation.

- **`Tracon.Workflows` no longer depends on `Microsoft.Extensions.Options.ConfigurationExtensions`.** The package was added for `BindConfiguration` and nothing else used it. The package stays in the graph of a host that has `Microsoft.Extensions.Logging.Configuration` or `Microsoft.Extensions.Diagnostics`; the dependency list of `Tracon.Workflows` is one entry shorter.

### Removed

- `Tracon.Abstractions`, `Tracon.AGUI`, `Tracon.Anthropic`, `Tracon.AspNetCore`, `Tracon.Azure`, `Tracon.Client`,
  `Tracon.Core`, `Tracon.Google`, `Tracon.Mcp`, `Tracon.OpenAI`, `Tracon.PostgreSql`, `Tracon.SqlServer`, `Tracon.Sqlite`,
  `Tracon.Testing`, `Tracon.Testing.Contracts.Xunit`, `Tracon.UI`, `Tracon.Voice`, `Tracon.Workflows`: the `net8.0` and
  `net9.0` targets. Microsoft support for .NET 8 and .NET 9 ends on 2026-11-10; the `1.0.0-preview.3` notes announced the
  drop for the first release after that date, and it no longer waits for it. Every package now targets `net10.0` only,
  and the meta package `Tracon` carries one `net10.0` dependency group.

### Fixed

- **On Windows, the end of a quota period in a time zone that moves its clock at midnight (Egypt, Chile) was one millisecond late.** Windows writes such a rule as 23:59:59.999 of the day before and the zone moves the clock at that millisecond, so a tick before the end the old period was already over, and the `Retry-After` of a quota rejection named an instant just after the new period had begun. The end is now the first tick of the next date. Linux and macOS read the same zones from the IANA rules and were not affected.

- **The A2A agent card now carries the agent's description and version.** The card took them from the agent catalog once, while the endpoints were being mapped, which is before the host takes a request. The read was skipped there on every host (a host with SQL has not run its migrations yet; a host without SQL had not opened its schema gate), so every card gave the agent's name as its description and `1` as its version, and an edit of a stored agent never reached it. The card is now built when it is requested, from the catalog entry as it is then; the response stays `private, max-age=300` on the caller's side, so a caller asks again at most every five minutes. An agent the catalog does not hold still gets its name and `1`.
  What to do: nothing; a caller that read the name as the description now reads the description.

- **On SQL Server, starting a queued run no longer makes a concurrent event append or read of the same run a deadlock victim.** A queued run is written twice: when it is queued, and again by the worker that runs it, which also sets the time the run started. That second write moves the row in the clustered index of `runs` (keyed on `started_at`) and rewrites the entry of `runs_pk` that points to it. An event append (the check of its foreign key) and a read of the run take the shared lock of `runs_pk` first and the one of the clustered row second; the write took them the other way round, and the server picked the append or the read as the victim. The store sent the statement again, so a caller saw a retry and not an error, but every retry is a wasted round trip and a wait of up to a few tens of milliseconds. The write now takes its exclusive lock on the `runs_pk` entry first, so the two orders can no longer cross. Measured on SQL Server 2022, over 3,000 rounds that each pitted the second write of one run against six event appends and six reads of it: 191 deadlock victims before, none after (two runs). There is no schema change and no migration. PostgreSQL and SQLite were measured with the same race, and with several writers starting one new run at once, and had no failure and no missing run.
  What to do: nothing.

- **A caller can no longer fill the compiled agent cache by inventing run cultures.** The `culture` of a run request is free text, and the cache used it as written as part of its key: the same instructions under `culture=a1`, `a2`, ... were a new cache slot each, so one tenant could fill the cache that every tenant shares (4096 entries by default, `AllowedTenants` set or not) and push the compiled agents of the others out, which cost each of them a compilation and a few KiB. The key is now the `InstructionsByCulture` entry the culture selects (matching is case-insensitive, `tr-TR` falls back to `tr`, anything that matches nothing uses the default instructions), so a definition has at most one slot per entry plus one for the default, and the agent is compiled from the same value the key names. A culture whose part before the first hyphen is white space (`" -x"`) no longer selects a dictionary key made of white space.
  What to do: nothing; the instructions a run gets are the ones it got.

- **A background loop whose options cannot be read for one tick no longer ends.** A configuration source that reloads makes the options monitor throw `OptionsValidationException` on every read after a value the validation refuses; saving `appsettings.json` with `Tracon:Workflows:RequestExpirationScanInterval` set to `00:00:00` was enough to stop the workflow request-expiration sweep, and the host with it by default (`Tracon:Workflows` follows no reload any more, so this now needs a change token source the host registered itself). The approval-expiration and run-reconciliation scans, the job worker and the database-backed gauges read their options at the top of the tick the same way. Each now skips the tick it cannot read, writes one warning for a refusal that repeats, and works again on the first tick with a valid value. The job worker reads its options once per tick and runs the jobs that tick leased on that view; a job used to read them again when it started and, if they had become unreadable in between, stayed leased until the lease ran out.
- **Disposing a model fallback client, an MCP tool catalog or an MCP connection no longer fails the call that is inside it.** The call released a gate the dispose had closed and got an `ObjectDisposedException` in place of its own result. The three gates are binary locks that hold nothing to release and are no longer disposed.
- **The in-memory audit log no longer reports a gap in an intact chain when two entries carry the same instant.** `VerifyChainAsync` ordered the entries by `CreatedAt` and broke a tie by identifier, but the chain is in the order the entries were written; whenever the
  second entry's identifier sorted lower it was checked first and the verification answered `Gap` (about one run in five of the contract case with two long labels). A tie now keeps the order of the chain.
- **On SQL Server, a store call that is one statement is sent again when the server picks it as a deadlock victim; it used to throw `SqlException` 1205 at its caller.** A transaction was sent again for a long time (an upsert, a
  multi-statement write), but an event append, a read and a delete were not. The second start of a queued run writes the time the run started, which moves the row in the clustered index of `runs` and so rewrites the
  entry of `runs_pk`; an event append (its foreign key check) and a read of the run take the shared lock on `runs_pk` first and the clustered row second, and the two orders cross. Measured with the `system_health`
  deadlock report: 6 victims in 300 rounds (2 appends, 4 reads) when the second write changed `started_at`, none when it did not. The run event writer takes its first failed append for a store failure and drops the rest of the run's
  events, so a run could lose its tail. Such a statement is now sent again on a new command, up to five attempts with a random pause (an error that is not a deadlock, and the fifth victim's, reach the caller unchanged); a read builds a new
  list on every attempt. PostgreSQL did not produce a victim in the same race, and on SQLite a repeat would multiply the busy timeout, so they keep sending only what they sent. The report of a job item is two statements on SQL Server and SQLite
  and runs in a transaction now: sending the whole text again after the second statement was the victim counted nothing (measured), because the first had committed.
- **A retention sweep for one tenant no longer reaches the rows of a tenant whose name only looks the same to the database.** On SQL Server, whose default collation ignores case and width, `tenant_id = @tenant_id` was true for `acme` and for
  the same name with a full-width `a`, so the sweep for one counted and deleted the rows of the other (measured on `jobs` and `sessions`: 2 rows where 1 was expected). The stores never write such a name, but a row from an earlier release or from a
  script can hold one, and the migration check that rejects it runs only when migrations are applied. The sweep adds a binary condition to the one the index serves.
- **`GET /api/runs` and `GET /api/voice/sessions` answer `400` for a `sessionId` filter of more than 200 characters or one that starts or ends with whitespace.** SQL Server ignores trailing spaces in a comparison of any collation, so the filter `abc ` returned the
  session `abc` there and nothing on the other stores; every other entry that carries a session id already refused the edge. An empty filter is still no filter.
- **Compiling an agent no longer leaves a telemetry meter and an activity source behind, so dropping an agent from the compiled-agent cache frees its memory.** The chat client that writes the `chat` span and the
  `gen_ai.client.*` metrics of every model call was built again with every model-call pipeline, and the library makes a `Meter`, an `ActivitySource` and four histograms in its constructor and frees them only when
  the client is disposed. The runtime keeps both in process-wide lists until then, and a compiled agent is dropped, never disposed, because a run may still hold it. The bounded cache therefore bounded the agents and not what
  each of them left behind: every (tenant, agent) compile left one set, a compile after an eviction left another, and so did every model client a request builds and throws away. A host with more active (tenant, agent)
  pairs than the cache holds compiled again on every request and left a set on every request (a 10 000-tenant soak measured 2.2 instrument announcements and 2.6 KiB of live heap per request). Measured: 1 000 compiles through a cache
  limited to 8 entries left 1 000 live instruments and 1 000 activity sources; 300 tenants through the HTTP stack left 300; 300 calls of `POST /agents/validate` left 900 (three clients each); about 3 000 bytes per client
  was held at least, and about 7 KiB with the OpenTelemetry SDK listening. The client is now shared, one for each provider and endpoint (`gen_ai.provider.name`, `server.address`, `server.port`), and each call carries the
  target pipeline it belongs to, so a call of one tenant never reaches the pipeline of another. The client sits where the pipeline's own client sat, below the run budget, the response cache and the hosted tool ring and above the content guard, so a response cache hit and a turn the budget
  refuses still open no `chat` span, record no duration and log no operation error. Span names, kinds, parents, attributes, events, the metric instruments and their tags are the ones a client built for the
  pipeline alone wrote (compared for a response, a stream and a failure, with and without a default model, a model named by the call, an endpoint and a port), and the pipeline the registry builds is tested with the
  budget, the cache and the hosted tool ring turned on. The client is never disposed while the host runs: with the
  OpenTelemetry SDK 1.20.1 a meter disposed after its work retires its series, so every call would have become a series of its own.
  - **`GetService<OpenTelemetryChatClient>()` on a client the registry built returns `null`.** The client is shared by every pipeline of the host, and a flag set on it would reach the pipelines of every tenant. `GetService<ActivitySource>()`
    still answers with the source the spans go to.
  - **The instruments now grow with the provider endpoints the host talks to, not with the compiles.** There is one set for each provider and each distinct host and port. A tenant administrator who writes its own
    endpoint into a provider binding chooses how many: every new host name or port opens a set that stays until the process ends (about 3 KB, about 7 KiB while an OpenTelemetry SDK listens). The endpoint check requires an
    absolute address and refuses a literal address the egress policy forbids; it does not limit the number of endpoints, `Tracon:Observability:MaxTelemetryLaneCardinality` does (below).
- **A provider key that ends in a line break works, and one that holds a character an HTTP header cannot carry stops the host at start.** A key read from a file or a mounted secret usually ends in a
  newline. The Anthropic client refused its own `Authorization` header for such a key with a sentence that quoted the whole key, and a key set up at start has no per-call credential to mask in that text,
  so the key reached the error text of the run, the run record, the logs and the status of the chat span, and the database when trace content is recorded; the OpenAI, Azure OpenAI and Google clients wrote
  the line break to the wire as it was. Tracon now removes white space at both ends of the key set up at start (`UseOpenAI`, `UseAnthropic`, `UseGoogle`, `UseAzureOpenAI`, the OpenAI live voice provider that
  reuses the OpenAI key, and `Tracon:Voice:ApiKey`) before it builds a header from it, in the chat clients and in the health checks. A key that still holds a control character, a character outside printable
  ASCII, or a quote or comma that the `Authorization` header syntax refuses fails at start with a message that names the option and never repeats the key. The key of a tenant's own provider binding is
  not changed: it is masked where the text of its failure is shown.

- **In-memory state that is kept per tenant is removed when its window is over, so it no longer grows with the number of tenants a caller makes up.** The tenant identifier comes from a request, and
  six maps kept one entry for every identifier they ever saw: the hourly sampling budget and the score window of online evaluation (an entry whose hour is over, or that holds no score, counts for
  nothing), the in-memory counter behind `RateLimitScope.Deployment` (an entry whose window has ended restarts at one anyway), the slot counts of the live voice sessions and of the voice connection
  limit (the entry stayed at zero after the last slot was given back), the warnings the rate limiter writes when its counter store fails (one a minute for each partition), and the audit chain's
  key-off warning (one line for each tenant; it now names the first 1024 tenants and says once that more were left out). The limits themselves do not change: a window that is still open keeps
  counting, and a tenant is not given a second budget for the hour by the removal.

- **The AG-UI endpoint writes one text message for an answer a model streams in chunks that carry no message id.** A model provider that streams a word at a time without a message id on the chunks (the example host's echo model is one; so is a provider written against the minimum of `IChatClient`) produced a `TEXT_MESSAGE_START` ... `TEXT_MESSAGE_END` pair for every chunk, so the official AG-UI JavaScript client assembled seven assistant messages for one seven-word answer and a front end drew seven bubbles. A chunk without an id now belongs to the message before it, unless its role changes; a chunk that has an id keeps it, which is what a provider that sets one always got. Nothing changes for a front end that already read one message per answer. `Tracon.AGUI` only.
- **A skill script or a voice request still running when the host stops no longer ends with an `ObjectDisposedException`.** The script runner's concurrency limiter and the speech client's request limit were disposed with their owner, so the slot a running script or request gave back at its end met a disposed semaphore and the exception replaced the script's result or the request's response. Both limits are disposed with the last slot returned, as the job worker's and the workflow runner's are.
- **A workflow run that is cancelled while its row is being opened is closed `Canceled` instead of staying `Running`.** The write that opens a workflow run's row ran before the block that closes the run on every way out. A cancel that arrived after the store took the row and before the run's first event (the caller left, an operator cancelled, the run's deadline passed) ended the run with an exception that nothing caught: the row stayed `Running` and its trace span stayed open until run reconciliation (off by default) closed it as `Failed`. Agent runs were not affected. The write is inside the block now, and a cancel at any await point of a workflow run (run store, checkpoint store, event sink, agent turns) is swept by a test.
- **Disposing a `WorkflowRunner` no longer breaks the runs still in flight.** The runner's concurrency semaphore was disposed with it, so a run that ended after the host's container disposed the runner threw `ObjectDisposedException` from the block that also closes the run: the caller got the exception and the row stayed `Running`. The runner's slots are disposed with the last slot returned.
- **A retention sweep over every target no longer stops at the first target that fails.** A store that refused one table (or a policy that could not be read) ended the sweep, so the targets after it were never cleaned in that pass, and the job that retried the sweep stopped on the same target again. Every target is swept now and the failure is raised at the end: the failure itself when one target failed, an `AggregateException` naming the targets when several did. The job still fails and is retried. A stop still ends the sweep at once.
- **A telemetry lane that cannot be built no longer fails the run.** The run goes on without its spans, a `Warning` names the failure, and the next run tries again. The framework's telemetry agent only throws for a missing argument, so nothing is known to have reached this path; the guard keeps the rule that observability never breaks the work it observes.
- **A job worker no longer leaves a faulted task behind when the host stops while a leased job still waits for its previous attempt.** A job released for another attempt is leased again at once, and the new lease takes a slot and then waits for the previous attempt to finish on this worker. A stop in that window ended the worker's loop and disposed its slot pool before the waiting attempt returned its slot; the `Release()` met a disposed semaphore and the exception sat in a task nobody awaited (a unit test run of the host reported it as exit code 7). The slot pools are now disposed with the last slot returned, and the worker waits for every slot, one held by a waiting attempt included, before it ends.
- **The SQL stores return the canonical tenant in the workflow definitions, agent definitions, egress policies and attachment descriptors a call returns, whichever spelling the caller wrote.** `SaveAsync("ACME", ...)` returned `ACME` while the row held `acme`, and a read answered `acme`, so a caller that compared the returned tenant with its own as ordinal text got a different answer from a save than from the next read. On SQL the attachment store also handed the external content storage the caller's spelling (two spellings of one tenant became two places) and wrote the content before it refused a tenant outside the allowed characters, which left bytes no row points at. Both are fixed; the in-memory stores already returned the canonical form. A custom store passes the new contract tests listed above.
- **A job enqueued and a webhook delivery created under another letter case of the tenant return the canonical tenant.** `SqlJobStore.EnqueueAsync` and `SqlWebhookStore.CreateDeliveryAsync` built the returned record from the spelling the caller wrote, as the four stores above did; the next read answered with the folded form. `JobStoreContract.A_job_queued_under_another_spelling_is_returned_and_read_under_the_canonical_tenant` and `WebhookStoreContract.A_record_written_under_another_spelling_is_returned_and_read_under_the_canonical_tenant` are new contract tests a custom store has to pass.
- **A quota consumption whose agent name is empty is counted once.** The empty name is the tenant-wide counter; the SQL stores and the in-memory store added the consumption to "the agent's counter" and to the tenant-wide counter, which are one row, so every run of it counted twice. New contract test `QuotaStoreContract.A_consumption_that_names_no_agent_is_added_to_the_tenant_wide_counter_once`.
- **On SQL Server a webhook subscription to `run.completed` is no longer found for `Run.Completed`.** The event search compared the JSON array element under the column collation; the other stores matched exactly. New contract test `WebhookStoreContract.Event_name_matches_by_its_characters_letter_case_included`.
- **The in-memory quota, webhook, retention policy, run score and run stores no longer lose a concurrent writer.** Each looked a record up and wrote it in a second step: writers of one scope each added a record (quota rule, webhook subscription, retention policy, run score), and two writers of one run each wrote back a copy missing what the other knew (the user or the labels of a run started twice). A save over a quota rule or a webhook subscription also replaced the creation time, where the SQL upserts keep it. A custom store passes the new contract tests `QuotaStoreContract.Saving_over_a_rule_keeps_its_identifier_and_its_creation_time`, `WebhookStoreContract.Saving_over_a_subscription_keeps_its_identifier_and_its_creation_time`, and the concurrent-writer tests (`Writers_that_save_one_scope_at_the_same_time_leave_one_rule` and its siblings in the webhook, retention policy, run score and run contracts).
- **A provider that quotes a tenant's own key back in its error text no longer puts the key into a log line, a span status or the stored trace.** When a call is made with a tenant's own provider key (BYOK) and the provider's error body quotes that key, the SDK puts the body into the exception it throws. Five loggers wrote that exception with its inner exceptions (`Microsoft.Extensions.AI.OpenTelemetryChatClient`, `Tracon.ModelProvider`, `Tracon.RunRecordingAgent`, `Tracon.AgentEndpoints`, `Tracon.OpenAICompat`), the `chat` span carried it as its status description, and with `Observability.RecordSensitiveData` on the trace store kept it, so the key reached the database. Tracon now replaces the key the call was made with by `[redacted]` in all of those: the exact value, as it is, escaped for JSON and encoded for a URL. The rest of the provider's text, the exception types, the HTTP status and the stack stay. Retry, fallback and the circuit breaker still decide from the original exception. **Not covered, and stated on the *Observability* page:** a part of a key that the provider quotes itself (OpenAI shows the first eight and last four characters of a refused key), a key shorter than eight characters, and the errors of speech, live voice and image providers. The key you register at startup (`UseOpenAI(apiKey)` and the others) and a log writer that serializes inner exceptions property by property are covered by the next entry.
- **A provider that quotes the key it was set up with no longer puts that key into a log line, a log record, a span status, a run record or a response.** The key of a tenant binding was replaced in those places and the key you register at startup (`UseOpenAI(apiKey)`, `UseAnthropic`, `UseGoogle`, `UseAzureOpenAI`, `UseOpenAICompatible`, in code or from configuration) was not, because Tracon built the replacement from the credential a call was resolved with and a startup key has none. Measured with a provider that refuses the key and quotes it: 8 of 8 cases (four providers, the key in code and in configuration) carried the key in the response, the run records, the log lines, the log record and the `chat` span status (the SQLite database held no byte of it, with `RecordSensitiveData` on; the trace store keeps the span status description, so a quoted key could reach it). `IModelProvider` has a new member, `SetupApiKeys`: the static keys the provider sends when a call has no tenant credential, as it sends them. The registry builds the replacement from it for every client it builds, and each link of a fallback chain has the replacement of its own provider. The four shipped providers report the key they were built with, trimmed (OpenAI Chat Completions and Responses, every `UseOpenAICompatible()` name, Anthropic, Google, Azure OpenAI). Azure OpenAI set up with a `CredentialFactory` reports none (an Entra token is fetched while the client runs and is not a configured key), and so does a provider built on a ready-made client. A writer that serializes the inner exceptions of a failure property by property no longer reaches the key either (see *Upgrading*). **Not covered, and stated on the *Observability* page:** a provider that holds a key and does not override `SetupApiKeys` (the default is an empty list). See *Upgrading*.
- **A value too long for its SQL Server column answers `400 Value too long for the store`, not `503 Persistence store unavailable`.** `PUT /api/tenants/{slug}`, `POST /api/approvals/rules`, `POST /api/runs/{runId}/feedback`, `PUT /api/evals/{name}` and `PUT /api/mcp-servers/{name}` each stored a field their own validation did not bound. See *Upgrading*.
- **An agent run no longer leaves a telemetry `Meter` behind.** With `Observability.Enabled` on (the default), every `IAgentCatalog.ResolveAsync` built a new Microsoft Agent Framework `OpenTelemetryAgent`, and nothing disposed it. Each one made a `Meter`, an `ActivitySource` and four histograms, and the runtime keeps a meter in a process-wide list until it is disposed, so the live managed heap grew by about 6.5–8.2 KiB per run with the tenant count fixed (three soak runs, 9 of 9 plateaus rising; the same load with `Observability.Enabled = false` stayed flat). The agent is no longer built per run. A pool of lanes lends one telemetry agent to a run for the length of the call and takes it back when the call or the stream ends, however it ends. A lane is built for what the chat client says about itself (provider, default model, host and port of the endpoint), because the framework's agent reads those once and writes them on every span and metric, so a run borrows a lane of its own identity. The number of meters is, for each such identity, the runs of that identity in flight at the busiest moment, and no longer the number of runs. The `invoke_agent` span, its attributes and the `gen_ai.client.*` metrics are unchanged.
- **`?bucket=` with a number that names no member answers `400` instead of `500`.** `GET /api/evaluation/scores/summary` and `GET /api/stats/timeseries` accepted `?bucket=99` (the binder takes any integer for an enum) and a store `switch` threw once any row existed.
- **`POST /api/runs/{runId}/replay` and `POST /api/sessions/{id}/branch` answer `400 Agent compilation failed` when the agent cannot be compiled** (a tenant provider binding whose configuration key has no value, an egress policy that no longer allows the provider), as running the agent does. Both answered `500`.
- **`PUT /api/quotas` refuses a `maxCost` of 10 000 000 000 or more with `400`.** The money columns hold ten digits before the point; PostgreSQL and SQL Server answered `503 store unavailable`, the in-memory and SQLite stores kept the value.
- **A free-form JSON field set to `null` is stored as `[]`** (`EvalSuite.Checks`, job and schedule payloads, case scores). SQL Server's `ISJSON(N'null')` is `0`, so `PUT /api/evals/{name}` with `"checks": null` answered `503` there.
- **The OpenAI-compatible conversation responses always carry `metadata`, `first_id` and `last_id`** (`null` when empty), as the published schema requires.
- **A blank (whitespace-only) `model`, `metadata.entity_id`, OAuth callback `state` or MCP tool name is refused like an empty one.** `{"model": " "}` on `/v1/chat/completions` and `/v1/responses` and `?state=%0C` on the MCP OAuth callback answered `500`.
- **A streamed agent run whose caller leaves right after the last frame is closed `Canceled`**, not left `Running` with its trace open. The closing writes of a streamed run ran after the last frame with the caller's own token; a client that disconnected in that window made the store refuse the write. The buffered path already closed such a run `Canceled`.
- **Orphan run reconciliation no longer drops the continuation of the runs claimed after a run whose continuation failed.** The claim had already closed every row, so a run the loop skipped was not orphaned any more and no later scan looked at it.
- **A live voice session whose history store fails still writes its session record, and a shutdown closes every open voice session.** A history write that failed with an exception the writer does not name skipped the record, the only trace a session that produced cost leaves; one session whose close threw stopped the shutdown loop, and kept its slot at the tenant's limit for the life of the process.
- **The model provider circuit breaker measures its break on the monotonic clock.** A wall clock stepped back one hour kept a provider rejected one hour longer; a step forward closed the break early.
- **The quota usage gauge no longer freezes when the rules of one tenant cannot be read.** The failure left the loop and the whole cache kept its last value; the failing tenant now keeps its previous samples and the others update.
- **The periodic background loops and the single-executor guard use the registered `TimeProvider`.** Five loops (approval expiry, canary evaluation, model provider health, run heartbeat and run reconciliation) created their timers on the system clock, and so did the single-executor guard of those loops and of workflow request expiry, so a host that registers a fake clock could not drive them.
- **`GET /api/runs/{id}/events` with `Last-Event-ID: 9223372036854775807` no longer replays the whole run**; the stream ends like any resume past the last event (the next id overflowed to the smallest `long`).
- **`POST /v1/chat/completions` with `stream: true` honors `stream_options.include_usage`.** One chunk with an empty `choices` list and the usage of the run follows the finish chunk, before `[DONE]`. The OpenAI .NET SDK sends the option on every stream and used to receive no usage.
- **`POST /v1/responses` answers (JSON and stream) carry `model`**, the name of the agent, as OpenAI's API always does; an OpenAI client read `null`.
- **Event-stream responses send `Cache-Control: no-cache,no-store,no-transform`.**
- **SQL stores: `IApiKeyStore.CreateAsync` and `IRunStore.StartRunAsync` return the tenant in the folded form the row holds**, as every read does.
- **SQL idempotency store: a reservation that races the release of the same key no longer fails with a `TraconException` (a `500` for the client).** The row that made the insert conflict can be gone when it is read; the reservation now starts again, up to five times.
- **SQL audit log: the hash chain is computed over the entry as the row stores it** (tenant folded, `U+0000` replaced), so a chain written under another letter case of the tenant, or with a NUL character in a field, verifies. Chains written before with such input still report `Broken`, as they did; `VerifyChainAsync` lists the first failing entry.
- **`TRC0102` no longer reads the `Provider` property of a type that is not a model binding** (`ToolCallUsage { Provider = "openai" }`); only `ModelBinding` and `ModelFallback` count. A library consumer built with warnings as errors failed on it.
- **A read-only working tree no longer adds ten seconds and twenty warnings to a build that writes the `AGENTS.md` copy.** The copy retried a write that cannot succeed ten times; it does not retry now.
- **A consumer's directory named `AGENTS.md` or `.claude/skills/tracon/SKILL.md` no longer stops the build with `CS1504`.**
- **`IRunInputStore.GetAsync` on PostgreSQL, SQL Server and SQLite returned the spelling the caller asked with in `RunInputRecord.TenantId`**, not the folded form the row is stored
  in: a read for `TEST` returned a record that said `TEST`. The row found was the right one, since the query folds the tenant; only the field the record was built from was not.
- **Options with a fraction or a limit stop the host at start when the value cannot mean what it says.** `Observability:SuccessSampleRatio`, `Preflight:ReserveRatio` and `OnlineEvaluation:SampleRate` refuse a value outside 0 to 1 and NaN (`10` used to persist every span); `ModelConcurrency:MaxConcurrentCallsPerProvider` below 1 is refused instead of being raised to 1, so a `0` meant as "no limit" no longer serialises every provider. Limits that had no range rule now name the key and stop the host: Knowledge (chunk size and overlap, dimensions, results; they used to fail at the first upload), Idempotency, AsyncRun (a `MaxAttempts` of 0 failed every queued run without running it), Approvals, Webhooks (a negative `SignatureTolerance`, `MaxExtraHeaders`), the Voice limits and durations, and `Workflows:MaxSuperSteps` below 1 (every run stopped at step 1 with a message about a loop that did not exist). The Skills limit messages name the key. Checked under the invariant, tr-TR and de-DE cultures: the binder reads numbers invariantly, so `0,5` is refused in every culture and never read as 5.
- **The workflow editor refuses an hour above 23 and a minute or second above 59 in a timeout field**, as the server does now (`48:00:00` passed the screen and the server then refused it with a message that named a .NET type).
- **The resource and prompt lists of an MCP server are read page by page too** (see the limits above): a server that never ended either list filled memory, as the tool list did.
- **The tool list of an MCP server is read page by page and stops at `Tracon:Mcp:MaxToolsPerServer`.** The client collected every page before the limit was looked at, so a server that kept handing out a next cursor filled memory until the connection timeout (3 GB in ten seconds) and a list of 30 000 tools held 112 MB for a refresh that kept 100. The read stops at the first tool past the limit, logs the same warning and keeps the first tools; a server that sends nothing but tools nobody can use still costs one connection timeout. A single page is still read whole. A tool with a header annotation (`x-mcp-header`) that is not valid is left out, as before, and a call still sends the `Mcp-Param-*` headers its list declared.
- **An `Idempotency-Key` request no longer copies a body that declares no JSON content type.** The idempotency filter read and copied every keyed body about five times before the endpoint refused or ignored it (a 29 MB body with no `Content-Type` cost 151.8 MB; the routing already answers `415` for a wrong type, but not for none). It now reads only a JSON body, bounded by `MaxJsonBodyBytes`, and copies it once (a 7.9 MB keyed JSON body cost 39 MB, now 8 MB). The fingerprint is unchanged.
- **A store that cannot answer is `503` whatever the driver calls it.** A connection pool that ran dry (SqlClient raises `InvalidOperationException`) or a connect that timed out (`TimeoutException`) was wrapped by the agent catalog as `400 Agent compilation failed` and answered `500` elsewhere; one shared check (a `DbException`, a timeout, an exhausted pool) now maps every store failure to `503`. The callers of the catalog (jobs, workflows, A2A, MCP) see the raw exception, as they already did for a `DbException`; a queued run whose first attempt hits one is retried.
- **An attachment upload or list, a speech clip and a generated image answer `400` to a `sessionId` longer than 200 characters or with surrounding whitespace**, as the run endpoint does. A 201-character id was a `500` on SQL Server.
- **A provider's `Retry-After` above 60 seconds is no longer obeyed.** The client libraries behind OpenAI, OpenAI-compatible, Azure OpenAI and Anthropic waited as long as the header said, with no ceiling: a day-long value held the run until the caller gave up, and a value past about 49 days or a far-future HTTP date made the retry loop fail with `ArgumentOutOfRangeException` instead of the 429. Such a header is now ignored and the client's ordinary backoff applies, so the run fails with the provider's 429 or falls back to the next model. A delay of 60 seconds or less is obeyed as before.
- **A workflow run that was answered no longer ends without its output now and then.** After a human answer the run set the answer going and then asked the framework for the status of the run
  to decide whether to watch it again. The work the answer released can be over within a millisecond, and then the status said the run was idle and the output event, which the framework had
  already queued, was never read: the run was recorded as completed with no output (about one answer in a hundred under load). The runner now watches again when the run is idle and nothing
  was read since the answer. Measured against the framework alone, with no Tracon code, before the change.
- **One schedule the job worker cannot dispatch no longer stops the schedules behind it.** The worker walks the due schedules of every tenant in one
  list, a store gives that list in no particular order, and an exception thrown for one row left the loop, so every row behind it waited for
  the next tick and, when the row failed the same way each time, for as long as it stayed. The failure is now caught per row, logged with the
  schedule's name, and the other due schedules dispatch. A cron expression that never fires was the one way to reach this and `CronExpression`
  already refuses it; the row-level catch is what keeps any other failure from coming back as the same outage.
- **The script concurrency limiter no longer keeps an entry for every tenant identifier it has seen.** The per-tenant slot was created on first use and
  never removed, so the memory it held grew with the number of distinct tenant identifiers. With header-based tenancy and no
  `AllowedTenants` list, a caller chooses the identifier. A tenant is now tracked only while a script of it holds or waits for a slot.
- **The MCP OAuth authorization flow no longer carries the request that started it.** The flow keeps running after the request answers, for as long as the
  administrator takes to consent, and it was started inside the request. Its tenant, audit actor and trace therefore stayed attached to a callback of the
  SDK long after the request ended. It now starts on a clean execution context, as the connection to an MCP server already did.
- **A store that is down while an agent is compiled answers `503`, not `400 Agent compilation failed`.** Reading a tenant's provider binding or egress
  policy happens while the agent is compiled, and the catalog wrapped any exception it did not recognize as "the agent source failed". A
  database error therefore told the caller their agent was broken, and the caller went to fix an agent that was fine. A `DbException` now
  passes through the catalog unwrapped (it is still logged and counted on `tracon.agent_source.failures`), and the host answers `503` as it does for any
  other store call. An exception that is not a database error is wrapped as before.
- **One failed write of a run's record no longer leaves the run `running`.** Run recording gives up on its first store failure, and that
  included the closing write: a dropped connection or a deadlock victim on any event left the record unfinished after the caller had its
  answer, and only reconciliation (off by default, and five minutes late when on) ever closed it. The closing write is now tried again
  after a short pause, whether an earlier write was lost or the closing write itself failed. Events are not retried: a run that lost one
  still loses the stream after it, and `tracon.run.recording_failures` still counts the run once. A refusal that is the store's own verdict
  (no such run, another tenant's run) is not asked twice.
- **A quota period ends at the right instant in zones that change the clock at local midnight.** Paraguay, Chile and Greenland start
  daylight saving time at midnight, so that midnight never shows on a clock. The end of the daily and monthly period (the instant a
  refused call is told to retry at) was computed from the offset after the change and came out an hour early: still inside the
  old date. The instant is now checked against the zone's own conversion, the one the counter's date key uses. What a call is
  counted against was not affected; only the reported end of the period.
- **A token count below zero from a model provider is dropped, not priced.** A provider, a proxy in front of one, or a compatible server of
  your own can report `-5` prompt tokens. The count was recorded as it came, and a price times a negative count is a negative cost,
  which the quota, the budget and the cost total read as money handed back. It is now treated as not reported, the same state a provider
  that sends no usage leaves; the embedding usage of a knowledge search and the token counts of an image generation ignore a negative
  count too.
- **A request without a JSON `Content-Type` answers `415`, not an empty `500`.** Thirty-three operations read their body by hand and let
  the framework's "not a known JSON content type" exception out, so `curl -X POST .../api/agents` with no body at all, or with
  `Content-Type: text/plain`, was a `500` that named nothing. They now answer the `415` that the definition import and the AG-UI
  endpoint already gave, as `application/problem+json`; the two OpenAI-compatible routes (`/v1/chat/completions`, `/v1/responses`)
  answer it in their own error shape. A body with the right content type but no content is still the `400` it was.
- **A `null` inside a list or a map of a request body is a `400` that names the property.** The API already refused `"approvals": null`
  for a field that is not nullable, but never looked inside a collection: `{"nodes": [null]}` on a workflow and `[null]` on the eval
  cases reached the handler as a list holding a null and failed with a `500`. The rule is written once, from each property's nullable
  annotation, so it covers every collection in every request: `string?` and `int?` elements still take a null.
- **An eval check definition that cannot be read is a `400`.** A `checks` entry that is a number, an array or `null`, a `minLength`
  that is not a whole number, and a `values` or `tools` list that holds anything but strings made the suite save fail with a `500`.
- **A path segment that is only whitespace answers `404`.** Twenty-six operations (sessions, workflows, schedules, triggers, webhooks,
  tenants' egress, tools and providers, MCP servers, conversations) handed it to a store whose argument guard refuses a blank name,
  and the guard's exception was a `500`. Nothing is stored under a blank name; operations that already checked it keep their answer.
- **A quota period ends at the right instant where a zone skips a whole date.** Kiribati (1994), Samoa and Tokelau (2011) moved across
  the date line and have no 1994-12-31 or 2011-12-30. The end of the daily period before the missing date was computed twenty hours
  early, because the search for the first instant of the next date gave up after four hours. It now looks as far as a missing
  date needs. Only instants in those zones and years were affected; what a call is counted against was not.
- **The egress guard no longer lets a private address through when it is written as an IPv4-compatible IPv6 address ending in
  `.1`.** The guard decodes the IPv6 notations that carry an IPv4 address (mapped, compatible, translated, 6to4) and judges the
  decoded address. The compatible form skipped every address whose last byte is 1, which was meant only for `::1`, so
  `::192.168.1.1`, `::10.0.0.1` and `::127.2.173.1` were judged public. The form is deprecated and an ordinary stack does not
  route it, so the reach was narrow; the verdict now matches the IPv4 address in every notation. Webhook, MCP and model provider
  targets all go through this check.
- **A bracket in a file path or glob matches itself on SQL Server.** SQL Server reads `[abc]` in a `LIKE` pattern as a character
  class, and the escape the agent file store used covered `\`, `%` and `_` but not `[`. A search under `/n[1]` also found the
  files under `/n1`, and a glob of `[a].md` matched `a.md`. The store now escapes the opening bracket too; PostgreSQL and SQLite
  take the escaped bracket as the bracket itself. The new contract test is
  `AgentFileStoreContract.A_bracket_in_a_directory_or_a_glob_matches_itself_only`.
- **A list that is paged by offset returns each row once when several rows share the sort time.** The session, attachment, audit
  log, job, eval run, webhook delivery, retention run and voice session lists were ordered by one time column. Rows that share
  the time have no order of their own, and PostgreSQL may order them differently for the page that starts at 0 and the page that
  starts at 7: a session was listed on two pages and another on none (45 sessions updated at one instant, pages of 7: it failed
  every time). A batch that writes many rows at one instant is the ordinary way to get such a tie. The eight queries of each SQL
  provider now sort by the time and then by `id`. The new contract test is
  `SessionStoreContract.Paging_through_sessions_with_the_same_update_time_returns_each_one_once`.
- **`tracon health`, `eval`, `export` and `import` warn when the token would travel over plain `http` to another machine.** A
  bearer token is a credential for the whole installation, and an `http://` address on another machine sends it where anyone
  on the path can read it. The command now says so on standard error and still runs, because a plain-http address inside a
  trusted network, or behind a proxy that ends TLS, can be a decision. Loopback and `https://` addresses do not warn, and the
  token is never part of the message.
- **A call to a callable agent no longer leaves a timer and a token registration behind for each update the child streams.**
  The wait raced the child against a timer for the whole wait limit and against the caller's token, and never cancelled either
  one when the child won. A child that streamed 200 updates left 200 timers running until the limit (201 created, 201 running
  when the call ended, measured) and 200 registrations on the caller's token until the run ended. The online eval judge raced the
  same way, once per judge. The loser is now cancelled as soon as one task wins.
- **Two writes of one run's input that arrive at once no longer fail on SQL Server.** A second write of a run's input is ignored. The
  SQL Server statement checked "is there a row" and inserted in two steps without a lock, so two writers both found none, both
  inserted, and the loser failed with a duplicate key (24 writers at once: it failed every time). The lookup now holds an update
  lock on the key range. PostgreSQL and SQLite already ignored the second write. The new contract test is
  `RunInputStoreContract.Writes_of_one_run_that_arrive_at_once_are_all_ignored_but_the_first`; a custom store that checks and
  then inserts without a lock fails it.
- **A currency label is stored in upper case by the SQL stores.** The cost queries upper-case the currency column in SQL so that
  `usd` and `USD` are one currency, and that function follows the locale of the database: under a Turkish locale
  `UPPER('inr')` gives a dotted capital I (U+0130) before `NR` while `INR` stays `INR`, so one currency became two and the cost total of a run tree left the amount
  out. The label is now folded to upper case, in the invariant culture, when it is written (run cost, tool call and late tool
  usage, non-token cost, voice session cost), so the query's `UPPER` finds nothing to change in any locale. The in-memory
  stores already count the labels without regard to case.
- **An instance stops acting as the single executor once it cannot prove its lease for a whole lease duration.** The guard of
  `Tracon:SingletonExecution` kept reporting that it held the lease after a renewal threw, and kept doing so until a renewal
  worked again. An instance cut off from the database therefore went on running the periodic work (reconciliation, approval
  expiry, canary evaluation, workflow request expiry, the model health probe) after another instance had taken the lease over.
  Now the lease counts from the start of the last renewal the store confirmed, and `IsHeld` turns false by itself when
  `LeaseDuration` has passed, also while a store call hangs. One failed renewal still does not give the lease up: it is inside
  the margin a third of the lease leaves.
- **A session identifier over 200 characters is refused with `400` on the run and Responses endpoints.** The `sessions` table of
  SQL Server holds `nvarchar(200)`, so `POST /api/agents/{name}/run` with a longer `sessionId`, or `POST /v1/responses` with
  a longer `conversation` or `previous_response_id`, ended in a truncation error and a `500` there while PostgreSQL, SQLite
  and the in-memory stores accepted it. The AG-UI endpoint already refused it; the three surfaces now agree.
- **`GET /api/jobs` and `GET /api/evals/{name}/runs` clamp `skip` and `take`, and a knowledge search refuses a `top` below 1.**
  The two lists passed both values to the store as they came: a huge `take` returned every row, and a negative `skip` is an
  error in the `OFFSET` of PostgreSQL. They now clamp like the other list endpoints (`skip` at 0 or more, `take` from 1 to
  200). `POST /api/knowledge/{collection}/search` sent a `top` of 0 or less to the vector store as a `LIMIT`, where
  PostgreSQL refuses a negative one and the host answered `500`; it now answers `400`. A larger `top` is still allowed.
- **The items of a conversation never list the message of the exception a tool threw.** `GET /v1/conversations/{id}/items`
  listed `Exception.Message` as the output of a failed tool call when the message history held the exception object. A
  stored session does not (the object is not serialized), but a custom `ChatHistoryProvider` that keeps live objects returns
  one, and its message can carry a connection string or a path. The output is now the result the model was given in its
  place, or empty; the item is still `incomplete`.
- **`POST /v1/conversations` reads at most 65 536 characters of body.** It read the whole body into a string, so the only
  limit was the server's (30 MB for Kestrel by default) for a body that holds sixteen short `metadata` pairs. A larger body
  answers `400` ("Body is too large") without being parsed.
- **A tenant taken off `AllowedTenants` stops its API keys too.** The list was judged for a tenant named by the header or the
  claim, and an API key skipped it: a key bound to a tenant that was not on the list kept working on every endpoint and on the
  voice conversation socket. The key's tenant is now judged with the same rule and the same canonical form, and a key of a
  tenant outside the list answers `403` ("Tenant rejected"). A list that is empty, or tenancy that is off, changes nothing.
- **A U+0000 character in a value no longer fails the write on PostgreSQL.** PostgreSQL cannot hold U+0000 in a `text` value
  (`22021`) or the escape `\u0000` in a `jsonb` value (`22P05`), and SQL Server, SQLite and the in-memory stores accept
  both, so a model reply, a tool result or a request body that carried one wrote fine on three stores and failed on
  PostgreSQL: an event's text, a job's payload and item input, and a schedule's payload were refused (four of six writes
  measured). Every SQL store now writes U+FFFD in its place, and in a JSON text the escape `\u0000` becomes `\uFFFD`; an
  escaped backslash followed by the characters `u0000` is left alone. The in-memory stores keep the value as it came.
  Three contract tests check that a store accepts it, keeping the value or replacing it:
  `RunStoreContract.An_event_whose_text_holds_a_NUL_character_is_stored`,
  `JobStoreContract.A_job_whose_payload_and_input_hold_a_NUL_character_is_stored` and
  `JobScheduleStoreContract.A_schedule_whose_payload_holds_a_NUL_character_is_stored`. A custom store that refuses the
  character fails them.
- **A fallback chain's shared tool ledger recognises a call whose arguments arrive in another order.** The ledger keeps a tool
  call that completed on one link, so the next link does not run it again. It compared the arguments as text in the order the
  model wrote them, so a charge that ran on the primary link ran again when the fallback model listed `amount` before
  `customer`. The same tool with the same argument names and values, in any order, is now answered from the ledger; a
  different value, or the same number written another way, is a new call and runs. The ledger of a replay or a continuation
  still compares the text as it was recorded.
- **One tenant's silent MCP servers no longer hold every tenant's refresh.** A refresh connected the servers one after another
  while it held the catalog's refresh gate, so each server that accepted a connection and never answered added its
  `ConnectionTimeout` (30 seconds by default) to the manual refresh, to the end of every OAuth authorization, and to the
  background discovery of all tenants. Three such servers made a 2-second timeout last 6 seconds; the pass now takes about 2.
  At most eight connections are tried at the same time.
- **A definition package with a long chain of references no longer ends the process.** The import (a dry run included, which
  the Operator role may call) ordered agents with a recursion as deep as the longest chain. A package of about 8 000 agents,
  each naming the next as its shared instructions and well under the 8 MB limit, overflowed the stack, which cannot be caught.
  The ordering is iterative now.
- **A skill script that never reads its standard input no longer outlives its timeout.** The runner writes the arguments to the
  script's standard input. A script that did not read them blocked the write once the arguments outgrew the pipe (4 MB
  measured), and the timeout came out as an `OperationCanceledException` before the process was killed, so the script kept
  running. The write is now inside the guard that kills the process.
- **The quota period ends at the earlier midnight on a day a zone repeats it.** In a zone whose midnight can occur twice
  (Havana, Santiago) the period end, and so the `Retry-After` of a refused call, was an hour late on that one day of the year.
  What a call is counted against was not affected.
- **`Tracon:Observability:RecordSensitiveData=false` did not keep the system instructions and every tool call's arguments
  and result out of the span store when the host had turned on the content switch of its own exporter.** A host that set
  `OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT=true` found `gen_ai.system_instructions`,
  `gen_ai.tool.call.arguments` and `gen_ai.tool.call.result` in `GET /api/runs/{id}/trace`, because the store filter kept
  only keys that do not contain `message`, `prompt` or `completion`, and those three keys contain none of them. The
  filter now drops them and the framework's `executor.input` and `executor.output`; token counts stay. A host that never
  set the variable was not affected. Spans already stored keep what they were written with: a host that ran with the
  variable on should review its retained traces.
- **The run trace of a workflow held its root span and nothing else.** The framework runs a graph on a task it starts, and
  that task carried no ambient span, so every agent, chat and tool span of every step was a root of its own trace and
  no run owned it. They are now spans of the workflow's run.
- **A server's tools are listed on every instance when singleton execution is on.** See the first entry under "Upgrading".
- **A token is forgotten when its server is deleted.** The refresh that notices a deleted server removes the token this
  process held a cache for (in the distributed cache, the shared entry); a disabled server keeps its token, and a tenant the
  refresh did not read is not treated as deleted. Before, a token stayed in memory until the process stopped.

- **The documentation of `RateLimitPartitionKind.Global` no longer claims a limit shared across the whole deployment.** It
  was shared by every caller of one instance only; the whole deployment shares it with `Tracon:RateLimit:Scope` set to
  `Deployment`, which is new in this release.

- **The OAuth authorization of an MCP server completes.** `POST /api/mcp-servers/{name}/oauth/start` opened the
  provider's consent page, but the callback always answered "The authorization session was not found or has expired"
  and no token was obtained. The MCP SDK puts a `state` of its own into the authorization address and refuses an answer
  that carries another; the provider sends that value back, and Tracon looked the flow up by a `state` it had made
  itself. The flow is now found by the SDK's value, and the `state` that `oauth/start` returns is that value.
- **An MCP server whose endpoint or OAuth client id changes no longer sends its old access token to the new endpoint.**
  The SDK sends a valid cached token to whatever endpoint it connects to, and Tracon kept the token under the server's
  name. A changed endpoint or client id now starts with no token, and the server asks for authorization again.
- **`DELETE /v1/conversations/{id}` deletes the attachments of the conversation.** It deleted the session and the copy
  of its content that conversation memory keeps, and left the files uploaded to it: nothing could name them any more, so
  they stayed until retention. `DELETE /api/sessions/{id}` already deleted them; both endpoints, and the Microsoft Agent
  Framework session store that Tracon registers, now delete through one path. The order is the copy of the content, the
  attachments, then the session record, so a step that fails leaves the record in place and a repeat call finishes.
  `DELETE /api/sessions/{id}` used to delete the record first and the attachments after it: a failure in between left
  attachments no later call could reach.
- **The agent editor of the console no longer rounds a seed it cannot hold exactly.** A seed above 9007199254740991 in
  absolute value went out as another number (`9007199254740993` as `9007199254740992`), and a stored seed of that size
  came back rounded and was written back the same way. The editor checks the text before it makes a number: it shows the
  error in English and Turkish, marks the field invalid, and keeps Validate, Save and the Try again button of a failed
  request off until the seed is replaced or cleared. The HTTP API still takes a 64-bit seed.
- The tool rows and the tool events of a run that does not stream (a queued run, a run that continues an approval, an
  agent step of a workflow, the non-streaming form of the `/v1/*` endpoints) survive a failure. Before, a run that
  ended in an exception wrote no row and no event for the calls it had made: the budget refused its next model call,
  the provider failed, somebody cancelled it, and `GET /api/runs/{runId}/tools` was empty exactly when the trail was
  needed. A call that goes through the tool chain is now noted in memory where it happens, and the run writes it when
  it closes after a failure or a cancellation. A run that answered keeps the rows its messages hold, so a call that
  only the chain noted (a fallback model link was answered from the result of the first) gets no second row. A process
  that stops while a run is open leaves no row for these calls. A hosted tool, the framework's own tools and an agent
  called as a tool are still read from the messages of the answer.
- A tool row of a run that does not stream carries its `duration`, and its `createdAt` is the moment the call settled.
  Before, `duration` was empty and every row of the run carried the moment the run was written.
- **A replay that plays tools back or runs none no longer runs the harness's web search.** `ReplayTools` and `NoTools` took a
  hosted tool out of the tool list by its name, but `HarnessSettings.EnableWebSearch` turns the same provider-run tool on
  without a name, so the replay of a harness agent searched again and the search was billed again. Both modes now turn it
  off; `LiveTools` keeps it.
- **`EvalExpectedToolCall.Arguments` keeps a `default` `JsonElement` as a `null` value in every store.** The SQL stores
  already wrote it as `null`; the in-memory store kept the value that cannot be serialized, so a response that carried it
  failed to write.
- **`toolCallArgsMatch` still compares an object or an array argument for an eval item that an `IEvalEvaluatorFactory`
  copied.** A copy lost the exact form of the expectation, the expected object arrived as its JSON text, and the call
  carried the object, so equal values reported `args mismatch`. That path now compares the text, as the framework's own check
  does: key order and white space decide there.
- **`UseOpenAISpeech` with `UseAsDefault` says so when the default stays with another registration.** The default is
  registered with `TryAdd`, so a host that called `UseVoice` first kept speaking with ElevenLabs while the option said
  OpenAI, and nothing was written. A warning now names it at startup; call `UseOpenAISpeech` before `UseVoice`, or leave
  `UseAsDefault` off. The registration rule is unchanged.
- **The AG-UI endpoint checks the client-side tools of the definition the run takes.** It read the current definition before
  the experiment assigned a version, so an experiment arm that carried a client-side tool the front end had not declared
  started a run that waited for a result nobody could produce, and a current version that carried one the arm did not
  refused a run that needed nothing. The check now runs inside the turn preparation, with the assigned version.
- **A callable agent in tool mode can no longer take the name of a task list, agent mode or file memory tool.** The rule
  checked the agent's own tools, skill tools, `search_knowledge` and the session workspace, but not the tools a harness agent
  has by default (`todos_*`, `mode_get`, `mode_set`) or file memory adds (`file_memory_*`). An agent named `todos-add` made two
  tools of one name and the model provider refused the request with `400`. Validation and the compiler now report it.
- **`GET /api/stats/timeseries` answers for every instant a date can hold, on every store.** `to=0441-05-05T00:00:00Z` answered `503 Persistence store unavailable` on
  SQL Server (its legacy `datetime` type starts in 1753, and the bucket arithmetic converted to it), as did a range that ends in the last hour of the year 9999 (a bucket
  added past the end of `datetime2`). On PostgreSQL the first and the last instant of `DateTimeOffset` reach the server as `-infinity` and `infinity`, and the series
  generated between them never ended: the request ran until the command timeout and answered `503` after 30 s. On SQLite 3.44, the oldest version supported, a range that ends in the
  last second of the year 9999 answered its first bucket only: the query read the end of the range through `datetime()`, which rounds the fraction past the last instant the date
  functions hold and answers `NULL`. The in-memory store walked past the last bucket of the year 9999
  and threw; so did every store when `to` was in the first 24 hours of year 1 and `from` was left out (`500`). The range now starts at the first instant of year 1 in that case.
  The weekly bucket of the score summary also started on the following Monday for a score dated before 1900 on SQL Server, and a score before 1753 failed the summary.
  Custom `IRunStore` and `IRunScoreStore` implementations are held to the same: new contract tests `RunStoreContract.Time_series_answers_a_range_anywhere_in_the_years_a_date_can_hold`,
  `RunStoreContract.Time_series_counts_a_run_that_started_at_either_end_of_the_date_range_in_its_own_bucket`, `RunScoreStoreContract.Week_buckets_start_on_Monday_before_1900_too` and
  `RunScoreStoreContract.Hour_and_day_buckets_hold_a_score_from_any_year_a_date_can_hold`.
- **A retention policy of more days than the calendar has keeps everything, and no longer fails the preview.** `PUT /api/retention/{target}` accepts any `maxAgeDays` from 1 up, and the
  cutoff `now - TimeSpan.FromDays(maxAgeDays)` threw for about 739 000 days and more (a result before year 1) and for more than 10.7 million (a `TimeSpan` cannot hold them):
  `GET /api/retention/preview` answered `500` and a run of that target could not compute its cutoff. The cutoff is now the first instant a date can hold, and no row is older.
- **An audit entry whose actor, action or entity is longer than its SQL Server column is stored shortened, no longer lost.** The entity of an entry is a prefix and the name the caller chose
  (`session:` and the longest session id the API accepts is 208 characters) and the actor is whatever claim the identity provider sent; the `audit_log` columns hold 200 characters. The write
  failed, the recorder logged it and carried on, and the operation (the delete of that session, for one) left no entry. A label over the column is now stored as its first 167 characters, `~` and
  the first 32 hexadecimal digits of its SHA-256; the hash chain covers the form that is stored, and `GET /api/audit?entity=` (or `actor`, `action`) shortens the filter the same way, so asking for the whole
  label finds the row. PostgreSQL, SQLite and the in-memory store keep the label whole. A custom `IAuditLog` is held to storing the entry and finding it by the whole label, either way:
  new contract tests `AuditLogContract.A_label_longer_than_a_column_is_stored_found_by_the_whole_label_and_verified` and `AuditLogContract.Two_long_labels_that_share_their_start_stay_two_entries`.
- **`GET /api/data-subjects/{id}/export` and `DELETE /api/data-subjects/{id}` answer `400 Agent compilation failed` when a session of the subject belongs to an agent that cannot be compiled, instead of `500`.**
  Finding the conversation behind a session restores the session through its agent; a tenant provider binding whose configuration key has no value, or an egress policy that no longer allows the
  provider, made the catalog refuse the agent, and the three routes (export, erasure preview, erasure) let the exception out. Nothing is exported, deleted or written to the audit trail in that case,
  as before; the erasure is not skipped for the session, because skipping it would delete the subject's other rows, leave the conversation behind and answer `200`. The MCP server and the A2A
  endpoint answer a call to such an agent with their protocol's own error and a fixed text that names no configuration; that was already so.

- **The A2A agent card gives its interface address as an absolute URL.** `supportedInterfaces[].url` was the path (`/tracon/a2a/support`), built once when the endpoint was mapped. A client that resolves it against the card's own URL
  worked; the official A2A JavaScript SDK (`@a2a-js/sdk` 1.3.0) builds its transport from the value as written and failed on its first call with `Invalid URL`. The card is built per request now: the scheme, host and
  path base the request arrived on (`Request.Scheme`, `Request.Host`, `Request.PathBase`), so a host behind a reverse proxy that runs `UseForwardedHeaders` (`XForwardedHost`, `XForwardedProto`) and `UsePathBase`
  gets the public address, and a host that does not gets the address of the connection. Tracon reads no forwarding header itself: a header the host does not honour changes nothing. A request with no `Host` header gets the
  path as before. The response carries `Vary` on `Host`, `X-Forwarded-Host` and `X-Forwarded-Proto` so a cache that keys on the URL does not serve one caller's address to another. The card is answered by Tracon and no longer by the
  SDK's `MapWellKnownAgentCard`; its name, route, `ETag` and `Last-Modified` are unchanged. Its `Cache-Control` is `private, max-age=300` (it was `public, max-age=3600`): the body depends on the request's host now, and a shared cache
  that ignores `Vary`, behind a proxy that passes a forwarded header through unchecked, would have kept one caller's address for every caller for an hour. A client or a gateway that cached the card for an hour caches it for five minutes, and only for the one caller. An application that is reachable under any host name sets `AllowedHosts`, as it does for any absolute address it builds. A card with a fixed
  public address independent of the request (a `PublicBaseUrl` option) was not added: nothing in the options surface asked for it, and it can be added later without breaking anything.

- **`POST /v1/responses` no longer writes the exception text of a failed tool into its answer.** A tool that threw an exception of its own (not a `TraconException`) was reported to the model as `Error: Function failed.`, but the `function_call_output` item of the Responses answer, buffered and streamed, carried the exception's type name and message, for example `InvalidOperationException("Server=db.internal;Password=…")`. A tool's exception can hold a connection string or a path. The item now carries the text the model was given; the run endpoint and Chat Completions always did. The full exception stays in the log and in the tool's span.
  What to do: nothing. A client that read the exception type out of `output` should read the run record instead.

- **A live voice session whose provider refuses the sideband connection is answered with `502 Bad Gateway`.** `POST /api/voice/live/sessions` answered `500` with an empty body when the provider accepted the create call and then refused the WebSocket handshake of the sideband; a refused create call already answered `502` with a problem document. The slot is released and the run record is closed with `Error`, as before.
  What to do: nothing. A client that took `500` for this refusal should handle `502` as it handles a refused create call.

- **A run that the run budget stops is answered with `422 Unprocessable Entity`, not `502 Bad Gateway`, when the answer has not begun to stream.** `POST /api/runs/{runId}/replay`, a non-streaming `POST /api/agents/{name}/run`, and the non-streaming `POST /v1/chat/completions` and `POST /v1/responses` answered `502` for a refusal that Tracon itself makes (`TraconRunBudgetExceededException`); a `502` says the provider is broken and sent the caller looking at the wrong system. The problem document (the OpenAI-shaped error on the `/v1` endpoints) now carries `errorType` `run_budget_exceeded` and names the setting to raise, `Tracon:AgentGraph:MaxTotalTokens` for the token budget. A replay also names the new run, which ends `Failed`. `422` is declared on the two `/v1` operations; the replay and run operations already declared it.
  What to do: a client that retried a `502` from these endpoints should not retry this `422`; raise the budget or shorten the work.

- **The A2A streaming answer carries `X-Accel-Buffering: no`.** `SendStreamingMessage` is written by the A2A library, which sets no such header, so an nginx with its default buffering held the first events of a quiet run back until its buffer was full; the other streams Tracon serves always carried it. The header is set on every answer of the A2A endpoint. The library still writes no byte, headers included, until its first event, so a proxy in front of a model that stays silent sees nothing before the agent answers.
  What to do: nothing. Give the A2A location of a proxy an idle timeout longer than your slowest agent.

- **The `501` of an `Idempotency-Key` sent to a host that turned idempotency off says what happened.** The body said the request "is processed ANYWAY"; the endpoint answers without running anything and stores nothing. It now says the request was not processed and to send it again without the header, or to enable idempotency.
  What to do: nothing. A client that read the old sentence as "the run exists" should expect no run.

- **Breaking: a webhook subscription, an inbound trigger and a job schedule saved without `enabled` are saved paused.** `PUT /api/webhooks/{name}`, `PUT /api/triggers/{name}` and `PUT /api/schedules/{name}` filled in `enabled: true` for a body that left the member out, and the generated `Tracon.Client` and `@tracon/client` sent the same default. Each of them starts work the moment it is saved (a delivery to a URL, a run for a caller's event, a job on a timetable), so a body that only named the target started it. The members now default to `false` and the published document says so. A `PUT` replaces the resource, so a body that leaves `enabled` out also pauses one that was on; a body that names `enabled` is read as before, and resources already stored are not touched. A quota stays on by default: a quota that is saved and not enforced is the unsafe way to be wrong. The console forms send `enabled` themselves and are unchanged.
  What to do: send `"enabled": true` when you save one of the three and mean it to run. A call made with `TraconApiClient` or `@tracon/client` that never set the member now saves a paused resource.

- **A failed Google image generation no longer writes the key the host was set up with into the log or a span.** The Google SDK puts the provider's answer into its exception (`API key not valid: <the key>`), and the telemetry ring around the image generator logged that exception and copied its message to the span, so a provider that quotes the key it refused left it in both. The chat pipeline already replaced the key in its own failures; the image generator now has the same replacement, and its failure is a `ProviderInvocationException` that names the provider, the fault and the status with the provider's text, key replaced, as its inner exception. The OpenAI and Azure OpenAI image calls never carried the service's text, and neither do the OpenAI and Gemini speech clients.
  What to do: nothing. `POST /api/images/generate` answers `502` with that sentence in `detail` instead of `ClientError failed. (ref: …)`; the full text stays in the log under the same `ref`.

- **A SQL idempotency reservation that races a release is no longer answered `InProgress` when the row in its way is old enough to take over.** A request with a `ReservationTimeout` that meets an unfinished reservation older than the timeout takes it over. When another request released the key and reserved it again between the takeover and the read of the row (a failed request releases its key), the second read found a fresh row and the request was answered `InProgress`, which is `409 Conflict` on the HTTP surface, although the row was old enough to take over: no order in which the two requests could have run explains it. The reservation now starts again in that case (at most five attempts, as for a row that was gone). It happened on PostgreSQL, SQL Server and SQLite and needed two requests for one key within a few milliseconds; the in-memory store was not affected.
  What to do: nothing. A custom `IIdempotencyStore` over a database should read the row it decides on in the statement that decides, or start over when the row it reads is not the row it tried to take over.

- **The published HTTP document writes down the defaults the server always applied, and declares its free-form maps as open.** Against 1.0.0-preview.6, 20 members of the published HTTP document changed, and so did `Tracon.Client` and `@tracon/client`, which are generated from it. Three kinds:
  - *A default the server already applied is now in the document*, so a generated client starts with it and a body that leaves the member out means what it always meant: `ResponseCacheSettings.lifetime` (10 minutes), `CanaryPolicy.minSampleSize` (20), `CanaryPolicy.rampInterval` (1 hour), `AgentSkillResourceDefinition.mediaType` (`text/plain`), `McpServerRequest.enabled` (`true`), `McpServerRequest.requiresApproval` (`true`), `QuotaSaveRequest.enabled` (`true`), `JobScheduleSaveRequest.timeZone` (`UTC`) and `AgentSkillRequest.enabled` (`true`). Nothing about the server's behavior changed.
  - *A default that changed*: `RetentionPolicySaveRequest.enabled`, `JobScheduleSaveRequest.enabled`, `InboundTriggerSaveRequest.enabled` and `WebhookSaveRequest.enabled` are `false` now (see the entries on paused saves above).
  - *A free-form map says what it accepts*: `ModelBinding.providerSettings`, `AgentDefinition.metadata`, `AgentDefinitionRequest.metadata`, `AgentSkillDefinition.metadata`, `AgentSkillRequest.metadata`, `EvalExpectedToolCall.arguments` and `ToolInputResponse.content` carry `additionalProperties` (any value). In `Tracon.Client` the C# type of these members changed from `object` to `IDictionary<string, object>` (nullable where the member is optional), so code that assigned another kind of object to one of them no longer compiles; reading one as before works. A body already sent was a JSON object and is unchanged.
  What to do: regenerate a client you generated from the document. With `Tracon.Client`, assign a dictionary to the seven members above; with `@tracon/client`, the map was typed `Record<string, never>` (no value could be set) and is a map of unknown values now (`{ [key: string]: unknown }`, or `null` where the member is optional).

## [1.0.0-preview.6] - 2026-10-27

Agents and workflows gain the controls a production host needs before the surface
freezes. The new `Tracon.AGUI` package lets a front end that speaks the AG-UI protocol
run a Tracon agent. An agent keeps files in a workspace for each session and remembers
what its user said in earlier sessions, a tool can ask the user for input in the middle
of a call (MCP elicitation), and a workflow waits for a tool approval that a person
answers. A callable agent can be pinned to a version, and a version number is never
given twice for one name. A spent call-tree budget or tenant cost quota now stops a tool
call, a function node or an agent step before it starts; a workflow continuation keeps
the budget of the runs before it; and a configuration value Tracon cannot read stops the
host at startup. The release adds three migrations to each SQL provider and breaks
source in several places: read Upgrading from 1.0.0-preview.5 first.

### Upgrading from 1.0.0-preview.5

- **Migrations.** PostgreSQL `0063`–`0065`, SQL Server `0051`–`0053` and SQLite `0050`–`0052`.
  With `AutoApplyMigrations` (the default) they run at startup. They add the `expected_tool_calls`
  column of an eval case, an index on the agent files of a tenant by path, and the
  `agent_definition_version_counters` table, which starts the counter of each agent at the version
  it holds today. No column is dropped. An agent that was deleted and created again before the
  upgrade keeps only the numbers it holds now (see the `IAgentDefinitionStore` entry, Changed).
- **Public types changed.** Each entry below (Changed) says what to do:
  - `AgentDefinition.CallableAgentNames` and `AgentDefinitionRequest.CallableAgentNames` are
    `CallableAgents`, a list of `CallableAgentReference`; a body that still carries
    `callableAgentNames` is refused with `400`.
  - `ModelBinding.AllowConcurrentToolCalls` is `ModelBinding.ToolLoop.AllowConcurrentToolCalls`; a
    body that still carries the old key is refused with `400`.
  - `EvalCase.ExpectedTools` and `EvalCaseDraft.ExpectedTools` are `ExpectedToolCalls`; a body that
    still carries `expectedTools` is refused with `400`.
  - `IJobStore.LeaseAsync` takes one `JobLeaseRequest`.
  - A custom `IAgentDefinitionStore`, `IRunStore` or `IJobStore` must pass the new cases of
    `AgentDefinitionStoreContract`, `RunStoreContract` and `JobStoreContract`.
  - `AddSpeechSynthesizer(name, null)` and `AddSpeechTranscriber(name, null)` no longer compile.
  - `Tracon.Client`: `EvalCaseInput.SourceKind` and `EvalCasePromotionRequest.SourceKind` are
    `EvalCaseSource`, `VoiceSessionRecord.EndReason` is `VoiceSessionEndReason`, and the empty
    `SourceKind2` class is gone (see the nullable enum entry, Fixed).
- **Behavior changes most likely to reach an upgrade**, each described in its entry below:
  - A configuration value Tracon cannot read stops startup, and so does a list or map key that
    holds one value. Start the application once: the keys it names were ignored until now.
  - The eight `tracon.*` metrics that carried `tracon.tenant.id` carry it only when
    `Tracon:Observability:IncludeTenantTag` is `true`.
  - A tool call, a workflow function node or an agent step does not start once the call-tree budget
    or the cost quota of the tenant is spent, and a workflow continuation starts from what the runs
    before it spent.
  - An `IToolAuthorizationHandler` that denies `ToolEffect.External` now also closes
    `search_knowledge` and `search_conversation_memory`.
  - `/v1/chat/completions` refuses a model setting the agent owns, tool-call history and unknown
    roles with `400`.
  - With strict session ownership, an A2A message needs a caller identity to own the conversation.
  - `agentReview` and `toolCallArgsMatch` are built-in names; a criterion or check registered in
    code under either name is refused.
  - An `IAgentDecorator` with an `Order` above 0 no longer sees `TraconRunOptions`.
- Pin every Tracon package to the same exact version. The pre-release Microsoft Agent Framework
  hosting packages stay pinned at `1.25.0-preview.261014.1`, `Microsoft.Agents.AI.Hosting.OpenAI` at
  `1.25.0-alpha.261014.1` and `A2A.AspNetCore` at `1.0.0-preview3`. The Model Context Protocol SDK
  moves to `2.3.0`.

### Added

- **A callable agent can be pinned to a version of the callee: `CallableAgentReference.Version`.** An entry of
  `AgentDefinition.CallableAgents` with a version runs that stored version in every call mode (background tasks, one tool
  for each agent), its child run row records that version, and, for an agent kept in the database, the description the model reads comes from it. An entry with
  no version runs the callee's current version, as before. A caller that a workflow step or an approval resumption pins to
  a version of its own now runs the callee versions *that version* names: a parent pinned to version 1 no longer calls a
  child at version 3 unless version 1 says so. A new version of a pinned callee leaves the compiled caller as
  it is. A name converts to a reference without a version (`CallableAgents = ["editor"]`), so a list of names stays a list of
  names. A save, `POST /api/agents/validate` and the compile refuse a version below 1, a version the callee does not have, a
  pin on an agent defined in code and a name listed twice: the codes are `callable_agent_version_invalid`,
  `callable_agent_version_not_found` and `callable_agent_duplicate`, each with the path of the entry. A pin that stopped
  holding after the save fails the caller by name before its first model call. The agent editor of the console shows a
  *Version of … to run* select under each checked agent that has versions and keeps a pin it saved; the version compare
  shows a change of pin. The OpenAPI document and both generated clients carry the new schema.
- **`WorkflowAgentStepOptions.AgentVersionParameter` lets a run choose the version of an agent step in a graph built in code.**
  Set it to the name of a run parameter declared in `WorkflowRegistrationOptions.Parameters`. The step reads the value
  each time it runs: empty or absent runs the agent's current version, a whole number from 1 runs that version and the
  step's run row records it. A value that is not a whole number from 1, a name the workflow does not declare, a version the
  agent does not have and an agent defined in code fail the step by name before its model call; the error for a value that
  is not a number never repeats it. It cannot be set together with `AgentVersion` (`GetWorkflowAgentStep` throws
  `ArgumentException`). A run that continues after an answer reads the value the run started with: a number keeps its
  version through the wait, an empty value still means the current version when each step runs.
- **`openai.strictJsonSchema` and `azure-openai.strictJsonSchema` ask OpenAI to enforce the response schema while the
  model generates.** Set either to `true` in `ModelBinding.ProviderSettings` (`OpenAIProviderNames.StrictJsonSchemaSetting`,
  `AzureOpenAIProviderNames.StrictJsonSchemaSetting`; `SupportedSettings` is no longer empty). The request then carries
  `strict: true` on the response format of an agent whose `ResponseFormat` is a JSON schema. It reaches the response
  format only: the tools of the agent stay non-strict, and a fallback link, which receives no provider settings, is not
  strict. The setting is off by default. `openai` reads it on both API surfaces and on every `UseOpenAICompatible()`
  registration; a server that does not know strict mode can refuse the request.
- **`POST /api/agents/validate` returns the response schema each provider's client sends.** The report has a new field
  `responseSchemas`, one entry per binding and per fallback link (`provider`, `model`, `strict`, `schema`), for providers
  that implement the new `IResponseSchemaSupport` (`OpenAI` and `Azure`). Three warnings name what differs from the schema you
  wrote, each with JSON Pointers into it: `response_schema_optional_required` (an optional property that does not allow
  `null` is sent as required), `response_schema_keyword_not_enforced` (a bound such as `maxLength` or `pattern` is sent
  as description text) and `response_schema_strict_unsupported` (strict mode only: the parts OpenAI refuses with HTTP 400,
  which are `oneOf`, `allOf`, `if`, `then`, `dependentRequired`, `dependentSchemas` and an object without
  `additionalProperties: false`). The last one is reported for `openai` and `openai-responses` on `api.openai.com`, the
  only service measured, and it is a warning so that it never stops a definition from being saved. The OpenAPI
  document and both generated clients carry the new field and the three codes.
- **`IResponseSchemaSupport` and `ResponseSchemaShape`.** An optional interface of an `IModelProvider`: given a binding and
  the author's schema, it returns the schema the provider's client sends (`EffectiveSchema`), whether the request is strict,
  and the three lists above. A provider that does not implement it adds nothing to the report.

- **`UseGoogleSpeech` registers a Gemini text-to-speech model as the named provider `gemini`,** with
  `GoogleSpeechOptions` (`Model`, `Name`, `MaxCharactersPerRequest`, `MaxDialogueCharactersPerRequest`,
  `DialogueSpeakerMode`, `Voices`, `UseAsDefault`). One instance speaks one voice (`POST /api/voice/speak` with
  `"provider": "gemini"` answers a WAV file) and voices a dialogue of exactly two voices through
  `GetDialogueSynthesizerAsync`. It shares the client of `UseGoogle` and the provider name `google`, so one egress rule
  covers chat, images and speech, and a tenant with its own Google key is served with that key on the client its chat
  requests use. The speaker format of a dialogue depends on the model generation, and the wrong one answers `400`: set
  `DialogueSpeakerMode` to `PartMetadata` (the `gemini-3.8` models, the default) or `TextLabels` (`gemini-2.5-flash-preview-tts`,
  `gemini-3.1-flash-tts-preview`). The audio is a WAV file or raw 16-bit PCM (`OutputFormat` `wav` or `pcm`); a stream
  is raw PCM. Character timing is refused, and billing is an estimate.
- **`SpeechProviderDescriptor.Dialogue` and `GET /api/voice/providers` report whether a speech provider can voice a
  dialogue.** The value is the provider's `SpeechDialogueCapabilities` (most voices, most characters, whether it reports
  timing) or `null`. A caller no longer learns it from the failure of `GetDialogueSynthesizerAsync`. The OpenAPI document
  and both generated clients carry the new field.
- **`SpeechDialogueCapabilities.Check(request, providerName)` is the rule a dialogue implementation applies before it calls
  its service.** The built-in ElevenLabs client and the Gemini synthesizer use it, with the same messages; a
  synthesizer of your own calls it to refuse an empty turn, a turn without a voice, too many voices or too many
  characters, and never to split or cut the dialogue.

- **A front end that speaks the AG-UI protocol can run a Tracon agent.** The new package `Tracon.AGUI` adds
  `MapTraconAGUI()` (`POST /tracon/agui/{agentName}`, after `MapTracon()`): the body is an AG-UI `RunAgentInput`, the
  answer is the AG-UI event stream. It is a Tracon run: recorded, tenant-scoped, role-, key-scope- and
  session-owner-checked, counted against the quota and priced, with the same protection as `MapTracon`. The thread is the
  session, and only the messages after the last assistant message are new input. A tool the front end declares never
  becomes a tool the model can call: a client-side tool registered with `AddClientTool` and named in the agent runs on the
  front end with the schema from the code, a carried client-side tool the request does not declare is `400`, and a
  declared tool the agent does not carry is ignored and recorded on the run (`RunEventCustomTypes.AGUIToolsIgnored`). A
  tool that waits for approval, and an MCP server's request for input, end the run with an interrupt; the answer is the
  next request's `resume`. The approval is audited as `approval.decision` with `"surface": "ag-ui"`, before it is
  applied. The first event after `RUN_STARTED` is a `CUSTOM` event named `tracon.run` that carries the Tracon run id. The
  package takes the AG-UI SDK (`AGUI.Server`, `AGUI.Abstractions`) and is not part of the `Tracon` meta package. See
  [AG-UI front ends](https://tracon.dev/guides/ag-ui/).

- **A tool can ask the user for information in the middle of a call (MCP elicitation).** Tracon now tells
  every MCP server it connects to that it can answer such a request, with form fields only. In a run started with
  `POST /api/agents/{name}/run` (or over the AG-UI endpoint) and a `sessionId`, the request stops the run as `AwaitingInput`: the stream sends an
  `inputs` event right before `done` (a response with `Idempotency-Key` carries `inputs` in its body), one entry per
  request with `requestId`, `toolName`, `serverName`, `message` and `requestedSchema`. Answer in the next request of the
  session with `AgentRunRequest.InputResponses` (`ToolInputResponse`: `RequestId`, `Action` of `ToolInputAction`
  `Accept`, `Decline` or `Cancel`, and `Content` for `Accept`). The tool call then runs again from its start with the
  answer, so a server must take the same call twice; the replay asks no second approval. Every other request gets
  an explicit `decline` and, inside a run, a `tracon.tool.input.declined` run event (`RunEventCustomTypes.ToolInputDeclined`)
  that names the reason: a run without a session, an OpenAI-compatible call, an A2A task, an MCP tool call, a queued run, an
  agent called by another agent, a request to open an address (`url` mode), and a server on the earlier protocol. A tool
  call stops for input at most once: if the server asks something else the second time, it gets `decline`, never the
  old answer. A wrong answer is `400` (unknown or repeated `requestId`, a field the server did not ask for, a required
  field left out, a value of the wrong type) or `409` (already answered); another user's session is `403`, as for every
  run. The values go to the server and nowhere else. The audit entry `tool_input.answer` names the request, the server,
  the tool, the action and the names of the fields, never a value, and it is written before the call runs again: it is the
  **eighth fail-closed audit operation** (the published set of seven grows by one), so an answer that cannot be recorded
  is not applied. The playground shows a form made from the requested schema and says which server the answer goes to.
  `RunStatus.AwaitingInput` now also appears on the root agent run of a suspended call, and its `RunAwaitingInput` event
  carries `requestId`, `toolName` and `serverName`.

- **An agent can keep files in a private workspace for each session.** Set `AgentDefinition.Workspace`
  (`WorkspaceSettings`: `Enabled`, `ReadOnly`, `DisableReadApproval`; also `AgentDefinitionRequest.Workspace`,
  `AgentDescriptor.Workspace` and `workspace` in the HTTP body). The agent then lists, reads, searches, writes,
  edits and deletes files with the eight `file_access_*` tools of the Microsoft Agent Framework, in an area that
  belongs to one session of one agent: another session does not see the files, and they are not the agent's file
  memory. Tracon runs each tool through the same chain as a tool registered in code: your
  `IToolAuthorizationHandler`, argument validation, the tool timeout and the approval step. The tools that change a
  file (write, replace, replace lines, delete) always ask for approval; `DisableReadApproval` only reaches the
  tools that read, and `ReadOnly` offers the tools that read and nothing else. `Tracon:Workspace`
  (`TraconWorkspaceOptions`) limits a file (256 KiB), the files of a session (5 MiB) and the workspaces of a tenant
  (500 MiB), and a file also counts 1 KiB for its row; a write past a limit is refused, the model reads "Workspace quota reached", and the run goes on. The
  files go with their session: `DELETE /api/sessions/{id}`, a data subject erasure (its preview, export and delete
  include them under `session_workspace`) and the `sessions` retention target delete them. A run with no session,
  a workflow run and a replay have no workspace. A host that exposes an agent over A2A or MCP must make its
  workspace read-only with `DisableReadApproval`, or the host refuses to open the agent. The console has three
  boxes for it, and the sample has a `workspace-drafter` agent. A tool of your own cannot take the name of one of the eight file tools,
  an agent that has a workspace cannot have a `/` in its name, and an agent with file memory cannot be named
  `~workspace…`. The automatic continuation of an interrupted run refuses an agent that has a workspace. The
  default file store is in memory and loses the files at a restart: use a SQL provider. SQL Server counts the
  UTF-16 bytes it stores, so a limit there holds half as many ASCII characters. Migration `0064` (PostgreSQL),
  `0052` (SQL Server) and `0051` (SQLite) add an index on `agent_files (tenant_id, path)`; the queries behind
  the limits and the deletion would otherwise read the whole table.

- **An agent remembers what its user said in earlier sessions.** Set `MemorySettings.EnableConversationMemory`
  on a definition, call `UseConversationMemory(options => options.VectorDimensions = …)` once, and register a
  `Microsoft.Extensions.VectorData.VectorStore`. The agent then finds what the same user told it in an earlier
  session and gets it as context, before each turn (`ConversationMemorySearch.BeforeEachTurn`, the default) or
  through a `search_conversation_memory` tool the model calls (`OnDemand`). A record carries the tenant, the
  agent, the user and the session; a search looks at tenant, agent and user, so a user is remembered across
  sessions and never seen by another user, agent or tenant. A run with no user or no session neither reads nor
  writes. Only user and assistant text is stored, not tool results. The records go with their session:
  `DELETE /api/sessions/{id}`, a data subject erasure (its preview, export and delete include them under
  `conversation_memory`) and the `sessions` retention target delete them first. The store embeds the text, so
  that model call is not on the run's usage. The console has one box and one choice for it.
  Check the connector first: the `Microsoft.SemanticKernel.Connectors.*` packages (1.74 preview) call a member that
  `Microsoft.Extensions.VectorData.Abstractions` 10.7 removed, and fail at search time without a build warning;
  `CommunityToolkit.VectorData.*` 1.0 works. A workflow run, and the agent steps below it, remember nothing: the
  workflow's session id never gets a session record, so nothing could delete what they kept. The records hold the
  message text in plain text, in your store, outside content protection.

- **A definition can turn the approval of the two skill read tools off.** Microsoft Agent Framework asks for
  approval before `load_skill`, `read_skill_resource` and `run_skill_script`, so an agent with skills could
  not run where nobody can answer: an A2A or MCP call, a run with no session, a scheduled run. The new
  `SkillSettings` record (`AgentDefinition.Skills`, `AgentDefinitionRequest.Skills`, `AgentDescriptor.Skills`,
  and `skills` in the HTTP body) has one member, `DisableReadApproval`. With `true`, `load_skill` and
  `read_skill_resource` run without approval. `run_skill_script` keeps its approval: it runs code, so no member
  of the definition turns that off (a standing approval rule can still approve it). The default is unchanged, a definition stored before this release reads back with all three
  tools asking, and the console's skills section has one box for it. A definition that sets `Skills` but
  names no skill gets the validation warning `skill_settings_without_skills`. Skill text reaches the model as
  instructions, so turn the box on only for skills that a tenant administrator writes.

- **A workflow waits for a tool that needs approval, and a person answers it.** Before, an agent step
  whose tool needs approval failed the whole workflow unless an auto-approval rule existed. Where a
  Microsoft Agent Framework pattern hosts the agent (a stored `Sequential`, `Concurrent`, `Handoff`, `GroupChat` or `Magentic` workflow
  defined with `agentNames`, and a code graph that binds the agent with `GetWorkflowAgent`), the workflow now stops: the step's run
  closes `AwaitingApproval`, the workflow run closes `AwaitingInput`, and the request has the new form
  `WorkflowRequestForm.ToolApproval`, whose prompt names the tool and adds what your
  `IToolApprovalPresenter` says about the call (the arguments are not copied). Answer it with
  `POST /api/workflows/runs/{runId}/respond`: `approved`, an optional reason in `text` that the agent
  reads, and `remember` (new on `WorkflowRespondRequest`) to save a rule for that agent and tool. The
  answer carries a decision only: the tool call comes from the request the workflow recorded, so a
  `data` value is refused with `400`, and so is `remember` with `approved: false` or on any other
  form. The decision is written to the audit trail as `approval.decision` before the workflow
  continues; an entry that cannot be written refuses the answer. The tool runs once, in the new run the
  answer opens, in whichever process takes the answer. A request nobody answers closes the step that
  waited with the workflow when its time limit passes. The console's workflow card asks for the
  decision, a reason and the rule. An agent node of a `Sequential` node list and a step bound with
  `GetWorkflowAgentStep` run the agent in a plain function node that cannot wait, so a tool that needs
  approval still fails the run there, and so does a tool of the `Magentic` manager; an agent that a
  step's agent calls as a sub-agent still cannot ask. A tool approval is answered once, whatever the
  workflow's response mode: the same decision again follows the run the first one started, and a
  different one is `409`.

- **An A2A conversation keeps its history, and it belongs to the caller that started it.** A message
  that carries a `contextId` now continues a conversation: Tracon stores the session and the agent sees
  the earlier turns. Before, the reply carried the `contextId` back but the agent saw one message, so
  a caller believed it was in a conversation that did not exist. A conversation is stored under the
  tenant, the agent, the caller and the `contextId`, and a caller that sends the `contextId` of another
  caller starts a new conversation. The caller is the signed-in user (`Tracon:Audit:ActorClaimType`
  applies), the API key, the static `AuthToken`, or, with no identity at all, the local operator; all
  callers without an identity share one conversation space, and a signed-in user whose identity cannot
  be read is refused. The session identity is `a2a:` followed by a SHA-256 digest of the four parts, so
  a `contextId` of any length fits the session identity column. Each turn re-sends the history to the
  model, so the tokens per message grow with the conversation. `UseA2A()` registers the store for each
  exposed agent and an `AgentIsolationKeyProvider`; a store or a provider the application registers
  itself wins. A message without a `contextId` is still a single turn, but Tracon stores a session for it too (it makes up a `contextId` and the reply carries it), and session retention is off by default; set a maximum age for the `sessions` target to bound the table. The change adds no migration.

- **An eval case lists the tool calls it expects, with their arguments, and `toolCallArgsMatch` checks
  them.** `EvalCase.ExpectedToolCalls` is a list of `EvalExpectedToolCall`: a tool `Name` and optional
  `Arguments`. The new check kind `toolCallArgsMatch` passes a case when, for every entry, the agent
  called a tool of that name and one such call carried every listed argument. The listed arguments are
  a subset (the call may carry others) and a value compares by its JSON meaning: `2` equals `2.0`, an
  object equals one with the same members in any order, and a `null` value means "absent or null".
  Microsoft Agent Framework's own `ToolCallArgsMatch` compares a number by its .NET type and an object
  by its text, so an expected `2` never matched; Tracon's check does not use it. The reason of a failed
  case names each entry (`not called`, `args mismatch`) and never repeats an argument value. A custom
  evaluator receives the same calls on `EvalItem.ExpectedToolCalls`, as Microsoft Agent Framework
  reads them. The console's case editor takes a tool name and a JSON object of arguments for each call
  and refuses an argument text that is not a JSON object. Promoting a reference run writes the names
  of the tools the run called, without arguments. The change adds `eval_cases.expected_tool_calls`
  (migration `0063` PostgreSQL, `0051` SQL Server, `0050` SQLite). A cell of that column that SQL
  Server or SQLite holds as text and that is no longer the array Tracon writes reads as an entry no run
  can call, so the case fails instead of passing with nothing to check, and the listing still works.
  A custom `IEvalStore` meets this in `Tracon.Testing.Contracts.Xunit`: `EvalStoreContract` adds
  `EvalStoreContract.ReplaceCasesAsync_round_trips_an_expected_argument_of_every_json_kind`,
  `EvalStoreContract.ReplaceCasesAsync_reads_back_an_empty_list_for_a_case_that_expects_no_tool_call` and
  `EvalStoreContract.A_row_written_before_expected_tool_calls_existed_reads_back_its_names`, and renames
  `ReplaceCasesAsync_stores_expected_tools_and_context` to
  `EvalStoreContract.ReplaceCasesAsync_stores_expected_tool_calls_and_context`. The last one needs three
  hooks a store on SQL overrides (`SupportsRawSql`, `ExecuteRawAsync`, `QualifiedEvalCasesTable`, and
  `FormatIdForRawSql` when it spells an id otherwise); a store without SQL skips it.

- **A host registers a tool the model provider runs, and a definition selects it by name.**
  `AddHostedTool(name, kind, factory)` registers a web search, a code interpreter or a file search
  (`HostedToolKind`); the factory receives a `HostedToolContext` with the tenant, the provider of the
  agent's model and the services, and builds the Microsoft.Extensions.AI tool for that tenant. A
  definition lists the name in `ToolNames`, the same list as a function tool. The provider runs the
  tool inside the model call, so no approval, permission or timeout applies. A provider states which
  kinds its API surface runs through the new `IHostedToolSupport` (`HostedToolKinds`); a definition
  that selects a kind the provider would drop, on the primary model or on a fallback, is refused when
  the agent is built and by `POST /api/agents/validate` (`hosted_tool_unsupported`, with the path of
  the tool name), instead of running without the tool. Measured against the request each adapter
  writes: `openai-responses` runs all three kinds, `anthropic` and `google` run the web search and
  the code interpreter, `openai` (Chat Completions) and `azure-openai` run none. An agent selects at
  most one hosted tool of each kind; the cached compiled agent follows what the factory builds, so a
  tenant that replaces its vector store reaches the next run. `GET /api/tools` lists hosted tools with
  `ToolDescriptor.HostedKind`, the console shows a badge, and the sample has `hosted-openai`,
  `hosted-claude` and `hosted-gemini`.
- **A hosted tool call is priced.** `Tracon:Pricing:HostedTools:{provider}:{kind}:PerCall` sets the price
  of one call. The amount joins the run's non-token cost, so the budget, the quota and the
  `run.completed` webhook count it once, and a budget the call used up stops the next model turn. A
  kind with no price is listed on the run and not added to its cost (the run's
  `UnsummedItemCount`); it is never priced at zero, and the host logs one warning. The code
  interpreter is billed by container and its price per call is an estimate. When Anthropic bills more
  searches than the response shows, the difference is added. The harness's own web search is priced
  the same way; before, no hosted call had a cost. `ToolUsageUnits.Calls` names the unit.
- **An agent calls a callable agent with one tool call.** `SubAgentSettings.CallMode`
  (`SubAgentCallMode.Background`, the default, or `Tool`) picks what the model sees. With `Tool`,
  each agent in `CallableAgentNames` is one tool named after the agent (each run of characters
  other than letters and digits becomes one underscore), instead of Microsoft Agent Framework's
  background task tools. The sample `router` agent asked one question took 5 model calls and about
  3,600 input tokens with background tasks, and 2 model calls and about 410 input tokens with
  `Tool` (real OpenAI `gpt-5.4-mini`, three runs each); for work that runs in parallel,
  background tasks stay the better choice. The depth limit, the budget of the tree, the tenant
  check, the wait limits and the refusal of a sub-agent that needs tool approval apply in both
  modes. A callable agent whose tool name another tool of the agent already has (`ToolNames`, a
  skill tool, `search_knowledge`, another callable agent) is refused by validation and save
  (`sub_agent_tool_name_conflict`, `400`) and by the compiler. The agent editor has a control for
  the mode and the version compare shows it. A sub-agent that fails because its model provider
  is down, or because it no longer exists, answers the parent with the reason as the tool result,
  as a background task does. A row saved before this setting reads as background tasks.
- **A definition sets the model's request fields and the tool-call loop.** `ModelBinding` gains
  `Seed`, `TopK`, `StopSequences`, `FrequencyPenalty`, `PresencePenalty`, `ToolMode` (`auto`,
  `none`, `required` or `required:<tool>`), `AllowMultipleToolCalls` and `ReasoningOutput`
  (`None`, `Summary` or `Full`), and `ToolLoop` (`ToolLoopSettings`: `AllowConcurrentToolCalls`,
  `MaximumConsecutiveErrors`, `TerminateOnUnknownCalls`). They are part of the definition, so a
  version, an experiment variant and a replay carry them; before, only an agent extension could
  set most of them and `Reasoning.Output` could not be set at all. A provider states which of the
  fields its API surface sends through the new `ISamplingSupport` (`SamplingFields`). A definition
  that sets a field the provider would drop, on the primary model or on a fallback, is refused
  when the agent is built and by `POST /api/agents/validate` (`sampling_field_unsupported`, with
  the path of the field), instead of running without it. The shipped providers state what the
  model adapters send; the table is in Model providers. `Tracon.Testing`'s `FakeModelProvider`
  accepts every field, and the agent editor has controls for all of them.
- **Model content and workflow events Tracon has no type for are recorded, not dropped.**
  A hosted tool call or result (web search, code interpreter, image generation, hosted MCP),
  a provider `ErrorContent`, generated or attached data, a file reference, and any content
  type Tracon does not know yet are written as a `Custom` run event of type `tracon.content`
  (`RunEventCustomTypes.Content`). A `WorkflowEvent` that the workflow stream does not map,
  such as an event of your own that an executor of a code workflow raises, is written as
  `tracon.workflow.event` (`RunEventCustomTypes.WorkflowEvent`); its warning in the log is
  now a debug entry. The payload holds no data bytes, no URI, no tool inputs or outputs;
  its free text is the provider's error message and the text of a string workflow payload,
  cut at 2 048 characters, and any other workflow payload is named by its type only. Both
  payloads follow `RecordToolPayloads`. Unlike the quota and truncation notices,
  `tracon.content` is not sent on the live `POST /api/agents/{name}/run` stream; a workflow
  run's stream sends `tracon.workflow.event` like every recorded event.
  Plain text with `RecordMessageDeltas` off, reasoning with `RecordReasoningDeltas` off,
  usage and approval content stay as they were. Read the events from
  `GET /api/runs/{id}/events`.
- **A named agent extension reaches Microsoft Agent Framework options on a compiled agent.**
  `AddAgentExtension(name, configure)`, `AddAgentExtension<T>()`, and an instance overload
  register code that sets a framework option, adds an `AIContextProvider`, or wraps the
  agent with `context.Use`. A definition selects it with the new `ExtensionNames` list, in
  call order, and the agent editor offers the registered names (`GET /api/agent-extensions`).
  The agent still goes through the definition compiler, so it keeps the model rings, the
  tenant's own provider key, the egress policy, and cost. The compiler refuses a change to
  an option the definition or a tenant and security decision owns, and names the extension
  and the option. `AgentDefinition`, `AgentDescriptor`, and `AgentDefinitionRequest` gain
  `ExtensionNames`. A provider an extension adds can add tools, and those skip the tool
  chain; a replay that plays tools back does not run extensions.
- **Any `Microsoft.Extensions.AI` speech client serves a named Tracon speech provider.**
  `AddSpeechSynthesizer(name, TextToSpeechClientBinding)` and
  `AddSpeechTranscriber(name, SpeechToTextClientBinding)` take the client from the container,
  by service key or unkeyed. Every call passes the tenant's egress policy against the binding's
  provider name; a tenant with its own key for that provider is refused; the host stops at
  startup when the client is missing or has no provider name. The binding declares the
  character limit and the voice list, which the client cannot report. Billing is an
  estimate, character timing and dialogue are refused. No public member names a
  `Microsoft.Extensions.AI` speech type.
- **`UseOpenAISpeech` registers OpenAI text-to-speech and speech-to-text** as the named
  providers `openai`, with `OpenAISpeechOptions` (`SynthesisModel`, `TranscriptionModel`,
  names, `MaxCharactersPerRequest`, `Voices`, `UseAsDefault`). Each name is bound to one model.
  The clients run on the shared OpenAI client's pipeline and not on `AudioClient`, so a host
  publishes with Native AOT.
- **A factory agent built outside the model registry logs one warning.** When the chat client
  of an `AddAgent(name, factory)` agent did not come from `IModelProviderRegistry`, the catalog
  writes a warning the first time it resolves that agent name, because its model calls skip
  the model rings. An agent that exposes no chat client gets no warning, and a resolve never
  fails because of the check. The guide "Use any Microsoft Agent Framework feature" compares
  the decorator, the factory agent, and the custom agent source by what each keeps, and
  `samples/Tracon.Samples.MafFeatures` builds all three.

- **`TraconErrorTypes` lists the error codes of runs, jobs and OpenAI-compatible errors.** One class holds them in one
  place: the type of a failed run (`tool_timeout`, `content_blocked`, `run_budget_exceeded`, …), the codes of a job the
  queue failed (`tracon.job.attempts-exhausted`, …) and the `error.type` of the OpenAI-compatible endpoints
  (`model_not_found`, …). The `*ErrorType` constants of the exception classes
  (`TraconToolTimeoutException.ToolTimeoutErrorType` and the others) and `JobErrorCodes` stay, and they carry the same
  values; no value changed, so no stored run record and no client that matches a code is affected. The codes of the
  findings that `POST /api/agents/validate` returns (`unknown_tool`, `cycle`, …) are listed the same way and are not
  public members. A code never changes inside a major version.
- **The release check compares HTTP, SSE, telemetry, configuration keys, error codes and the CLI with the last published
  version.** Until now only the .NET API had a check against the last release. From `1.0.0-rc.1` a removed or renamed
  endpoint, response field, event name, instrument, attribute, configuration key, error code, CLI command or option
  stops the release, and so does a change that the rules do not name. A patch release does not add to any of them.
  See [What 1.x promises for HTTP, telemetry, configuration, error codes and the
  CLI](https://tracon.dev/reference/versioning/#what-1x-promises-for-http-telemetry-configuration-error-codes-and-the-cli).

- **One tenant can no longer take every workflow slot of a process, or the front of the job queue.** The new
  `Tracon:Workflows:MaxConcurrentRunsPerTenant` (`TraconWorkflowOptions.MaxConcurrentRunsPerTenant`, off by default, from
  `1` to `MaxConcurrentRuns`) limits how many workflow runs one tenant has going at the same time, in two places. In a
  process, a run beyond the tenant's limit waits for a tenant slot **before** it takes a shared slot, so it holds nothing
  while it waits and never delays another tenant. In the job queue, a worker does not lease a queued workflow job
  (`tracon.workflow`, `tracon.workflow-run`) of a tenant that already holds that many leased, and leases the oldest job
  of another tenant instead; this count covers every process that shares the store, and it is read, not locked, so
  workers that lease at the same moment can take a tenant past the limit by up to their own number. The wait for a tenant
  slot counts toward `RunTimeout`, as the wait for a shared slot does. The setting is checked at startup, and a value that
  is not a number stops the host. See [workflow
  concurrency](https://tracon.dev/guides/background-work/#limit-workflow-runs-per-tenant).

- **Another agent can be the stop criterion of a loop: `agentReview`.** A `LoopCriterion` with `Kind = "agentReview"` names
  a reviewer agent of the catalog in the new `ReviewerAgent`, and optionally a version in the new `ReviewerAgentVersion`.
  After each iteration the reviewer reads the request, the iteration number and the draft (the last assistant message),
  and answers with `{"approved": true|false, "feedback": "..."}`: `true` stops the loop, `false` sends the feedback to
  the agent as the next input. The reviewer runs as a child run of the run under review, through the same door every
  sub-agent call uses, so the tenant check, the depth limit, the run and token budget, the quota, the wait limit and the
  refusal of a tool that waits for approval all apply. A refused call, a failed call and an answer that is not that
  object are failures of the criterion, and `OnCriterionError` decides what follows; an answer that cannot be read is
  never an approval. The shape is the reviewer agent's own response format, not an option the loop sets on the call.
  Validation reports `loop_reviewer_missing`, `loop_reviewer_self`, `loop_reviewer_version_invalid` and
  `loop_reviewer_not_found`, and warns with `loop_reviewer_verdict_unknown` when the reviewer has no JSON schema with a
  boolean `approved` and a string `feedback`. The console's Loop panel lists the agents and takes the version.
  `GET /api/loop-criteria` lists the kind. See [Another agent as the reviewer](https://tracon.dev/concepts/agent-loops/#another-agent-as-the-reviewer).

- **The `LoopIterationCompleted` event says who decided.** Its payload has a new `criteria` list: every criterion
  evaluated in that iteration, in order, with its `kind` and `decision` (`stop`, `continue` or `failed`). An `aiJudge`
  entry names the `judge` (`provider` and `model` of the call, the fallback model when the judge's own model failed over),
  and an `agentReview` entry names the `reviewer` (`agentName`, `agentVersion` and the `runId` of its child run). The event
  text names the reviewer too. The judge's reasoning, the reviewer's answer, the draft and the feedback are not written.
  The `loop.iteration-completed` frame of the native stream carries the same data. A reader that ignores a field it does
  not know needs no change.

- **The run stream of an agent with a loop says where each iteration ends.** `POST /api/agents/{name}/run` already
  streamed every iteration, but nothing in the `update` frames marked the border, so a client that read the stream
  could take the first draft for the answer. After each iteration the loop evaluated, the stream now sends a
  `loop.iteration-completed` frame, between the last `update` of that iteration and the first of the next. Its data is
  the recorded `LoopIterationCompleted` event, byte for byte what `GET /api/runs/{id}/events` serves. The answer is the
  iteration the last frame closes when it has `continued: false`; when it has `ceilingReached: true`, the answer is the
  iteration after it, because the turn at the ceiling is not evaluated. The `update` after a frame with `continued: true`
  is the loop's feedback to the model (`role` `user`), not the model's text. The event's `payload` is `null` when
  `RecordToolPayloads` is off. An agent without a loop, an event the store could not record and a sub-agent's loop send
  no frame. Recorded event timestamps now have whole microseconds, so the frame and `/events` agree on every store. The console playground draws a divider at each frame. A client that
  ignores a frame name it does not know needs no change. See [Streaming](https://tracon.dev/http-api/#streaming).

### Changed

- **`AgentDefinition.CallableAgentNames` is now `CallableAgents`, a list of `CallableAgentReference` (breaking).** Rename the
  initializer; a name converts to a reference, so `CallableAgentNames = ["support"]` becomes `CallableAgents = ["support"]`.
  `AgentDefinitionRequest.CallableAgentNames` is `CallableAgents` too, and over HTTP the field is `callableAgents`, a list of
  `{ "name": ..., "version": ... }` objects. A request body that still carries `callableAgentNames` is refused with `400`
  and names the new field, so it cannot drop the callable agents in silence. The validation path of a tool name that another
  tool already has moved from `callableAgentNames[i]` to `callableAgents[i].name`. `AgentDescriptor.CallableAgentNames` (the
  catalog's list of names) is unchanged. **Upgrade note:** no migration. A stored definition that holds the old key reads back
  as entries with no version, and takes the new shape the next time it is saved; a custom `IAgentDefinitionStore` must keep
  the version of each entry (`AgentDefinitionStoreContract` now checks it).

- **`IAgentDefinitionStore` never gives a version number twice for one name.** `SaveAsync` returns one more than the highest
  version the name ever had, including the versions of a definition that was deleted; `DeleteAsync` still removes the
  definition and every one of its versions and keeps only the number. A custom `IAgentDefinitionStore` must keep that number
  too: `AgentDefinitionStoreContract` has eight more cases that a store which restarts at 1 now fails:
  `AgentDefinitionStoreContract.SaveAsync_after_DeleteAsync_continues_the_numbering`,
  `AgentDefinitionStoreContract.The_numbering_survives_every_delete_not_only_the_first`,
  `AgentDefinitionStoreContract.DeleteAsync_of_a_name_that_never_existed_does_not_start_a_numbering`,
  `AgentDefinitionStoreContract.RollbackAsync_after_a_recreate_continues_the_numbering`,
  `AgentDefinitionStoreContract.RollbackAsync_for_a_deleted_agent_throws_and_keeps_the_numbering`,
  `AgentDefinitionStoreContract.One_tenants_delete_does_not_move_another_tenants_numbering`,
  `AgentDefinitionStoreContract.Concurrent_first_saves_of_a_new_name_get_distinct_versions` and
  `AgentDefinitionStoreContract.Concurrent_saves_of_one_name_get_distinct_versions_across_a_delete`. The PostgreSQL, SQL Server and SQLite
  migrations add the `agent_definition_version_counters` table (`0065`, `0053` and `0052`), one row of name and number per
  agent and no agent content, and start each existing agent's counter at the version it holds today. **Upgrade note:** an
  agent that was deleted and created again before the upgrade cannot be recovered; its earlier numbers were never kept, so its
  counter starts at the highest number it holds now. During a rolling upgrade an older process may still save an agent without
  touching the counter: the next number is one more than the larger of the counter and the agent's own version, so such a
  save never collides with the history it wrote.

- **A configuration value that cannot be read stops the host at startup.** A key that held text its type could not read
  (`Tracon:Tools:DefaultMaxOutputBytes = "10MB"`, `Tracon:RunRecording:RecordToolPayloads = "nope"`,
  `Tracon:RateLimit:Enabled = "yes"`) was skipped and the shipped default stayed, with no message. 25 of those defaults are
  the loose side, so a typo left a limit open or a protection off. Now every number, flag, time span and enum name in the
  `Tracon:*` sections and in the package sections (`Mcp`, `Voice`, `Voice:Live`, `Voice:Conversation`, the providers, the
  SQL stores) must be readable, and so must the numbers of a model catalog entry and of a price. The host refuses to start
  and the message names the full key and quotes the text: `Tracon:Tools:DefaultMaxOutputBytes is '10MB', which is not a
  32-bit whole number.` Every unreadable key of the same options type is listed in one message. **Empty text, or only white
  space, is still "not given"** and keeps the default. Code that assigns the option after binding still wins, so a typo you
  have overridden in a `Configure` callback does not stop the host. **Upgrade check:** start the application once; the
  keys it names are the ones that were ignored until now.
- **A list key that holds one value is refused.** `Tracon:Skills:Scripts:EnvironmentAllowList=PATH` was ignored and the
  default list stayed. The message now says to write `…:EnvironmentAllowList:0`. A JSON `[]` and a key with no text keep
  the default list, as before; to empty a list, clear it in code. This covers every list key (`Lanes`,
  `HttpSchedulableHandlerKeys`, `DeniedTerms`, `AgentNames`, `AllowedMediaTypes`, `ThresholdPercents`, `RetryDelays`,
  `Columns`).
- **An entry of a list or a map that cannot be read is left out and named by its position or name** (`Quotas:ThresholdPercents:1`,
  `Scheduling:MaxConcurrentJobsPerLane:media`). It used to be bound as `0` (or as an undefined value) so that the options
  validator would complain about the stand-in; the message now quotes what you wrote.
- **A decimal no longer takes a thousands separator.** `Tracon:Pricing:…:Input = "1,5"` was read as fifteen. It is now an
  unreadable value; write `1.5`.
- **`Tracon:Voice:Live:DelegationMode` is refused by the same rule** instead of throwing while the options are bound:
  the host stops at startup with an `OptionsValidationException` that names the key and the one mode, `Client`.
- **An address key that is not an absolute address is refused by the same rule.** `Tracon:Voice:Endpoint`,
  `Tracon:Providers:OpenAI:Live:Endpoint` and `Tracon:Mcp:OAuthCallbackBaseUri` ignored text such as
  `gateway.example.com/v1` and kept the default, so speech and live sessions went to the provider's public address. The
  host now stops and names the key: `… is 'gateway.example.com/v1', which is not an absolute address such as
  https://example.com/.`
- **A map key that holds one value is refused.** `Tracon:Scheduling:MaxConcurrentJobsPerLane=5`,
  `…:MaxDurationByHandlerKey=00:10:00` and `…:LaneByHandlerKey=media` name no lane or handler and were ignored. The
  message now says to write `…:MaxConcurrentJobsPerLane:<name>`.

- **The knowledge search and the on-demand conversation memory search run through the tool chain.** `search_knowledge`
  (`MemorySettings.EnableVectorSearch`) and `search_conversation_memory` (`ConversationMemorySearch.OnDemand`) were added
  to a run as bare functions, so your `IToolAuthorizationHandler`, your `IToolArgumentsValidator`, the tool timeout and
  output limit, and the tree budget never saw them, and the refusal of a tenant's egress policy reached the model as "Error:
  Function failed." Now both pass the chain a tool registered in code passes. **An authorization handler that denies
  `ToolEffect.External` calls now also closes both searches:** it is asked with the tool name and `Effect = External`,
  because the text of the query leaves the process, and the model reads your reason as the result. A validator that
  rejects a tool it does not know rejects them too. Neither tool is in `IToolRegistry`, so `GET /api/tools` does not list
  them; write their names in your policy as fixed text. A spent budget stops the search before the query is embedded; the
  whole call, the embedding included, ends at `Tracon:Tools:DefaultTimeout` (30 seconds by default); and a hit reaches the model as text, trimmed at
  `Tracon:Tools:DefaultMaxOutputBytes` like any tool result. The call line of `search_knowledge` in
  `GET /api/runs/{id}/tools` now has a `usage`: unit `tokens`, the input token count of the embedded query as the provider
  reported it, and no `cost`, so it adds to no budget, quota or webhook total; the run's `nonTokenCost` counts it under
  `unsummedItemCount`. An embedding has no price in Tracon yet. See
  [Embedding Tracon](https://tracon.dev/guides/embedding/#which-tools-reach-the-tool-authorization-handler).
- **A tool call does not start once the call tree's budget is spent.** The budget (`Tracon:AgentGraph:MaxTotalTokens`,
  `MaxTotalCost`, `MaxDuration`) already refused the next model call, a new agent step and a workflow function node. A tool
  call was the one start it did not read, so when one model turn asked for two paid tools and the first passed the ceiling,
  the second still ran: its money and its side effect were gone, and the model call that would have read its result was
  refused. Now the second tool does not run. Its result is the limit, the setting to raise and "The tool call did not
  start."; a streaming run (the HTTP run is one) records the call as failed; and the run ends at its next model call as
  before (`Failed`, `run_budget_exceeded`). All three limits stop a tool call, `MaxTotalTokens` included, since a model reads its
  result; a function node is still stopped by cost and time only. The check covers tools registered in code, session
  workspace tools, MCP tools, the knowledge and conversation memory searches and skill scripts, and it runs before
  your `IToolAuthorizationHandler`. A tool that has started
  is never stopped, so the call that crosses the ceiling is the last one that starts; with
  `ToolLoop.AllowConcurrentToolCalls` on, the tools of one turn start together and all of them start. A hosted tool runs
  inside the model call and is not checked. A host that sets no ceiling still has the default `MaxTotalTokens` of 200,000:
  a tool that a turn asks for after the tree has passed it no longer runs. See
  [Bound multi-agent trees](https://tracon.dev/guides/reliability/#a-spent-budget-stops-a-tool-call-from-starting).
- **`agentReview` is now a built-in loop criterion kind, so a criterion registered in code under that name is refused.**
  `AddLoopEvaluator("agentReview", ...)` (in any casing) throws `TraconException` at startup, the way the other four
  built-in names do. A definition that named such a kind now means the built-in one; rename your criterion
  before you update.
- **A workflow run that waits for a concurrency slot is `Queued`, not `Running`.** The run's record still opens before
  the wait, but it reads `Queued` while the run waits for a slot of `MaxConcurrentRuns` or of
  `MaxConcurrentRunsPerTenant`, and `Running` once it has them. A run that finds a slot free opens `Running` as before.
  `GET /api/runs`, the run's detail and the console show it (the `queued` badge was already there). A dashboard that
  counted `Running` rows as "using a slot" now counts only the runs that have one. `POST /api/runs/{id}/cancel` reaches a
  waiting run (`202`, closed `Canceled`); until now it sent every `Queued` run to the job queue.
- **A `Queued` run row can be closed by run reconciliation.** `IRunStore.TouchHeartbeatAsync` now marks `Queued` rows as
  well as `Running` ones, and `IRunStore.ClaimOrphanedRunsAsync` closes a `Queued` row whose heartbeat is older than the
  threshold as `Failed` (`orphaned`). A process writes a heartbeat for the runs it executes, and for a workflow run that waits
  in it for a slot, so a `Queued` row with a heartbeat is a run whose process is gone. A `Queued` row that never sent
  one is still the job queue's and is never closed by reconciliation. **An `IRunStore` you implement must do the same:**
  the shared contract tests (`RunStoreContract`) have three new cases,
  `RunStoreContract.ClaimOrphanedRunsAsync_closes_a_Queued_row_whose_heartbeat_is_stale`,
  `RunStoreContract.ClaimOrphanedRunsAsync_does_not_touch_a_Queued_row_with_a_fresh_heartbeat` and
  `RunStoreContract.A_run_promoted_from_Queued_to_Running_keeps_the_heartbeat_it_sent_while_it_waited`, and
  `ClaimOrphanedRunsAsync_never_touches_a_Queued_row` is now
  `RunStoreContract.ClaimOrphanedRunsAsync_never_touches_a_Queued_row_that_has_no_heartbeat`.
- **Breaking for implementers (preview):** `IJobStore.LeaseAsync(owner, leaseDuration, lanes, cancellationToken)` is now
  `IJobStore.LeaseAsync(JobLeaseRequest request, cancellationToken)`. `JobLeaseRequest` carries `Owner`, `LeaseDuration`,
  `Lanes` and the new `TenantCap` (`JobTenantCap`: the handler keys and `MaxLeasedPerTenant`); a new option is a new
  property, not a new parameter. An `IJobStore` you implement takes the request and, when `TenantCap` is set, skips a ready
  job of a handler key in the cap while its tenant holds that many live leases on those keys (an expired lease does not
  count). A caller reads `request.Lanes` where it read `lanes`. `JobStoreContract` has eleven new cases for the cap:
  `JobStoreContract.Lease_without_a_tenant_cap_gives_one_tenant_the_whole_queue_in_age_order`,
  `JobStoreContract.Lease_with_a_tenant_cap_leases_up_to_the_cap_for_one_tenant`,
  `JobStoreContract.Lease_with_a_tenant_cap_skips_a_tenant_at_the_cap_and_leases_the_oldest_job_of_another`,
  `JobStoreContract.Lease_with_a_tenant_cap_counts_a_running_job`,
  `JobStoreContract.Lease_with_a_tenant_cap_counts_both_workflow_handler_keys_together`,
  `JobStoreContract.Lease_with_a_tenant_cap_does_not_count_a_job_of_another_handler_key`,
  `JobStoreContract.Lease_with_a_tenant_cap_does_not_count_a_lease_that_has_expired`,
  `JobStoreContract.Lease_with_a_tenant_cap_does_not_count_the_leases_of_another_tenant`,
  `JobStoreContract.Lease_with_a_tenant_cap_still_honors_the_lane_filter`,
  `JobStoreContract.Lease_with_a_tenant_cap_still_leases_a_job_of_another_handler_key_of_a_tenant_at_the_cap` and
  `JobStoreContract.Lease_with_a_tenant_cap_that_names_no_handler_key_or_no_room_is_refused`.

- **`tracon.tenant.id` is no longer on metrics by default.** The metrics `tracon.runs`, `tracon.run.cost`,
  `tracon.judge.cost`, `tracon.judge.score`, `tracon.model.cache`, `tracon.audit.write_failures`,
  `tracon.run.recording_failures` and `tracon.job.executions` carried the tenant on every series, which multiplies each
  series by the number of tenants. They now carry it only when `Tracon:Observability:IncludeTenantTag`
  (`TraconObservabilityOptions.IncludeTenantTag`) is `true`; it is `false` by default. Spans and the quota gauges
  (`tracon.quota.usage`, `tracon.quota.limit`) carry `tracon.tenant.id` as before. **A dashboard or an alert rule that
  filters or groups one of the eight metrics by `tracon.tenant.id` shows no series until you set the key.** A value that
  is not `true` or `false` stops the application at startup. See [the tenant tag on
  metrics](https://tracon.dev/guides/observability/#the-tenant-tag-on-metrics).
- **A workflow run that continues an earlier run no longer starts with a budget of zero.** A person's answer to a
  request, an operator's resume (`POST /api/workflows/runs/{runId}/resume`) and a recovery after an interruption each
  start a new run row, and each used to build a new call-tree budget: a workflow with an approval loop got the whole
  `Tracon:AgentGraph` ceiling again with every answer, and a run that failed for its budget was resumed into the node
  that had been refused. The ceiling is now the logical run's. The new run starts from what the runs before it spent
  (tokens, cost and child runs), and the time limit counts the time the chain's runs were **executing**, not the time
  the workflow waited for a person. A workflow that stayed under its ceiling only because every answer got a new one now
  fails at the node that crosses it, with `run_budget_exceeded`: raise `MaxTotalCost`, `MaxTotalTokens`, `MaxTotalRuns` or
  `MaxDuration` to the size of the whole review, not of one round. A chain that cannot be read (the run store does not
  answer, or it is longer than 128 runs) ends the run `Failed` before its first node. A run that an interruption closed
  holds what its function nodes reported only in its items, and Tracon reads them from there. A nested sub-agent call is
  spent but not counted as a started run. See
  [the ceiling of a workflow](https://tracon.dev/guides/reliability/#the-ceiling-of-a-workflow-is-the-logical-run).
- **An operator's resume of a workflow run records the run it resumes in `continuedFromRunId`.** Until now only a
  recovery wrote the link, so the resume run looked unrelated to its source and `GET /api/runs?continuedFromRunId=`
  did not list it. A run that answers a person's request still does not carry it; the answer names the run that waited
  in its own history. A continuation that a recovery opened keeps the link the recovery wrote. The resume run joins the
  chain the recovery and the response gate read, so a repeated answer follows it, and a resume of a run whose queued job
  may still recover it is recovered with that job: resume a run only after its job has ended.
- **A workflow function node or an agent step is refused once the tenant's cost quota is spent.** The quota was read
  at the door only (`429`), so a workflow that waited for a person, or ran for hours, passed a quota that was spent in its
  first minutes. Before a function node or an agent step starts, the tree asks the tenant's quota: the **cost** limit
  stops a function node, and the **token** and **cost** limits stop an agent step or one agent's call to another. The run
  ends `Failed` with the new error type `tenant_quota_exceeded` (`TraconTenantQuotaExceededException`, class
  `QuotaExceeded`); when one agent calls another, the refusal comes back to the model as a tool result, as a spent call-tree
  budget does. Only a start is refused, and the check counts what the run has spent that its counter has not seen yet, so
  the nodes it already finished count. The run limit stays at the door. A node registered with
  `options.StartsWhenBudgetIsSpent = true` is exempt from the quota as it is from the budget, and a refusal is never retried
  by a node's retry policy. The check reads the tenant's rules (one read; two when the tenant has a rule) each time a node
  or step starts, and follows `Quotas:AllowOnStoreFailure` when the store cannot be read. With `Quotas:Enabled = false`
  nothing is read. Quotas are on by default, so a model call is priced in every installation that has not turned them off:
  `AgentRunBudget.ConsumedCost` now holds the cost of the model calls even when `AgentGraph.MaxTotalCost` is not set.
  The price lookup costs about 1 microsecond per model call (24 models in the catalog). See
  [A quota also stops work that has not started](https://tracon.dev/concepts/governance/#a-quota-also-stops-work-that-has-not-started).
- **A data subject erasure deletes the copies of a session outside the SQL rows before it opens its
  transaction.** The copies are the records of conversation memory in your vector store and the files of a session
  workspace. They used to go after the rows were deleted and before the commit. The files live in the same
  database, and SQLite lets one connection write at a time: a delete on a second connection, while the erasure
  held its writes, waited for the busy timeout and failed. A copy that cannot be deleted still fails the call with
  every row in place, and repeating the call finishes the work. If a later step fails after the copies are gone, the
  repeat call deletes the rest and its audit entry counts only what was left. The `sessions` retention target now always reads the
  expired batch and deletes the files of each session before the rows (an installation with no workspace deletes
  nothing extra, and the delete is answered from the new index).
- **Model Context Protocol SDK `2.3.0`** (`ModelContextProtocol.Core`, `.AspNetCore`, `.Extensions.Tasks`).
  No public member was removed. A published agent's `tools/call` from a client on the `2026-07-28`
  revision now gets its response headers with the result: a proxy with a time-to-first-byte limit
  cuts a long call. Use `EnableTasks` for long calls, or raise that limit.
- **An A2A message is refused before the model is called when session ownership is strict and the
  caller has no identity to own the conversation.** With `Tracon:SessionOwnership:Enabled` and
  `RequireAuthenticatedOwner` on, a conversation needs an owner. A2A wrote no session until now, so the
  rule never reached it. The caller receives a JSON-RPC internal error (`-32603`) and the cause is in
  the server log at `Error` level. A message that resumes a conversation another user owns is refused the
  same way, which matters when one API key speaks for several users. Bind `IRunAttributionContext` to the
  identity pipeline, or turn `RequireAuthenticatedOwner` off, before you upgrade an installation that
  publishes an agent over A2A.

- **`EvalCase.ExpectedTools` and `EvalCaseDraft.ExpectedTools` are replaced by `ExpectedToolCalls`.**
  This breaks source and the JSON of a case. The old field held tool names and no check read it, so a
  case that filled it asserted nothing; a name-only entry of the new field is checked. `PUT
  /api/evals/{name}/cases` answers `400` (`Removed field`) to a body that still carries
  `expectedTools` and names `expectedToolCalls`; the `expectedTools` of the case list is gone. A case
  stored by an earlier build keeps its names: they read back as entries without arguments, the old
  column stays in the table and is never written, and the next save of the case writes the new
  column. A custom check can no longer be registered under the name `toolCallArgsMatch`; it is a
  built-in kind now.

- **A call of a registered hosted tool is a pair of tool events, not a `tracon.content` event.**
  The calls of a tool added with `AddHostedTool` are `ToolInvoking` and `ToolInvoked` events under
  the registered name, with the provider's call identifier and no payload, and a tool invocation
  record that carries the call's measurement (unit `calls`, quantity `1`). A hosted call that no
  registered tool owns, such as the harness's web search, stays a `tracon.content` event as before. A
  streamed call that the provider shows in several pieces is written once. A replay that plays
  tools back (`ReplayTools`) or runs none (`NoTools`) removes a hosted tool, so it does not search
  and bill again.
- **`ModelBinding.AllowConcurrentToolCalls` moved to `ModelBinding.ToolLoop.AllowConcurrentToolCalls`.**
  This breaks source and the JSON of a definition. A definition stored by an earlier build is read
  with the old key moved, so no migration runs and the setting is kept; the next save writes the
  new place only, and so does a rollback. `POST /api/agents`, `PUT /api/agents/{name}` and
  `POST /api/agents/validate` refuse the old key with `400` (`Removed field`) and name the new
  path. A fallback link now takes the whole `ToolLoop` of the primary model.
- **An agent extension and the options of one run can no longer set `Seed`, `TopK`, `StopSequences`,
  `FrequencyPenalty`, `PresencePenalty`, `ToolMode` or `AllowMultipleToolCalls`.** The definition
  owns them now; an extension that changes one fails the compilation and names the option, and
  `ChatClientAgentRunOptions` that sets one throws `ArgumentException`. One exception: a run may
  set `AllowMultipleToolCalls` to `false`, which a handoff step does to hand off to one agent.
- **`/v1/chat/completions` refuses a model setting the agent owns with `400`.** `temperature`,
  `top_p`, `max_tokens`, `max_completion_tokens`, `frequency_penalty`, `presence_penalty`,
  `seed`, `stop`, `logit_bias`, `reasoning_effort`, `response_format`, `tools`, `tool_choice`,
  `functions`, `function_call`, `n`, `logprobs`, `top_logprobs`, `modalities`, `audio`, and
  `web_search_options` were read by nothing: a client that asked for JSON, three choices, or its
  own tool got none of them and no error. A value that asks for the default passes. `/v1/responses`
  already refused its own setting fields. `POST /v1/conversations` refuses initial `items`, which
  it used to drop.
- **Agents inside run recording receive a plain `AgentRunOptions`.** An `IAgentDecorator` with an
  `Order` above 0 no longer sees `TraconRunOptions`; read the run through `TraconRunContext`.
  Microsoft Agent Framework's function-invocation middleware (`AIAgentBuilder.Use` with a
  `FunctionInvocationContext` callback) rejects any other options type, so it threw
  `NotSupportedException` on every run started by a Tracon endpoint. It now runs.
- **`/v1/chat/completions` refuses tool-call history and unknown roles with `400`.** A `tool` or
  `function` message, an assistant message with `tool_calls` or `function_call`, and a role other
  than `system`, `developer`, `user` or `assistant` used to pass: the assistant turn was dropped,
  the tool result went on as plain text without its call id, and an unknown role became `user`.
  Tracon runs the agent's tools on the server, and `/v1/responses` refuses `function_call` items
  the same way. A content part Tracon cannot hand to the model is refused by name, too.
- `AddSpeechSynthesizer(name, null)` and `AddSpeechTranscriber(name, null)` with a literal `null`
  no longer compile: the call is ambiguous between the factory and the binding overloads. Cast the
  `null`, or pass the factory.
- A harness agent that names skills and also calls other agents lists the skill tools after the
  background-agent tools, and puts the skill section of its instructions after the
  background-agents section. They were in the other order. A plain agent, and a harness agent
  that uses only one of the two, does not change.

### Fixed

- **A run's events and its end are stamped with the `TimeProvider` its start came from.** A run's start came from the
  registered `TimeProvider` and its end and events from the system clock. With your own `TimeProvider` registered (a test
  clock, for example) a run seemed to last from the fake start to today, and the time a workflow continuation inherited
  from the run it continues was that gap. With the default clock nothing changes.
- **A version number of a stored agent could name another content after the agent was deleted and created again.** The
  numbering restarted at 1, so a pin to version 3 (a workflow step's `agentVersion`, a loop reviewer, an experiment arm) or
  a tool approval that waited on version 2 reached the new agent's third or second save a few edits later, and ran its
  text instead of failing. A run on an approval, for example, was resumed with the new agent's instructions and completed.
  The numbering now continues, so the old number names no version and the run stops before any step with `pins agent 'x' to
  version N, but the agent has no version N` (a workflow) or fails (an approval resume). Version numbers a run recorded
  before the delete are not reachable any more, as they were not before. Needs the migration of the **Changed** entry above.

- **A data subject erasure (`DELETE /api/data-subjects/{id}?dryRun=false`) did not return on SQLite.** The audit
  entry is written before the erasure commits, from inside its transaction. On SQLite that transaction holds the
  database's single write lock, so the audit write from a second connection waited until its command timed out,
  and the audit log retried the wait up to 50 times. On SQLite the audit entry is now written on the erasure's own
  transaction, and the two commit or roll back together. PostgreSQL and SQL Server are not changed. An `IAuditLog`
  you register in place of Tracon's own still writes on its own connection.

- **OpenAI and Azure OpenAI never received the response schema as written, and nothing showed it.** The Microsoft.Extensions.AI
  client rewrites the schema on every request, strict or not: it closes every object, lists every property in `required`
  (an optional property becomes required and its type does not gain `null`), and moves 22 keywords (`maxLength`, `pattern`,
  `minimum`, `minItems` and others) out of the schema into the property's `description`. An optional `nickname` the model did
  not know came back as `""`. The behavior is not changed; the validation report now shows it (see above).

- **The A2A and MCP exposure check refuses an agent whose skill tools ask for approval.** The check read only
  the tool registry, and the skill tools are not in it, so an agent with skills was exposed and its first
  `load_skill` call closed the run `Failed` with `approval_unanswerable` (`-32603` over A2A). The host now
  refuses the agent when it starts, names the agent and the way out (`Skills.DisableReadApproval`, or remove
  the skills), and opens it when the definition turns the read approval off. A host that exposed such an
  agent and relied on every call failing must set `Skills.DisableReadApproval` on the definition, or take the
  agent off the allow list. The check reads the catalog once, when the host starts: an agent saved later is not
  checked, and a model that calls `run_skill_script` still ends the run at the call unless a standing approval
  rule covers it.

- **A tool that Microsoft Agent Framework already wrapped for approval reports that it needs approval.**
  `AddTool(new ApprovalRequiredAIFunction(fn))` — the default shape of `DockerShellExecutor.AsAIFunction()` —
  asked for approval at run time, but `/api/tools` said `requiresApproval: false`. The A2A and MCP exposure
  check read that flag, so such an agent was exposed and every call failed with `-32603`. The startup check
  now refuses it, and replay sees the approval.
- **The .NET client reads a nullable enum property.** `ToolDescriptor.HostedKind`, `RunComparisonSide.ErrorClass`,
  `RunError.Class`, `WorkflowDescriptor.Kind`, `EvalCase.SourceKind` and `VoiceSession.EndReason` were generated as an
  empty class named after the property in place of the enum, so the client threw `JsonException` when the host sent a
  value (`The JSON value could not be converted to ...ErrorClass`). They are the enum types now. A property the host
  always sends (`WorkflowDefinition.Kind`, `WorkflowSaveRequest.Kind`, `RunErrorStatistics.Class`) is no longer
  nullable in the client. The TypeScript client was not affected.
- **A stored definition written before a list member existed no longer breaks the catalog.**
  The SQL payload read `mcpResourceUris`, `parameters`, and the new `extensionNames` as
  `null` when a row had no such key, and the catalog listing failed with
  `ArgumentNullException` for every agent. The three lists now read as empty.
- A harness agent completes the turn that answers a pending approval. The approved (or rejected)
  tool ran, and then the next model call failed with `InvalidOperationException`: the harness
  reloads the session history on every model call, and the history still held the approval
  request while the response had been consumed. A plain agent was not affected.
- `UseOpenAIImages` and `UseAzureOpenAIImages` publish with Native AOT. The image generator now
  runs on the shared client's pipeline instead of `ImageClient`, whose members name a
  `System.ClientModel` type that version 1.16 renamed; `ilc` stopped with "Failed to load type".
- `/v1/chat/completions` hands image, audio and file parts to the model. It kept only the `text`
  parts, so the model answered as if the user had sent no image, and a message with only an image
  answered `400` "'messages' cannot be empty." Embedded data passes the attachment type check and
  is stored as an attachment, as on `/v1/responses`.
- An image's `detail` and a file's name now reach the model on `/v1/responses` and on
  `POST /api/agents/{name}/run` attachments. The attachment reference dropped both.

## [1.0.0-preview.5] - 2026-10-27

The public API gets smaller before it freezes, and every dependency moves to its
newest line. Twelve interfaces, 23 types that only they used, 81 HTTP request and
response types and `TraconAgentSessionStore` leave the public surface; five service
types lose their public constructors; `AuthorizationConfigurationKey` is removed from
the MCP server types, and a migration moves the stored data. The runtime moves to
Microsoft Agent Framework `1.25.0` and Microsoft.Extensions.AI `10.11.0`.
`Tracon.Azure` calls the Azure OpenAI v1 API, Anthropic `ReasoningEffort` becomes
adaptive thinking, and a configuration value Tracon cannot read now stops startup. The
release adds one migration to each SQL provider and breaks source in several places:
read Upgrading from 1.0.0-preview.4 first.

The release was cut on 2026-10-17. Its release run failed on that day and was run again on
2026-10-27, so the packages reached NuGet the same day as 1.0.0-preview.6. The content is the
2026-10-17 cut; the date above is the day it was published.

### Upgrading from 1.0.0-preview.4

- **Migrations.** PostgreSQL `0062`, SQL Server `0050` and SQLite `0049`
  (`remove_authorization_configuration_key`). With `AutoApplyMigrations` (the default) they run at
  startup. Each one moves the stored `authorization_configuration_key` of an MCP server into its
  `header_configuration_keys` map as the `Authorization` entry, then drops the column. A row with
  OAuth on, or whose map already names `Authorization` in any letter case, keeps its map: the
  connection never read the old key there. An empty key moves nothing. Only the key **name** moves;
  no secret value is stored or touched.
- **The column is dropped in the same migration, so there is no way back.** A build from before the
  migration cannot read the table. Back up the database before the first start on this version.
- Every MCP connection reconnects once after the upgrade (its definition fingerprint changed).
- **Public types changed or left the surface.** Each entry below (Changed, Removed) says what to do:
  - `McpServerDefinition.AuthorizationConfigurationKey` and
    `McpServerRequest.AuthorizationConfigurationKey` are removed; declare the key name as
    `HeaderConfigurationKeys["Authorization"]`. `PUT /api/mcp-servers/{name}` answers `400` to a body
    that still carries `authorizationConfigurationKey`.
  - Twelve interfaces, 23 types, 81 HTTP request and response types and `TraconAgentSessionStore`
    are `internal`. A host that named one declares its own type, or resolves a service from DI.
  - `IRunStore.UpdateRunCostAsync` has no default for `tenantId`; pass the run's tenant.
  - `SingleTenantContext`, `HttpTenantContext`, `TimeoutAIFunction`, `CompiledAgentCache` and
    `DefaultRunAttributionContext` have no public constructor; resolve them from DI.
  - `OpenAILiveOptions.BackendModel`, `LiveVoiceSessionOptions.BackendModel`,
    `QuotaUsageQuery.AsOf` and `LiveVoiceDelegationMode.Responses` are gone.
  - `Tracon.Client`: `IMcpToolRefresher` and the `body` parameter of `TraconRefreshMcpToolsAsync`
    are gone.
  - `JobStoreContract` gains a test; a third-party `IJobStore` that keeps a time limit in a 32-bit
    millisecond column fails it.
- **Behavior changes most likely to reach an upgrade**, each described in its entry below: a
  `Tracon:Voice:Live:DelegationMode` or `Tracon:UtilityModel` value Tracon cannot read stops startup;
  `Tracon.Azure` uses the Azure OpenAI v1 API and refuses an Entra token over plain HTTP; Anthropic
  `ReasoningEffort` is adaptive thinking; `Tracon.Anthropic` and `Tracon.Google` no longer promise
  Native AOT compatibility.
- A project that pins Agent Framework hosting packages next to Tracon moves them to the versions in
  the dependencies entry (Changed), or restore fails with `NU1608` or `NU1107`.
- Pin every Tracon package to the same exact version. The pre-release Microsoft Agent Framework
  hosting packages are pinned at `1.25.0-preview.261014.1`, `Microsoft.Agents.AI.Hosting.OpenAI` at
  `1.25.0-alpha.261014.1` and `A2A.AspNetCore` at `1.0.0-preview3`.

### Changed

- **`Tracon.Azure` calls the Azure OpenAI v1 API.** Requests go to `{endpoint}/openai/v1/` through
  the plain `OpenAI` client, with the deployment name in the request's `model` field and no
  `api-version` query string; `Azure.AI.OpenAI` is no longer a dependency (its stable line stopped
  at 2.1.0 in December 2024). The resource must support the v1 API. `UseAzureOpenAI`,
  `AzureOpenAIProviderOptions` and the registered provider name do not change; an address that
  already ends in `/openai/v1` is used as it is. An API key is sent as `Authorization: Bearer`. An
  Entra credential now goes only over HTTPS: a `CredentialFactory` with a plain `http://` address is
  refused at the first call instead of sending the token. The health check calls
  `GET /openai/v1/models`, sends the key as `Authorization: Bearer` like the chat call (it sent an
  `api-key` header), and reports unhealthy instead of sending an Entra token over plain HTTP.
  Image generation uses the same v1 endpoint (`/openai/v1/images/generations`). The Azure-only request fields (On Your Data) never worked with the OpenAI
  version in use and have no counterpart on the plain client; `SupportedSettings` stays empty.
- **`ModelBinding.ReasoningEffort` becomes adaptive thinking on Anthropic.** The request now carries
  `thinking: {"type":"adaptive"}` and `output_config.effort` (`low`, `medium`, `high`, `xhigh`). The
  budget form Tracon sent before (`thinking.type = enabled` with `budget_tokens`) is rejected with
  `400` by every current Claude model; the adaptive form is accepted by all of them (measured on the
  Claude 5 family). A model that predates adaptive thinking, `claude-haiku-4-5`, is the reverse: set
  `anthropic.thinking.mode = enabled` and `anthropic.thinking.budgetTokens` for it. A binding that
  names no `ReasoningEffort` sends the same request as before.
- **`Tracon.Anthropic` and `Tracon.Google` no longer promise Native AOT compatibility.** The promise
  is now a measured result: a Native AOT app that calls the provider through its real request and
  response path must publish with no trim or AOT warning and run. `Tracon.OpenAI`, `Tracon.Azure`
  and `Tracon.Voice` pass. The Anthropic SDK's chat adapter fails on the first request under
  Native AOT, and the Gemini credential library publishes with about a hundred warnings. The
  packages' own code is unchanged and stays analyzer-clean. The release rehearsal now publishes and
  runs a provider smoke, and fails when the compatibility page promises AOT for a provider package
  the smoke does not reference.

- **`IRunStore.UpdateRunCostAsync` no longer defaults `tenantId` to `null`.** The parameter stays
  `string?`; a caller now states the tenant on purpose. `null` skipped the tenant check, so a
  caller that left the argument out silently wrote a cost onto another tenant's run. A call
  `UpdateRunCostAsync(runId, cost)` stops compiling: pass the run's tenant. A store implementation
  drops `= null` from its own signature; the call shape does not change otherwise. The shipped
  `RunStoreContract` passes the tenant explicitly.
- **Five service types keep a public type and lose the public constructor.** The container, or the
  tool pipeline, builds them, and the guides and samples never call `new` on them:
  `SingleTenantContext`, `HttpTenantContext`, `TimeoutAIFunction` (both constructors),
  `CompiledAgentCache` and `DefaultRunAttributionContext`. Resolve them from DI. Their
  registrations are factories now; `TryAdd` and `Replace` behave as before, so an `ITenantContext`
  registered before `AddTracon()` still wins. A new test pins every public constructor of a
  concrete class, so the next service type cannot reach the surface unnoticed.
- **`Tracon:Voice:Live:DelegationMode` refuses a name that is not a delegation mode.** The host
  stops at startup with a message that names the setting. A misspelled name used to fall back to
  `Client` without a word.
- **`Tracon:UtilityModel` refuses a number it cannot read.** `Temperature`, `TopP` and
  `MaxOutputTokens` that do not parse (`"abc"`, `"1.5"` for the token limit, `"0,7"`) stop the host
  at startup with a message that names the key and the text as written. Such a value used to bind
  as `0`, so a typo ran the context-compaction summarizer at temperature zero without a word. An
  empty or blank value still means "not set": the provider default applies. Code that assigns
  `TraconOptions.UtilityModel` after binding still wins.
- **`Tracon.Client` is regenerated with NSwag `14.7.1`.** Its public surface does not change. The
  client now passes the cancellation token when it reads the body of an unexpected response, so a
  cancelled call no longer waits for that body.
- **`Tracon.Testing.Contracts.Xunit` keeps asking for `xunit.v3.extensibility.core` and
  `xunit.v3.assert` `>= 3.2.2`.** The package was measured on xunit.v3 `4.0.2` with
  `Microsoft.Testing.Extensions.TrxReport` `2.5.1`; a project on either line restores without
  `NU1608`.
- **Runtime dependencies move to the newest lines.** Microsoft Agent Framework `1.25.0` (the
  hosting packages `1.25.0-preview.261014.1`, `Microsoft.Agents.AI.Hosting.OpenAI`
  `1.25.0-alpha.261014.1`, `A2A.AspNetCore` `1.0.0-preview3`, all still exact pins),
  Microsoft.Extensions.AI `10.11.0`, OpenAI `2.14.0`, the .NET platform packages `10.0.13`,
  Anthropic `12.58.0`, Google.GenAI `1.26.1`, Azure.Core `1.63.0` and Microsoft.Data.SqlClient
  `7.1.1`. A project that pins Agent Framework hosting packages next to Tracon now gets `NU1608`
  or `NU1107` at restore, as before; move it to these versions. Behavior does not change: the
  Anthropic provider still sends `ReasoningEffort` as an extended-thinking budget, although the
  SDK's own default is now adaptive thinking. `Microsoft.Bcl.AsyncInterfaces`,
  `Microsoft.Bcl.HashCode` and `Microsoft.Bcl.Memory` leave the dependency graph of `Tracon.Core`
  (and so of `Tracon` and `Tracon.Google`): the token-counting data package now ships a `net8.0`
  build.
- **The console build tools move to their newest lines; building the console needs Node.js
  22.22.2 or later on the 22 line, 24.15 or later on the 24 line, or 26 and above.** TypeScript
  `7`, Vite `8` (Rolldown), Vitest `5`, jsdom `30` and React `19.3.1`. The embedded console grows from 211.9 KB to 215.4 KB gzip (budget 250 KB), and the
  embeddable widget (`embed/embed.js`) still runs in strict mode: Vite 8 dropped the
  `"use strict"` directive and the build now asks for it. The embedded file set, the public API
  and the HTTP contract do not change. A contributor on Node.js 20 now gets an `npm ci` engine
  error that names the required version, not a wall of failing tests. The NuGet packages are not
  affected: a consumer does not build the console.
- **The compiled `dist/` of `@tracon/client` is byte for byte the same, in the same 23 files.**
  Only the development dependencies in its `package.json` move (Vitest `5`, `@types/node`
  `26.6`); a consumer installs the same code and the same runtime dependency. It still builds
  with TypeScript `5.9`, because `openapi-typescript` `7` needs the TypeScript 5 compiler API
  that TypeScript 7 does not ship.

### Removed

- **`McpServerDefinition.AuthorizationConfigurationKey` and `McpServerRequest.AuthorizationConfigurationKey`
  are gone** (`authorizationConfigurationKey` on the wire; deprecated since `1.0.0-preview.3`). The
  `Authorization` header is declared like any other credential header:
  `HeaderConfigurationKeys["Authorization"]` (`headerConfigurationKeys` on the wire). Code that sets
  or reads the member stops compiling. The same members leave the generated `Tracon.Client` types
  `McpServerDefinition` and `McpServerRequest` and the `@tracon/client` schema, and the field leaves
  both HTTP schemas. A third-party `IMcpServerStore` that persisted the field drops it and must keep
  `HeaderConfigurationKeys` (the shipped `McpServerStoreContract` gains
  `Every_field_of_a_server_survives_a_round_trip`). **`PUT /api/mcp-servers/{name}` refuses a body that
  still carries `authorizationConfigurationKey`**, with any value and in any letter case, with `400`
  (title `Removed field`) and a detail that names `headerConfigurationKeys["Authorization"]`. Without
  the rule the field would be dropped silently and the first tool call would fail with `401`. Other
  unknown fields are still ignored. The console form writes the key name into
  `headerConfigurationKeys.Authorization`; an empty input sends no map, so a stored map is kept. The
  migration (see Upgrading) moves the stored data first.
- **Twelve interfaces and the 23 types that only they used are `internal`.** They are plumbing
  between Tracon's own packages. No guide, sample or contract suite asks a consumer to implement
  one, and the shipped implementations are the only ones. `IToolRegistry`, `IVoiceHealthCheck` and
  `IWorkflowRunner` stay public: a guide names the first two, and `IWorkflowRunner` is the one
  public way to run a workflow in process. A host that registered its own implementation of one of
  these interfaces, or named one of the types, stops compiling. The types, by package:
  - `Tracon.Abstractions` (34): `IAuditActorResolver`, `IAuditDecorated`, `IMcpOAuthCoordinator`,
    `IMcpPromptClient`, `IMcpResourceClient`, `IMcpResourceContextProviderFactory`,
    `IMcpToolRefresher`, `IStatePreflightReader`, `ITraconDrainState`, `IWebhookPublisher`,
    `IWorkflowFunctionCatalog`, `McpOAuthCompleteResult`, `McpOAuthOperationStatus`,
    `McpOAuthStartResult`, `McpOperationStatus`, `McpPromptArgumentSummary`, `McpPromptContent`,
    `McpPromptListResult`, `McpPromptSummary`, `McpRefreshOutcome`, `McpResourceContent`,
    `McpResourceListResult`, `McpResourceSummary`, `StateGenerationTally`,
    `StatePreflightTarget`, `StateSample`, `WebhookApprovalSummary`, `WebhookEvalSummary`,
    `WebhookEventPayload`, `WebhookJobSummary`, `WebhookQuotaSummary`, `WebhookRunSummary`,
    `WebhookScoreSummary`, `WorkflowFunctionDescriptor`.
  - `Tracon.AspNetCore` (1): `ITraconUiProvider`.
- **`TraconAgentSessionStore` is `internal`.** Its base type, `AgentSessionStore`, has been
  `[Experimental]` since Agent Framework `1.22`, and a public type cannot freeze a base its owner
  may still change. `/v1/responses` keeps using it unless the host registers its own
  `AgentSessionStore`; that registration always wins. No guide or sample built the class. A host
  that did, to wrap it in `IsolationKeyScopedAgentSessionStore`, supplies its own store instead. A
  store the host supplies replaces the Tracon-backed one for `/v1/responses` entirely: the tenant
  filter, the session ownership check and the sessions API of Tracon do not see those
  conversations.
  The store keeps session identities as before: the `isolation` partition of a key is folded into
  the identity as `<escaped key>::<session id>`, and a partition it does not know is refused.
- **Four members that never worked or never did anything are gone.**
  `OpenAILiveOptions.BackendModel` and `LiveVoiceSessionOptions.BackendModel` were read by
  nothing. `QuotaUsageQuery.AsOf` was `[Obsolete]` since `1.0.0-preview.3` and no store applied
  it; use `PeriodStarts`. `LiveVoiceDelegationMode.Responses` made every session that chose it fail
  at the provider with a `502`; the enum keeps `Client`, the only mode. A `BackendModel` key left
  in configuration is ignored and the host starts.
- **81 HTTP request and response types are `internal`.** They were public only so that the
  OpenAPI document could carry their descriptions. A .NET client does not use them:
  `Tracon.Client` generates its own types, and the HTTP contract does not change. Paths, methods,
  schema names, `required`, property types and `$ref` are identical, and the document keeps every
  description (see Fixed for the five that changed). A host that referenced one of these types
  declares its own record for the body or uses the generated client type of the same name. The
  descriptions now come from `[Description]`, so a new HTTP type must carry it; a test fails the
  build when a schema or property loses its description. The types, by package:
  - `Tracon.Abstractions` (17): `AgentValidationReport`, `CanaryDecisionKind`,
    `CanaryEvaluation`, `ContextWindowEstimate`, `DataSubjectErasureResult`,
    `ImageGenerationOperatorRequest`, `ImageGenerationOperatorResponse`, `JudgeFailure`,
    `JudgeRunResponse`, `RetentionPreview`, `RunCostRecalculationResult`,
    `SessionBranchRequest`, `SessionBranchResult`, `SpeakRequest`, `SpeakResponse`,
    `ValidationMessage`, `ValidationSeverity`.
  - `Tracon.AspNetCore` (63): `AcceptedRunResponse`, `AgentDetailResponse`,
    `AgentRollbackRequest`, `AgentSkillRequest`, `AgentVersionDiffResponse`,
    `ApiKeyCreateRequest`, `ApprovalDecisionRequest`, `CurrentTenantResponse`, `EvalCaseInput`,
    `EvalCasePromotionRequest`, `EvalRunDetailResponse`, `EvalRunTriggerRequest`,
    `EvalSuiteSaveRequest`, `ExperimentCanaryResponse`, `ExperimentResultsResponse`,
    `ExperimentSaveRequest`, `InboundTriggerAcceptedResponse`, `InboundTriggerResponse`,
    `InboundTriggerSaveRequest`, `JobDetailResponse`, `JobScheduleSaveRequest`,
    `JobTriggerRequest`, `LiveVoiceSessionCreateRequest`, `LiveVoiceSessionCreateResponse`,
    `LiveVoiceSessionStatusResponse`, `LoopCriterionCatalogResponse`,
    `LoopCriterionKindResponse`, `LoopJudgeModelResponse`, `McpOAuthStartResponse`,
    `McpPromptArgumentsRequest`, `McpRefreshResponse`, `QuotaSaveRequest`, `QuotaUsageResponse`,
    `RetentionPolicySaveRequest`, `RetentionRunTriggerResponse`, `RunComparisonResponse`,
    `RunComparisonSide`, `RunFeedbackRequest`, `RunInputResponse`, `RunReplayResponse`,
    `SearchKnowledgeHit`, `SessionDetailResponse`, `SkillScriptGrantRequest`,
    `TenantEgressPolicyRequest`, `TenantEgressPolicyResponse`, `TenantProviderBindingRequest`,
    `TenantProviderBindingResponse`, `TenantRequest`, `ToolApprovalRuleRequest`,
    `TraconAuthenticationMeta`, `TraconMetaResponse`, `TraconRoleMeta`, `TraconStorageMeta`,
    `UploadDocumentResponse`, `WebhookSaveRequest`, `WebhookTestResponse`,
    `WorkflowFunctionResponse`, `WorkflowRespondHttpRequest`, `WorkflowResumeHttpRequest`,
    `WorkflowRollbackRequest`, `WorkflowRunHttpRequest`, `WorkflowSaveRequest`,
    `WorkflowVersionDiffResponse`.
  - `Tracon.Core` (1): `OnlineEvaluationSummary`.

- `Tracon.Client.Generated.IMcpToolRefresher` and the `body` parameter of
  `TraconApiClient.TraconRefreshMcpToolsAsync`. The class was never a request body: it was
  the server's own refresher service, published by mistake as a schema. A call that passed
  `null` or nothing as the body drops the argument; `TraconRefreshMcpToolsAsync(cancellationToken)`
  sends the same request.

### Added

- **`WorkflowRunRequest.DefinitionVersion`.** The version of a stored workflow's definition to
  run, the same rule as `WorkflowResumeRequest.DefinitionVersion`: the run compiles that version
  and records it on its row. `null` (the default) runs the current definition; a version the
  workflow does not have fails the run and never falls back; a workflow defined in code ignores
  the value. The HTTP API does not set it.
- **`JobStoreContract` checks a job time limit beyond 24.8 days.**
  `A_jobs_time_limit_beyond_an_int_of_milliseconds_survives_the_round_trip_and_the_lease` writes a
  30-day limit and reads it back from the enqueue, the read and the lease. A third-party
  `IJobStore` that keeps the limit in a 32-bit millisecond column now fails the contract.

### Fixed

- A queued workflow run that recovery starts again, because the interrupted attempt wrote no
  checkpoint, now compiles the definition version that attempt recorded. It compiled the current
  definition, so a save made while the job waited changed what ran in the same session. Batch
  items restart the same way.
- Cancelling a run at the moment it finishes no longer fails with `ObjectDisposedException`.
  `POST /api/runs/{id}/cancel` answers `409` instead of `500`, and cancelling a run tree still
  reaches every sibling. Closing a live voice session while a delegation finishes no longer
  ends the close with the same exception.
- `UseLiveVoice(options => options.DelegationMode = …)` with a value outside the enum stops the
  host at startup. It reached the provider on the first session and ended as `500`.

- Anthropic prompt caching with `anthropic.promptCaching.placement = system` keeps the cached
  instructions in the top-level `system` array under Anthropic SDK `12.58`. The SDK adapter now
  moves only the system messages in front of the first user or assistant message there; the
  provider appended the instructions block after the conversation, so it went out as a
  `role: system` entry inside `messages` and the cache breakpoint sat in the conversation. The
  block is now placed in front of the first non-system message.

- Five property descriptions in the OpenAPI document no longer carry an unresolved XML
  reference. `WorkflowSaveRequest.nodes` read `IReadOnlyList&lt;string&gt;? WorkflowSaveRequest.AgentNames`
  where the text means `AgentNames`; `DataSubjectErasureResult.dryRun`, `JobScheduleSaveRequest.lane`,
  `InboundTriggerSaveRequest.payloadPath` and `InboundTriggerResponse.payloadPath` had the same
  fault. `@tracon/client` and `Tracon.Client` carry the corrected text.

- `POST /api/mcp-servers/refresh` no longer declares a request body. The endpoint took its
  refresher service without `[FromServices]`; in a host without `Tracon.Mcp` the framework read
  the service from the body instead, so the OpenAPI document, `@tracon/client` and `Tracon.Client`
  carried a body schema (`IMcpToolRefresher`) for four preview releases. The request itself is
  unchanged. A test now fails the build when any endpoint reads a service interface from its body.

## [1.0.0-preview.4] - 2026-10-15

Workflows become a control plane for long-running pipelines that a person
reviews. A run can be queued and resumes after a restart; a waiting request has
one answer, an inbox and a time limit; every step has a time limit,
cancellation, a cost record and a budget gate; and a graph written in code gets
the same node capabilities as a saved chain, with a revision loop that is safe
on a back edge. Speech gains multi-speaker dialogue and named providers chosen
per tenant. The release changes the public API and adds seven migrations to
each SQL provider: read Upgrading from 1.0.0-preview.3 first.

### Upgrading from 1.0.0-preview.3

- **Migrations.** PostgreSQL `0055`–`0061`, SQL Server `0043`–`0049` and SQLite
  `0042`–`0048`. With `AutoApplyMigrations` (the default) they run at startup.
- **Five public types changed.** Each entry below says what to do:
  - `IRunStore` gains `RecordNonTokenUsageAsync` and `ListNonTokenUsageAsync`; a
    custom store adds both (Changed).
  - `IWorkflowDefinitionStore` gains `GetVersionAsync`, `ListVersionsAsync` and
    `RollbackAsync`; a custom store keeps the version history (Changed).
  - `IWorkflowFunctionCatalog` gains `ValidateSettings` (Changed).
  - `TraconApiClient`: three methods gain optional parameters; a call that passes
    `skip`, `take` or the cancellation token by position names the argument.
  - `ModelProviderSettingsContract.SupportedSetting` is now `virtual` and nullable;
    an existing override adds `?` to its return type.
- **One source break:** `AddWorkflowFunction<TInput, TOutput>(name, factory, null)`
  is ambiguous (`CS0121`); pass a description or use the overload that takes
  options.
- **Behavior changes most likely to reach an upgrade**, each described in its
  entry below: a configuration value Tracon cannot read stops startup; answering
  a workflow request is audited before it runs, and an audit store that cannot
  write refuses the answer with `500`; knowledge-base embedding applies the
  tenant's egress policy; every run of a tree adds its spend to the quota; a
  harness-loop agent hands only its final iteration to a workflow step, the
  OpenAI-compatible and A2A streams and voice; `functions` and `requests` are
  reserved workflow names.
- Pin every Tracon package to the same exact version. The pre-release Microsoft
  Agent Framework hosting packages stay pinned at their 1.20.0 previews.

### Known limitations

- The native agent stream (`POST /api/agents/{name}/run`) streams every
  harness-loop iteration, the loop's feedback included, with no boundary between
  iterations. A client that shows that stream as the answer shows the drafts.
  Read the run's `loop.iteration-completed` events, or use a surface that
  returns the final iteration (the non-streaming run, the OpenAI-compatible
  endpoints, a workflow step).
- In a graph written in code, an agent step's version pin is fixed when the graph
  is built, and the graph is built for every run; there is no pin per production.
  A revision that runs after a new agent version is saved uses that version.

### Security

- Answering a workflow's pending human request is now the seventh fail-closed audit
  operation. Every `POST /api/workflows/runs/{runId}/respond` that starts a run writes
  `workflow.respond` (the source run, the request id, the run the answer starts, the
  response mode and a SHA-256 of the answer — never the answer itself) before the run
  starts, queued or streamed, in every response mode. **Behavior change:** when the audit
  store cannot write the entry, the answer is refused with `500` and no run, record or job
  is created; before, an answer was never audited. `IAuditLog`'s documented set grows from
  six operations to seven. The hash tells two answers apart; it does not hide an answer
  with few possible values, such as a yes or no.

- A refused provider setting no longer repeats its value. The Anthropic choice
  settings (`anthropic.effort`, `anthropic.thinking.mode`, the prompt-caching
  placement and TTL) and thinking budget, and the Google safety thresholds and
  thinking budget, wrote the rejected value into the message, which reaches logs and
  run records; a value can be a credential pasted into the wrong field. The message
  now names the key and the accepted values only.
- The built-in ElevenLabs client refuses a tenant credential with
  `NotSupportedException` on synthesis, streaming synthesis, dialogue and
  transcription. It does not take a tenant key; a caller that passed one directly was
  served on the configured key, so the host's account paid for the tenant's speech.
  The resolver never sends one, so calls made through Tracon are not affected.

- Knowledge base embedding calls now apply the tenant's provider checks before the
  tenant's text leaves the process. A document upload, `POST /api/knowledge/{collection}/search`
  and the `search_knowledge` tool called the registered embedding generator and read
  neither the tenant's egress policy nor its own provider key. Name the provider in the
  new `TraconKnowledgeOptions.EmbeddingProvider` (`Tracon:Knowledge:EmbeddingProvider`);
  without it, the name the generator reports is used. **Behavior change:** a tenant
  with an egress policy that does not name the embedding provider, or with its own key
  for it, gets `403` on upload and search (new in the OpenAPI document and both
  generated clients) and a failed tool call. When no provider name is known, a tenant
  with a policy is refused; a tenant without one is not affected.
- A data subject export now returns protected columns as plaintext. With
  `AddContentProtection(...)` on, the export wrote the stored envelope of session
  state, run inputs and chat history, so the subject received ciphertext.
- Workflow checkpoint state is now a protected column
  (`ProtectedColumn.WorkflowCheckpointState`). It carries a workflow run's messages
  and was stored in the clear even with content protection on. New checkpoints are
  encrypted when the column is in `Columns` (the default takes every column);
  existing rows stay readable. No migration.
- Data subject export and erasure now reach four more copies of a subject's run:
  an eval case promoted from the run, the stored response of an idempotent request
  that started it, the job of a queued run (its id is the run id) and the batch item
  that started it. **Behavior change:** erasing a subject now deletes those rows, so
  an eval suite loses the cases promoted from the subject's runs; a batch job keeps
  its other items. The erasure's audit entry counts each target.
- A refused configuration key name is no longer echoed. An operator who typed a
  value, such as an API key, into a field that takes a configuration key name got
  that value back in the `400` body, and a webhook delivery wrote it to
  `webhook_deliveries.error`. The message now names the field and the allowed key
  space only. This covers every field that takes a key name: MCP server headers and
  OAuth secret, tenant provider bindings, webhook headers and signing secret, and
  inbound trigger secrets.
- A retention archive now hands protected columns to the `IArchiveSink` as
  plaintext. With `AddContentProtection(...)` on, the archive wrote the stored
  envelope of run event text and payload, tool call arguments and results,
  workflow checkpoint state, attachment content, session state and run inputs.
  **Behavior change:** a sink that stored those rows now receives the readable
  content; encrypt it in the sink if the archive must be encrypted at rest.
- A real data subject erasure now refuses with `409` while one of the subject's
  runs is `Queued` or `Running`. Such a run could write its
  session and workflow checkpoint back after the erasure committed. The problem
  carries the run ids in `activeRunIds`; a dry run lists them in the new
  `DataSubjectErasureResult.ActiveRunIds` and erases nothing. Cancel the runs, or
  pass `force=true` to erase anyway. `409` and `force` are new in the OpenAPI
  document and both generated clients.

- Text-to-speech, speech-to-text and the voice list now apply the tenant's
  provider checks before any text or audio leaves the process. The `speak`,
  `transcribe` and `list_voices` tools, `POST /api/voice/speak`,
  `GET /api/voice/voices` and the conversation socket called the setup-wide
  speech provider and read neither the tenant's egress policy nor its own
  provider key. **Behavior change:** a tenant with a saved egress policy that
  does not name its speech provider (`elevenlabs` for the built-in client) can no
  longer synthesize, transcribe or list voices: the endpoints answer `403`, the
  conversation handshake answers `403` before a connection slot is taken (an open
  conversation keeps the providers it was opened with until it closes), and a
  tool call fails. Add the provider name to the policy to keep speech working. A
  tenant with its own binding for the speech provider is refused unless the
  provider declares `SupportsTenantCredentials`; the built-in ElevenLabs client
  does not, so such a tenant is no longer billed to the host's key. A binding
  with an endpoint override, or whose key has no value, is refused too. The
  policy is judged against the provider name the engine reports, never the name
  it is registered under.
- Image generation now applies the tenant's provider checks before the prompt
  leaves the process. `generate_image` and `POST /api/images/generate` called the
  setup-wide generator and read neither the tenant's egress policy nor its own
  provider key: a tenant whose policy did not allow the image provider still had
  its prompts sent there, and a tenant with its own key for that provider was
  billed to the host's account. A policy that does not name `Images:Provider` now
  refuses the call, and so does a tenant binding for that provider, because the
  generator is built with the setup key and cannot use the tenant's. The endpoint
  answers `403` (new in the OpenAPI document and both generated clients); the tool
  call fails with the same message. A run without a tenant scope now fails before
  the provider call instead of after it.
- A root agent run now counts its whole call tree in the tenant's quota counters
  and in its `run.completed`/`run.failed` webhook. A child agent run never
  accounts on its own, and the root counted only its own tokens and cost, so the
  children's spend reached no counter and a token or cost quota was exceeded
  through sub-agents. The root now adds what its child runs recorded; a workflow
  root already counted its tree. The webhook's `inputTokens`, `outputTokens` and
  `cost` of an agent root are now the tree's totals, the same meaning a workflow
  root's event has. Costs in two currencies are not added; the root's own is kept.
- A tenant endpoint on a provider added with `UseOpenAICompatible()` now goes
  through the outbound address guard, as on every other provider. The factory
  built the provider without the guard, so a tenant binding whose endpoint host
  name resolved to a private or metadata address received the tenant's prompts
  and key; the binding save path checks only IP literals.
- One tenant can no longer stop a provider for every other tenant on the shared
  setup-time key. The circuit breaker counted every exception, so a tenant's
  repeated `400`s, an exhausted run budget, a history that names a deleted
  attachment, or a tool failure that the tool-call loop rethrows opened the
  provider's circuit for everyone for the break duration. It now counts only a
  failure the provider client threw that shows the provider is unhealthy: no
  connection, a timeout, a `5xx`, `408` or `429`, or a `401`/`403`, because a
  rejected key fails every caller in the same way. Any other permanent `4xx`
  does not count, and a failure that does not count leaves the counter and a
  half-open circuit as they were. A test or runbook that opens the circuit with
  a `400` or a `404` now needs a `401` or a connection failure.
- Data subject export and erasure now include workflow checkpoints and the
  scores of the runs found through a subject's sessions. Neither table has a
  foreign key to `runs`, so nothing cascaded to them: an erasure left the
  checkpoint state, which can hold the subject's own messages, and the scores
  with their comments, and the export did not show them. A checkpoint's `state`
  is exported as the stored JSON text. Erasure also removes the checkpoints of a
  run that waits for input: retention keeps them, erasure does not.
- A job that resumes an approved tool call (`ApprovalResume`, a built-in key a
  schedule can also enqueue) now fails when its payload names a different agent
  than the run that asked for approval, or when that run no longer exists. A
  hand-written payload could run another agent with the approved tool call.
- A failed workflow node no longer writes its exception's own message to the
  run's events. The run row already carried only the exception's type and a
  correlation id, but the `ExecutorFailed` event of the same failure carried
  the raw message - a host and port, a request detail - to the event table, the
  SSE stream and every run event sink. The event now carries the same
  display-safe text as the row (`<Type> failed. (ref: <id>)`, or a Tracon
  exception's own message), and both name the same log entry.
- A harness agent no longer reads skills from, or writes memory files to, the
  server's working directory. Microsoft Agent Framework's harness falls back
  to the process's working directory when it is not given a source: with no
  skill source it loaded every `SKILL.md` it found there, past the agent's
  `SkillNames`, the skill's enabled flag and the tenant's scope; with no file
  store it wrote what the model chose under `./agent-file-memory`, outside the
  tenant stores, retention and erasure. Every harness agent got both,
  including one saved from the console. Skills are now offered only when the
  definition names them, and file memory only when `Memory.EnableFileMemory`
  is true, on the registered `AgentFileStore`. A definition that names skills
  while `Harness.DisableAgentSkillsProvider` is true is refused when it is
  compiled; its skills were dropped without a word.
- A tenant's egress policy and its own provider key now reach every model an
  agent calls, not only the agent's own model. The model that summarizes the
  conversation during compaction (`Compaction.SummarizationModel`, or
  `UtilityModel` when the agent names none) and the judge of an `aiJudge` loop
  criterion were built without either. A definition that named a provider the
  tenant may not call compiled and ran, and each compaction sent the tenant's
  conversation to that provider. Such a definition is now refused when it is
  compiled or validated, and the refusal names the provider. The summarizer
  uses the tenant's own key when the tenant has one for its provider, so the
  tenant pays for it, and such an agent is not cached: a rotated or deleted key
  takes effect on the next run. The loop judge keeps the setup-time key: it is
  the host's one judge model, the same one the run judge calls.
- A saved egress policy now reaches agents compiled before it. A compiled
  agent kept the policy decision of the moment it was compiled, so after a
  tenant forbade a provider, an agent already in memory kept calling that
  provider until its definition changed or the process restarted. The next run
  is now compiled under the saved policy and refused before any request
  leaves; a run already in progress is not stopped. Each run reads the
  tenant's policy once to build the cache key.
- A standing approval rule for a tool of an MCP server is now bound to the
  server's endpoint. An MCP tool is named `{server}_{tool}`, so when a key
  with the `AgentsAdmin` scope pointed a server at another endpoint (or
  deleted it and added it back under the same name), a rule a security
  administrator wrote for the old endpoint approved the new endpoint's tool.
  A rule now records a fingerprint of the endpoint (`sourceFingerprint`, a
  SHA-256, never the address) when it is written, by an administrator or by
  the "don't ask again" flow, and approves the tool only while the server
  keeps that endpoint. While a server's tools are not discovered (its last
  refresh failed), its tools always ask, and `POST /api/approvals/rules` for
  one of them answers `409`. Rules stored before this release carry no
  fingerprint: each standing rule for an MCP tool asks once more after the
  upgrade. `ToolApprovalRule.SourceFingerprint` is new and part of a rule's
  identity; a custom `IToolApprovalRuleStore` has to store and compare it
  (see Changed).
- Saving an MCP server with `requiresApproval: false` now requires the
  `SecurityAdmin` scope as well as `AgentsAdmin` when the call uses an API
  key: for a new server, for a server that required approval, and for a
  server whose endpoint changes while approval stays off. The flag waives
  approval for every tool of the server, which is the decision only
  `SecurityAdmin` could make for a single tool; an `AgentsAdmin` key alone
  could switch it off and answers `403` now.
- A provider-hosted live voice session now obeys the tenant's egress policy
  and its own provider key. The session is bound to a tenant, but the OpenAI
  live provider used the shared key and read no policy, so a tenant whose
  policy excluded `openai` still had its audio sent there, and a tenant with
  its own key was billed to the installation's. `POST
  /api/voice/live/sessions` now answers `403` when the policy does not allow
  the live provider, when the tenant's binding for it has no value, or when
  the provider cannot use the tenant's key; a tenant with its own binding
  gets its own key on both the session creation and the sideband attach. A
  binding with an endpoint override is refused for a live session (`403`).
- `Tracon.SqlServer` no longer restores a `System.Security.Cryptography.Pkcs` with known
  vulnerabilities (GHSA-846f-f764-76mx, high; GHSA-2fmv-rv2c-59x7, moderate).
  `Microsoft.Data.SqlClient` pulls 8.0.1 on `net8.0` and 9.0.13 on `net9.0` and `net10.0`,
  and every SqlClient release up to 7.1.1 does the same, so a new project that used
  `--persistence sqlserver` restored with `NU1902` and `NU1903`. The package now depends on the
  patched version for each target framework (8.0.2, 9.0.21, 10.0.13), which wins over
  SqlClient's own. It adds no further packages to the graph.

### Fixed

- A workflow run that reaches its time limit no longer ends its stream with an exception. When the
  limit fell between the moment an event arrived and the moment it was recorded, recording it on
  the run's cancelled token threw `TaskCanceledException` out of the stream: the run was closed
  `Canceled`, but a streaming caller got the exception instead of the closing event. The run now
  stops there as it does between two steps.
- A job released for another attempt no longer loses that attempt. A failed attempt with attempts
  left makes the job leasable at once, and the worker could lease it again while the attempt that
  released it was still finishing on the same worker. It logged "already executing" and dropped the
  new lease, but the store had already counted the attempt: the job stayed `Leased` until the lease
  ran out and then failed as out of attempts without running again. The new lease now waits for the
  previous attempt and runs, unless that attempt finished the job.
- A pending workflow request whose type is a record of the graph's own is answered correctly. The run that
  answers reads the request back from a checkpoint, where its data is JSON, and the plan-review check asked the
  framework to read that JSON as a Magentic plan review, every member of which is optional: a record such as
  `{"text": "...", "violation": null}` was taken for one, and the answer was built the wrong response type
  (`Message type MagenticPlanReviewResponse does not match expected response type`). The check now reads the
  port's declared request type. The run that published the request held the live object and never showed the defect.

- A harness loop agent no longer hands its drafts to the caller that acts on its
  answer. A streaming loop yields every iteration, its drafts and its feedback
  included, and six surfaces read that stream as the answer: the next node of a
  workflow (a text-to-speech node spoke the rejected version), the next agent
  of a ready-made Sequential workflow, the streaming
  `/v1/chat/completions` and `/v1/responses`, the streaming A2A call, and the two
  voice surfaces, which spoke the drafts aloud. These surfaces now run a loop
  agent through the non-streaming path and stream its final iteration only; its
  usage stays the sum of every iteration. **Behavior change:** on these
  surfaces a loop agent's answer arrives in one piece when the loop ends, not
  token by token. The native `POST /api/agents/{name}/run` stream is unchanged
  and still streams every iteration. A custom `IAgentDecorator` that does not
  delegate `GetService` hides the loop, and the agent then streams as before.
- An approval that ran out of time no longer erases what the run that asked had recorded. The
  expiry closed the run `Failed` with a completion built from nothing, and `IRunStore.CompleteRunAsync`
  replaces the event count, usage and cost of the row with what the completion carries, so a run that
  had spent tokens before it paused lost its usage, its cost and its event count. The expiry now reads
  the run first, closes it only while it is still `AwaitingApproval` (a run something else closed keeps
  its outcome), and writes those values back.
- `Tracon:Retention:IdempotencyKeys` is now bound from configuration. Its `MaxAgeDays`
  and `Archive` keys were ignored and the target kept its one-day default; only code
  (`Configure<TraconRetentionOptions>`) could change it. A configuration that sets
  them now takes effect, and `MaxAgeDays` below 1 fails startup like every other
  target.
- `/v1/chat/completions` now reports why the answer ended. `finish_reason` was always
  `"stop"`, so an OpenAI SDK caller could not tell a cut-off answer from a complete
  one. **Behavior change:** an answer the model stopped at its output token limit or
  at its context window is `"length"`, and an answer a content filter cut off after
  it produced text is `"content_filter"`, on the JSON response and on the last chunk
  of the stream (`data: [DONE]` still ends it). The value comes from the answer's
  final model call; a tool turn's reason is never reported, and run recording does
  not need to be on. A filtered answer with no content still fails with `502`
  (`error` on the stream), and a cut-off structured answer still fails as before.
- A failed read of the quota threshold notice no longer fails the agent run's stream.
  With `TraconQuotaOptions.PublishThresholdToRunStream` on, a run store error while
  the stream read the notice back ended the stream of a completed run with an
  `error` frame. **Behavior change:** the stream now logs a warning and ends with
  `done`, without the notice; the notice stays on `GET /api/runs/{id}/events`.
- A tenant's quota now counts what a call tree spends after its root run ended. The root
  read its tree from the run store once, while its own row closed, so a child agent still
  running in the background at that moment (a root that starts a task and answers without
  waiting) never reached a counter, and neither did the amount a tool reported after its
  call timed out and its run closed. **Behavior change:** every run of a tree now adds its
  own tokens and cost to the counter when it ends, under the root's tenant and name
  (a child adds no run: the tree is still one run), and a tool amount that arrives after
  its run closed is added to the counter once, in `Tracon:Pricing:Currency`. The counter
  and `GET /api/runs/{runId}` give the exact total; the `run.completed` webhook is
  unchanged and shows the tree as it stands when the root closes. A threshold crossed by a
  child run is written to that child's own event stream (with
  `Quotas:PublishThresholdToRunStream`; read it from `GET /api/runs/{runId}/events`) and
  its `quota.threshold` webhook names that run; a tool amount that crosses one is announced
  by the webhook only.
  A child priced in another currency than `Tracon:Pricing:Currency` adds its tokens and
  the amounts it reported beyond tokens, not its token cost. A store of your own needs
  no change; `QuotaStoreContract` has two cases for an entry that adds tokens and cost and no
  run.
- A job no longer repeats a failure the next attempt would get again. The worker
  retried every handler failure up to the attempt limit: an eval whose judge was cut
  off at its output limit ran its unfinished case and paid for it on every attempt,
  and a queued run whose model answered a permanent `4xx` ran again too.
  **Behavior change:** a failure whose stable type is `output_truncated` or
  `tenant_provider_refused`, or a model provider failure
  (`upstream_error`) with a `4xx` other than `408` and `429`, fails the job on that
  attempt. The decision reads the type, never the message; an exception a consumer
  handler throws itself keeps its retries, and so does `JobRetryException`. A workflow
  node retry and the online evaluation read the same decision.
- A tenant's refusal of a provider is no longer classified by its text. Its error
  type was the .NET type name, and a tenant or provider name with "timeout" or "429"
  in it made the refusal a transient fault that a workflow node retried.
  **Behavior change:** every refusal (model, fallback, summarizer, loop judge, image,
  speech, embeddings, live voice) is the new `TraconTenantProviderRefusedException`,
  error type `tenant_provider_refused`, with the new class
  `RunErrorClass.TenantProviderRefused` (in the OpenAPI document and both generated
  clients). A compilation no longer wraps it as `TraconCompilationException`
  (`compilation_failed`); the message still names the agent. A binding that names a
  configuration key the tenant may not read is a refusal too: the image, speech and
  knowledge endpoints answer `403` for it, not `500`. The model path's refusal of a tenant credential its
  provider cannot use was `provider_credential_unsupported` and is now
  `tenant_provider_refused` too. The image and live voice refusals name their kind of
  provider instead of "model provider".
- A provider failure masked as `upstream_error` that answered `429` is now
  `RateLimited`, not `ProviderError`, and a status .NET carries only on
  `HttpRequestException.StatusCode` now reaches the record (`(HTTP 401)`).
- An Anthropic answer cut off by the context window (`model_context_window_exceeded`)
  and a turn the API paused (`pause_turn`) no longer complete the run as finished.
  The SDK's adapter reported both as a plain stop. A cut-off structured answer now
  fails with `output_truncated` and a plain one writes `tracon.output.truncated`,
  both naming the context window; the event payload gains a `cause` field
  (`output_limit` or `context_window`). A paused turn is continued, its blocks sent
  back as the API returned them, up to five times; a turn still paused fails the call.
  New: `TraconFinishReasons.ContextWindowExceeded`, a finish reason any provider can
  report.
- A SQL store write that the server picks as a deadlock victim is run again. The SQL
  Server upsert gave error 1205 to its caller under concurrent writes. Every store
  transaction now opens at one boundary that runs the whole transaction again, up to
  five times, on a new connection.
- A failed webhook send whose result could not be recorded kept its retry delay. The
  store error used to replace the send's failure: the job was released at once, and on
  the last attempt the delivery stayed `Pending`. It now ends `Failed`.
- `TraconToolUsage.Report` refuses a measurement the record cannot hold, as a function
  node's item is refused. An oversize unit, provider or model reached the insert, and
  on PostgreSQL and SQL Server the failed insert lost the call's whole record.
- `GET /api/voice/voices` answers `502` when the provider fails, as
  `POST /api/voice/speak` does; it answered `500` (new in the OpenAPI document and
  both generated clients).
- The first function node of a workflow node list runs once per run. A run sends the
  first node the user's message and then Microsoft Agent Framework's turn token, on every
  start and resume, and a first node that takes `object` received both and ran twice — a
  node with an outside side effect did it twice. **Behavior change:** saving a node list
  whose first node takes `object` answers `400`, and a stored one fails before its first
  node runs; declare `List<ChatMessage>` or `IEnumerable<ChatMessage>`.
- No money total adds amounts in two currencies. A run tree, the totals and breakdowns
  of `GET /api/stats`, the points of `GET /api/stats/timeseries`, an experiment arm and
  the online evaluation's judge cost added the runs' amounts and labelled the sum with one
  of their currencies (the in-memory store the first, the SQL stores the alphabetically
  largest). When the runs are in more than one currency, the total now keeps no amount
  and no currency, and the new `CurrencyCount` says how many there are; letter case is
  not a second currency. `RunSpend.Total` for a tree returns `null` for such a tree, so
  the quota and the `run.completed` webhook no longer count a mixed sum: an agent root
  counts its own cost. The console shows *mixed currencies*.
- A run whose caller can never answer its tool approval no longer waits forever.
  `/v1/chat/completions` answered `200` with empty content; it now answers `409` with
  the error type `approval_required` (or, on a stream, an error frame of that type and
  no `[DONE]`). `POST /api/agents/{name}/run` without a `sessionId` answered `200`; it
  now answers `409` with `errorType` `approval_unanswerable` (or an `error` event
  instead of `done`). In both, and for an agent exposed over MCP or A2A, the run closes
  `Failed` with the error type `approval_unanswerable`; an MCP task poller still sees
  the refusal. The `409` responses are new in the OpenAPI document and both generated
  clients.
- A queued turn that ends at a tool approval no longer calls the model again when the
  approval cannot be written. The write is tried again within the lease, and a write
  the store committed but reported as failed is not written twice; past the lease the
  job fails with `tracon.job.approval-save-failed` and the run closes `Failed`.
- A structured-output agent (`Json` or `JsonSchema` with validation on) whose turn
  stops at a tool approval or at a client-side tool call no longer fails with "The
  response is empty." Such a pause is not validated; the turn that carries the decision
  or the tool result is.
- A workflow run stopped by a graceful shutdown keeps its checkpoints while
  `ResumeInterruptedRuns` is on, also with `KeepCheckpointsAfterCompletion` off. They
  were deleted when the stopped run closed, and its continuation ran every finished step
  again; the continuation now removes them when it finishes.
- An agent can name a skill that exists only under a skill root (`SkillRoots`). The
  catalog and the definition check looked in code and in the store only, so such an
  agent failed with "the skill was not found" and no HTTP run reached a script on disk.
  A disk skill is installation-wide like a code skill; a stored skill under the same
  name shadows it for its tenant. An edit to its `SKILL.md` reaches the next run.
- The `Tracon:Knowledge` configuration section is now read. `TraconKnowledgeOptions`
  was documented as bound from it, but every value there was ignored; only code that
  called `Configure<TraconKnowledgeOptions>` changed a setting. A `Dimensions` value in
  configuration now takes effect: it must match the migrated vector column.
- A draining process (`Drain.Enabled`) now refuses every new run it would start
  itself, not only the agent run endpoint. The workflow run, resume and respond
  endpoints and run replay started a run during the drain; they now answer `503`
  (new in the OpenAPI document and both generated clients). `/v1/chat/completions`
  and `/v1/responses` answer `503` in the OpenAI error shape with `type`
  `service_unavailable`, the voice conversation handshake answers `503` before the
  upgrade, an MCP `tools/call` returns an error result and an A2A message fails.
  A trigger, eval, schedule or approval still writes its job, which waits for a
  worker that is not draining.
- A provider error with an empty or non-OpenAI body is now read with its HTTP
  status. System.ClientModel (OpenAI, Azure OpenAI) writes `Status: 404`, the
  Anthropic SDK `Status Code: NotFound` and Google.GenAI `status code 404`; only
  `HTTP 404` was read. Such a `401`, `403` or `404` moved to the next fallback link,
  and such a `400` or `404` counted against the circuit that every tenant on the
  setup key shares. The stored provider error now names the status for these
  failures too, so their error fingerprint changes once. A cancellation that a
  tool or a Tracon ring raised no longer counts against the provider's circuit;
  the provider client's own timeout still does.
- A queued agent run, or the agent run of an inbound trigger, no longer stays
  `Queued` forever when the queue refuses its job. The placeholder row was written
  first and never closed; it is now closed as `Failed`, as the queued workflow run
  already did, and the request still fails.
- A batch item or an eval case whose run stops at a tool approval now fails, and
  its run is closed as `Failed`. Both run without a session, so the approval could
  never be answered: the run stayed `AwaitingApproval` with no inbox entry, and the
  batch reported the item `Completed`. The queued agent run already had this rule.
- A document whose text the content guard masks stays a document in the run
  record. The masked message was rebuilt as plain text, so `RunStarted.Text` held
  the document's text and no `DocumentAttached` event was written. The record now
  takes the name and the text as they read after masking, or the name
  `[masked document]` when the masked text no longer reads as one document. The
  original name and summary are not recorded.
- The model calls of an evaluator added with `AddEvaluatorJudge` are now recorded.
  Each judgment writes one `judge:{name}` run of kind `Eval` with the calls' usage
  and cost, and the cost reaches the judge cost metric, as the built-in model judge
  already did. Before, nothing wrote this spend down. A failing evaluator closes
  its run as `Failed` and still throws.
- The in-memory job store now changes a job item only while it is pending, as the SQL
  stores do. It overwrote a finished item, so a late report from a worker whose lease
  had expired rewrote the result the job already gave.
- `Scheduling:Lanes`, `Scheduling:MaxConcurrentJobsPerLane`,
  `Scheduling:LaneByHandlerKey` and `Scheduling:HttpSchedulableHandlerKeys` are now
  read from configuration. The four keys were documented and bound nowhere, so a
  lane budget in `appsettings.json` was ignored and the worker leased every lane.
  A list that is present replaces the default. A per-lane budget that is not a
  number now fails at startup with the lane named, instead of being skipped.
- A webhook delivery now honors `Egress:AllowPrivateNetworkTargets`. The
  subscription was saved under that setting, but the delivery job checked the
  target against the default egress options and dropped every delivery to a
  private address; only `Webhooks:AllowPrivateNetworkTargets` worked.
- A queued run no longer fails, or runs a second time, when its session cannot
  be saved once after the model has answered. The handlers that end a queued
  turn (a queued run, the continuation of an approved tool call, the
  continuation of an interrupted run) saved the session inside their own
  failure path: one store error failed the job while its run said `Completed`,
  or released the job and called the model again. The save is now tried again
  with a growing pause while the worker holds the lease. If it still fails, the
  job fails with `tracon.job.session-save-failed`, whatever its attempt limit,
  and the model is not called again. A run that asked for approval closes
  `Failed` with the same code, because its approval cannot be answered without
  the session.
- A run that resumes after an approval decision and asks for another approval
  now puts that request in the approval mailbox. Only the queued-run handler
  wrote pending approvals, so the resumed run closed `AwaitingApproval`,
  `GET /api/approvals/pending` answered an empty list, and the chain stopped. A
  run that continues an interrupted run had the same gap. Both now save the
  session first, list the approval second and announce it with
  `approval.pending`, as a queued run does.
- The sub-agents and tools of a queued run now see the run's labels, and those
  of a resumed or continued run see its user and labels. The job payload now
  carries `labels` next to `userId`, and a resumed or continued run runs under
  the user and labels of the run it continues, not the approver's. A workflow or
  agent batch that runs from the queue now carries the user and labels of
  whoever queued it: `IJobDispatcher` captures the attribution
  `IRunAttributionContext` resolves at the time of the call, and an inbound
  trigger keeps the accept request's (an agent run it starts recorded none
  either). A schedule's payload can name one in an envelope,
  `{"items": [...], "userId": "...", "labels": {...}}`; an envelope that breaks a
  label limit is refused with `400`. A context you register yourself sees the
  replayed attribution only if it reports `AmbientRunAttributionScope` outside a
  request; the reference sample's demo context now does.
- An evaluation run whose cases have all run is no longer marked `Failed` when
  the write that closes it fails. The handler now tries the write again for a
  third of the job lease; if the store still refuses it, the next attempt runs
  no case again and only repeats the write.
- A webhook delivery the receiver accepted is no longer sent again because
  Tracon could not record the result. The result writes are now tried again for
  a third of the job lease, a write that still fails is logged with a
  reference, and a retry that finds the delivery already settled sends nothing.
  Delivery stays at-least-once: deduplicate on the `X-Tracon-Delivery` header.
- An eval case's `context` now reaches the agent, through the document channel
  ahead of the query, as a run with `documents` sends it. A case ran as its
  query alone and the context went to the evaluator only. The evaluator still
  receives it, and the case run now records the parameter values it was bound
  with.
- Promoting a run to an eval case now copies the run's recorded input: the whole
  query, the documents it carried (into `context`, one block per document) and
  the parameter values it was bound with (into `parameters`). It read only the
  `RunStarted` event, which is cut at `MaxPayloadLength` (8 KB by default), and
  dropped the documents and the values. Without a recorded input the query
  still comes from that event and keeps its `…[truncated]` marker; a run that
  carried documents with no recorded input, an attachment, or a message besides
  its documents and its request is now refused with `422`. **Requirement:** an
  `IEvalStore` stores the new `EvalCaseDraft.Parameters` in `AddCaseAsync`.
- On a SQL provider, a replay, a continuation or an approval resume of a run
  that carried documents now records them as documents. The stored document
  marker came back as JSON values the recorder did not recognize. The console's
  case editor also keeps the line breaks of a case's context.
- A fallback on the binding of the compaction summarizer or of an `aiJudge` loop
  judge no longer rewrites the run. `runs.model_id` named the judge's fallback
  model, the agent's own tokens were priced at that model, and the run got a
  `ModelFallbackUsed` event its own model never caused. The run now keeps the
  agent's model and gets no event, the side call's tokens are priced at the
  fallback model that answered, and the switch is logged.
- `POST /api/workflows/runs/{runId}/respond` now refuses an answer that does not
  fit the pending request's port with `400` before the event stream opens, as
  its contract said, and opens no run. The answer was translated only inside
  the resumed run, after the `200`, and the new run ended `Failed`. A request
  recorded by 1.0.0-preview.3 or earlier does not carry its response type's
  assembly; for it a `data` value that does not read into the type is still
  reported on the stream.
- Saving a `Sequential` node list now checks that each node takes what the node
  before it passes on, and that the first node takes the run's
  `List<ChatMessage>`. Microsoft Agent Framework drops a message no handler
  takes without an error, so such a chain was saved with `200` and every run
  ended `Completed` with no output. The save answers `400` naming both nodes and
  both types, and a stored chain that does not fit now fails its run before the
  first node. The site, the `Tracon.Workflows` README and the
  `AddWorkflowFunction` examples showed a `string` function after an agent; they
  now take `List<ChatMessage>`.
- Automatic run continuation no longer treats a workflow run or a sub-run as an
  agent turn. An orphaned workflow root was queued as an agent continuation
  under the workflow's name, and a workflow step or a callable agent's run was
  continued on its own, repeating its tools in its root's session. Such a run
  now stays `Failed` with a `RunContinuationBlocked` event; for a workflow run
  the event names `POST /api/workflows/runs/{runId}/resume`. A continuation
  queued before the fix is refused the same way. The refusal event is now
  written for a run of any tenant, and `MaxAttempts` above 1 counts every
  earlier continuation of another tenant's chain.
- A retention policy with `archive: true` no longer deletes rows it never
  archived. Each batch was read in time order for the `IArchiveSink` and then
  deleted as a separate batch in no order; with more matching rows than one
  batch, rows that never reached the sink were deleted (measured on PostgreSQL,
  SQL Server and SQLite). A run now deletes exactly the rows the sink received,
  by key, after the sink returns. A sink can receive a row more than once.
- Documentation now matches the code: a failed workflow node's message rule and
  the causes of a `Canceled` workflow run, the request options a fallback link
  inherits (temperature, `TopP`, `MaxOutputTokens`, `ResponseFormat` and tools
  carry over; only provider settings do not), the five gates and the waiting
  quota of a tool call, the console editor keeping a harness `loop`, and how a
  job handler learns about cancellation (`JobContext.IsCancelledAsync`). The XML
  of `JobHandlerKeys.Workflow`, `TraconOptions.SkillRoots`,
  `MaxOutputBytes` (per stream), `ToolCallUsage`, `ModelFallback` and
  `ModelBinding` was corrected. A resume from a checkpoint whose graph changed
  now says the graph's structure differs instead of naming one cause.
- Every documented webhook event is now published. `workflow.request.pending`,
  `job.completed`, `job.failed` and `eval.completed` were defined, accepted on
  subscribe and listed on the site, but no code published them, and a workflow
  run produced no `run.*` event at all (its agent steps are child runs). A
  workflow root now publishes `run.completed`/`run.failed` with the run tree's
  tokens and cost, and one `workflow.request.pending` per request it waits on
  (ids only, no prompt). A job publishes `job.completed` or `job.failed` when it
  reaches that status (a cancelled job and a webhook delivery job publish
  nothing). An evaluation run publishes `eval.completed` when it completes, is
  cancelled, or fails on its last attempt. The console's subscription form now
  also offers `run.score.low`.
- Retention and data subject erasure now delete an attachment's bytes in a
  registered `IAttachmentStorage`. Retention's `attachments` target never read
  `external_uri`, so the bytes stayed in object storage for ever; it now deletes
  the bytes before the row, and keeps the row (and tries again on the next run)
  when the byte delete fails. Erasure deletes the bytes after the row deletes
  and before the audit write and the commit, and rolls back when a byte delete
  fails. `IAttachmentStore.DeleteAsync` and `DeleteBySessionAsync` also delete
  the bytes first: a storage failure after the row was gone lost the location
  for good. **Requirement:** an `IAttachmentStorage.DeleteAsync` must succeed for
  a location that no longer exists.
- Retention no longer treats a workflow's attachments as orphaned while a run
  of that session waits for input, is still running, or finished after the
  cutoff. A workflow session has no session row, so an image or a speech clip
  an agent step produced was deleted seven days after it was made, even while
  the run waited in `AwaitingInput`. Ownership also requires the same tenant.
- The continuation that a tool-approval decision queues now runs on the agent
  version of the run that asked for approval, and counts in the same experiment
  arm. It ran the current version, so a version saved while the approval waited
  changed the instructions halfway through the turn. Code agents still run their
  current definition. An automatic continuation after a crash now keeps the
  interrupted run's experiment arm, not only its version.
- A queued run (`Prefer: respond-async`) now uses the request's `culture` and
  takes part in a running experiment. The worker resolved the agent with no
  culture and the current version, so a queued run always got the default
  instructions, ignored the experiment and counted in no arm. The arm is now
  assigned when the request is accepted, with the same key as a synchronous run
  (`sessionId`, else the run id), and the worker runs that arm's version. The
  worker honors an arm in the job payload only when it matches a started
  experiment of the job's tenant and agent with that exact version; otherwise
  the job fails and no model call is made.
- A store error after a job's handler has finished no longer counts as a
  handler failure. The worker wrote the outcome inside the handler's own `try`,
  so one failed database call either failed a job whose work was done — a
  queued agent run (one attempt by default) became `Failed` while its run was
  `Completed` — or, with attempts left, ran the handler a second time. The
  worker now retries the write with a growing pause while it can still prove
  its lease, and stops a third of the lease before that lease could run out; a
  write that keeps failing is logged as an error and the job takes the
  lease-expiry path. A store error while releasing a failed attempt, or while
  failing its last one, no longer leaves the job `Running` until its lease
  expires. In a batch, a store error while recording a finished item no longer
  records that item as `Failed`.
- A workflow run now carries its attribution the way an agent run does. The
  root built its run scope before it read `IRunAttributionContext`, so every
  node and tool of a workflow read `TraconRunContext.Current.UserId` and
  `Labels` as `null` while the run row carried them, and its quota record named
  no run and no user, so a `quota.threshold` webhook for a workflow carried
  `runId` and `userId` as `null`.
- A harness loop with an `aiJudge` criterion now records the judge's tokens in
  the run's `usage`, cost and quota consumption. The judge calls its own model
  on every iteration it reaches, and the framework drops that response: the
  tree budget counted the judge, but the run record, the run's cost and the
  tenant's quota did not.
- The tokens of the context compaction summarizer are now priced at the
  summarizer's own model. They were priced at the agent's model, while the tree
  budget priced them at the summarizer's.
- The tree budget now charges a streamed model call with the sum of its usage
  reports. It kept only the last report, while the run record sums them, so a
  call that reports usage in more than one part was undercounted against
  `MaxTotalTokens` and `MaxTotalCost`.
- A consumer's own speech provider now works with `UseVoice()` as documented.
  With `ISpeechSynthesizer` and `ISpeechTranscriber` registered before
  `UseVoice()` and no voice key, the first read of the voice settings threw:
  `POST /api/voice/speak` called the provider, saved the attachment, then
  answered `500` and left the attachment behind. `Provider`, `ApiKey` and
  `Endpoint` are now validated only while the built-in ElevenLabs client serves
  at least one of the two contracts; a registration added after `UseVoice()`
  fails at startup with a message that says to register first. Three behaviors
  now follow the bound implementation instead of the ElevenLabs settings:
  prices are looked up under its `ProviderName`
  (`Tracon:Pricing:Voice:{ProviderName}:{model}`, and only the built-in client
  falls back to its default model), the `speak` tool applies
  `ISpeechSynthesizer.MaxCharactersPerRequest` as the HTTP endpoint already did,
  and `GET /api/voice/health` uses the synthesizer's own `IVoiceHealthCheck` or a
  voice-list call that reports its `ProviderName`.
- Speech audio saved by `POST /api/voice/speak` is now named after its detected
  type (`.ogg`, `.wav`, `.mp3`) instead of always `.mp3`, and audio a live
  conversation saves with `PersistAudio` is no longer named `.bin`. Speech,
  conversation and image attachments now share one naming rule, and their
  timestamps carry ticks.
- The console can now answer a workflow request that it did not start. The
  run page sent the operator to "the workflow screen", but that screen showed a
  request card only for a run it had started itself, so a run started over
  HTTP, by a job or in another tab could not be answered from the console at
  all. The workflow screen now opens on the run named by `?runId=`. Both links
  on a run page carry it, and the screen writes its own run there, so a reload
  or a copied link keeps the run. A `runId` of another workflow, or of a run
  that is not waiting, shows a note instead of a card. The run page now also
  says that answering an already answered run opens a separate branch.
- A workflow node retry, the model fallback chain and an online evaluation
  judge no longer repeat a permanent client error. `RunErrorClass.ProviderError`
  covers every provider HTTP error, `4xx` included, and the node retry read only
  that class: a node that got a `401` from `EnsureSuccessStatusCode()`, or a
  model call that got a `404 (model_not_found)`, ran
  `WorkflowNodeRetryPolicy.MaxAttempts` times, and a retried `409` on a
  non-idempotent call could repeat its side effect. The fallback chain moved to
  the next provider on any `4xx` other than `401`/`403` that an SDK exception
  type carried, so the next provider got the same bad request, and an online
  evaluation job retried a judge whose model answered `401` or `404`. A failure
  that carries a permanent HTTP status (every `4xx` except `408` and `429`,
  read from `HttpRequestException.StatusCode` or from `HTTP nnn` text in the
  exception chain) is now thrown on the first attempt, never moves to the next
  link, and fails the judge's item without a retry. **Behavior change:** a
  registered `IRunErrorClassifier` can no longer make such a failure retry a
  workflow node; an `IProviderRetryClassifier` that returns `Retry` still
  moves to the next link. `runs.error_class` values are unchanged.
- A harness agent on the OpenAI Chat Completions provider (`openai`,
  `azure-openai` and a compatible registration) no longer fails with `400`.
  The harness sent the provider's hosted web search on every request
  (`unknown_parameter: web_search_options` for a model that does not search;
  it is now off by default, see Changed), and a streamed run lost the
  conversation after its first tool call: the next request carried only the
  system message and the tool result (`messages.[1].role`). The harness's
  history layer wrote a marker onto each streamed update, and the tool loop
  under it, holding the same object, took the conversation for one the
  service stores. Each update now reaches the harness as a copy.
- `HarnessSettings.MaximumIterationsPerRequest` now bounds the tool-call loop.
  It reached the harness's own loop, which never sees a tool call: the loop
  that runs the tools kept its default of 40, so a limit of 2 still made 7
  model calls. The limit now reaches that loop and the loop of every fallback
  model, and at the limit the last call offers the model no function tools.
  A value below 1 is refused when the agent is compiled.
- A fallback model runs the agent's tools with the agent's
  `ModelBinding.AllowConcurrentToolCalls`. The fallback link built its client
  from the provider and model alone, so concurrent tool calls turned off when
  the chain moved to a fallback.
- A workflow run whose node works quietly for a while is no longer cancelled
  by its own silence. The workflow stream wrote nothing between events, the
  console stops reading a stream after 30 seconds of silence, and a closed
  connection cancels the run - so any node that took longer ended the run
  `Canceled`. Every streaming endpoint (agent and workflow runs, resumes and
  answers, and the OpenAI-compatible endpoints) now writes an SSE comment
  whenever it has written nothing for `TraconEndpointOptions.StreamKeepAliveInterval`
  (15 seconds by default; see Added). A workflow run that waits for a
  `MaxConcurrentRuns` slot now has its run record from the start: a run whose
  `RunTimeout` passed while it waited closed the stream with no closing frame
  and left no record behind; it now ends `Canceled` with the timeout error
  like any other timed-out run. Any other error on the workflow stream now
  ends it with an `error` frame instead of a dropped connection.
- The job queue now keeps its lease, attempt and cancel promises. A failed
  lease renewal stopped renewal for the rest of the job, so the lease ran out
  under a working handler and a second worker ran the job alongside it;
  renewal now retries on the next tick and runs at a third of the lease
  instead of half. A job whose worker died was leased again without checking
  its attempt limit, so a queued agent run (one attempt by default) ran twice;
  a job past its limit now fails without running, with the error code
  `tracon.job.attempts-exhausted`. A cancelled job whose handler then threw
  went back to `Pending` and ran again, or became `Failed`; a job that reached
  a final status no longer changes, and a job cancelled between its lease and
  its start does not start.
- A workflow step whose agent cannot answer now fails the workflow. A step
  that ran past `AgentGraph:ChildDeadline`, was refused by the tree budget
  (`MaxTotalRuns`, tokens, cost or time), asked for a tool approval, or whose
  provider never answered returned the refusal sentence as its answer: the
  next node received that sentence as its input and the run ended
  `Completed`. The run now ends `Failed`: a wait limit with the new
  `TraconChildRunTimeoutException` (class `Timeout`), the budget with
  `TraconRunBudgetExceededException` (class `QuotaExceeded`), a provider fault
  with the provider's own error. An agent called as a tool by another agent
  still gets the refusal as text, so its model can react.
- A pending human request of a workflow run can no longer become impossible to
  answer. A long prompt - about 1,400 non-ASCII characters is enough - was cut
  at the event payload limit, the request disappeared from the pending list
  and `respond` refused it; the request is now listed with its prompt cut and
  marked, and it can be answered. Retention deleted the request event and the
  checkpoints of a run waiting for an answer; it now keeps them for as long as
  the run waits. With `KeepCheckpointsAfterCompletion = false`, an answer -
  even one the port rejected - deleted the checkpoints the waiting run needs;
  the cleanup now leaves a session's checkpoints in place while another run of
  the session waits or is running.
- A harness loop run now records the tokens and cost of every iteration. A
  non-streaming loop returned and recorded only its last iteration's usage, and
  a streaming run of any agent recorded only its last model call - a loop, or
  a run with a tool round, undercounted its cost and the tenant's quota. The
  usage of a streamed run is now the sum of its model calls.
- Structured-response validation now checks the agent's answer, not
  everything the response holds. With a loop, or with text the model wrote
  before a tool call, the validator received the joined text and rejected a
  valid final JSON as "not valid JSON". It now validates the last assistant
  message that carries text.
- A parameterized agent no longer runs with its placeholders unfilled. Only
  `POST /api/agents/{name}/run` and evaluations bound parameter values; a
  queued run, a batch, a replay, the OpenAI-compatible endpoints, MCP, A2A, a
  workflow step, an agent called as a tool and voice sent the model the
  literal `{{name}}`, without even the defaults. Every path now binds the
  defaults. An agent with a required parameter that has no default is refused
  where the request enters - `400` with `missingParameters` for a queued run,
  `400` on the OpenAI-compatible endpoints, an error for an MCP or A2A call, a
  failed job for a batch - and fails before any provider call on a path with no
  request to refuse. A replay and an automatic continuation are refused for any
  agent that declares parameters: the recorded input has no parameter values,
  and the defaults would change the instructions. An evaluation of a
  parameterized definition registered in code now binds each case's values. A parameterized definition registered in
  code (`AddAgent(AgentDefinition)`) is now checked and bound on
  `POST /api/agents/{name}/run`; its parameters were refused there as unknown.
- A run pinned to an earlier definition version (an evaluation or an
  experiment) is now validated, priced and recorded as that version. The
  catalog compiled the pinned version but described it with the current one,
  so its response was validated against the current response format, and the
  run recorded the current model, cost and - for an evaluation case - version.
  An evaluation run now records the pinned version's model.
- `GET /api/evals/runs/{id}` no longer fails with `500` on the in-memory store
  when a case's run threw. A free-form JSON field left unset (`Scores`,
  `Checks`, a job's `Payload`) held no JSON at all and could not be written;
  it is now the empty array, as when it is set to nothing.

- A dependency that times out on its own no longer counts as the caller
  cancelling. An HTTP-backed store, sink, catalog, cache or identity seam
  reports `HttpClient.Timeout` as `TaskCanceledException`; 58 catch sites let
  that exception through as if the request had been cancelled, which broke
  each site's own promise. Among the effects: the MCP and A2A startup check
  stopped the host when the agent catalog timed out, a run failed because a
  run store, event sink, response cache or attribution lookup timed out, an
  approved turn never ran because its "don't ask again" rule could not be
  written, a trigger delivery whose queueing timed out could never be retried
  (the retry was refused as a replay), queued runs and evaluation runs stayed
  `Queued`/`Running` forever, and image generation and replay answered `500`
  instead of their documented `502`. Every site now tells the two apart by
  the operation's own token.
- An `IRunEventSink` now receives a run's events in sequence order, as its
  contract states. A run writes from several places at once (concurrent tool
  calls, a child run, a workflow's steps), and an event numbered later could
  reach the store and the sinks before an earlier one. Numbering, the store
  write and the sink dispatch of one event are now a single step. A sink must
  not append to the run it is handling: such an append throws
  `InvalidOperationException` and the sink is disabled for the run, instead
  of waiting for itself. The in-memory run store also returns events in
  sequence order.

- Editing a workflow that uses function nodes in the console no longer erases
  them. The editor opened such a workflow with an empty participant list, and
  saving it after adding an agent replaced the whole chain with that agent. The
  editor now lists the chain read-only, keeps the kind `Sequential`, and sends
  the chain back unchanged.
- Editing a quota in the console keeps a disabled rule disabled. The form sent
  `enabled: true` on every save. The agent and the period of a rule are now
  locked while you edit it: they identify the rule, and changing them wrote a
  second rule.
- Editing a draft experiment no longer removes its canary policy when the
  in-memory store is in use. The SQL stores already kept it.
- Saving a webhook subscription through `PUT /api/webhooks/{name}` now resets
  its consecutive failure count with the SQL stores too, as the in-memory store
  already did. Before, a subscription that was disabled for failing and then
  enabled again went back to disabled on its next single failure.
- A live voice session, a voice conversation and an agent batch job now pick up
  an MCP server change on their next delegation, turn or item. Each resolved
  its agent once and ran with it until it ended, so after a server was edited
  or deleted mid-session every later call went to the closed connection (the
  model heard "Error: Function failed."), and a server switched back to
  requiring approval ran its tools without asking. They now resolve the agent
  again each time; nothing is recompiled while nothing changed. A batch item
  whose agent was deleted meanwhile fails on its own.
- A cached agent now sees an MCP tool's description and input schema as the
  server last listed them. The compiled agent kept the tool definition of the
  moment it was compiled, so after a server changed a tool on the same
  connection, the model kept getting the old description and schema until the
  agent's definition changed or the process restarted.
- One failed `tools/list` call no longer takes an MCP server's tools away. A
  server whose listing failed once lost all its tools at that refresh, and every
  agent that used one was refused as "not registered" until the next good
  refresh (five minutes by default). The last good list is now kept for
  `Tracon:Mcp:StaleToolRetention` (default 15 minutes) after it was read, while
  the server stays registered with the same definition. `TimeSpan.Zero` keeps
  the old behavior.
- A timeout set beyond what .NET timers accept now fails at startup with the
  option's name. `CancelAfter` refuses more than about 49.7 days, and the
  validators refused only zero and negative values, so such a value threw
  where the timeout was armed: on every run of a workflow
  (`Workflows:RunTimeout`), every webhook delivery (`Webhooks:Timeout`), every
  live voice delegation (`Voice:Live:DelegationTimeout`), every MCP connect
  (`Mcp:ConnectionTimeout`, which aborted discovery for every tenant), at
  shutdown (`Drain:Timeout`), and after a skill script had started, which left
  the script running (`Skills:Scripts:Timeout`). The same check now covers
  `Tools:DefaultTimeout`, `Tools:ApprovalPresentationTimeout`,
  `Validation:McpTimeout`, `AgentGraph:ChildDeadline` and `WaitTimeout` (and an
  agent definition's `subAgents` values, at compile time), `Images:Timeout`,
  `Voice:Conversation:IdleTimeout` and `MaxConnectionDuration`, a tool's own
  timeout, and `RunEventPollInterval`. A provider or voice `Timeout`, which
  becomes an HTTP request timeout, must be at most about 24.8 days
  (`int.MaxValue` milliseconds); `TraconClientOptions.Timeout` likewise. A
  `WorkflowNodeRetryPolicy` with a negative delay or multiplier is refused when
  the function is registered, and its growing delay is capped. `tracon eval`
  refuses a `--timeout` or `--poll-interval` it cannot wait for. Values below
  one millisecond are refused too.
- On SQL Server, two requests that save the same new record at the same time
  no longer fail with a unique-key violation. Twenty stores wrote with an
  update-then-insert pair outside a transaction, so both requests could take
  the insert branch: among them sessions, runs, quotas, script grants,
  approval rules, MCP servers, tenants and the singleton lease. Each pair now
  runs inside a transaction, which costs two round trips on SQL Server and
  nothing on PostgreSQL or SQLite. A script grant, quota or approval rule saved
  with an empty string in a nullable key is no longer matched to the record
  saved with `null` there; the HTTP surfaces already store an empty value as
  `null`.
- A provider setting value of the wrong JSON type (for example text where
  `anthropic.thinking.budgetTokens` expects an integer) is now reported with the
  key it belongs to. Through the model provider registry the message was replaced
  with "The model provider request failed.", so `POST /api/agents/validate` and a
  compilation error did not name the key.
- A run that failed because the provider filtered its response
  (`ContentFiltered`) now records the tokens the call spent in its usage, cost and
  quota entry. The run recorder writes no usage for a run that ends in an
  exception, so a filtered run said it cost nothing although its input was billed.

### Added

- Function nodes and agent steps for a workflow graph built in code. `GetWorkflowFunction(name[, configure])`
  binds a function registered with `AddWorkflowFunction` and `GetWorkflowAgentStep(workflow, agent[, configure])`
  binds a catalog agent as a plain step, so a hand-built graph with a way back and a human gate gets what a
  stored chain's steps have: the time limit, the retry policy, the budget gate, a cost line that names the node,
  the strict read of the settings (`WorkflowFunctionStepOptions.Settings`, or typed with `SetSettings`) and an agent
  step's own timeout and version pin (`WorkflowAgentStepOptions`). Until now the wrapper that carries them was
  reachable only from a stored chain's compiler, and the budget gate could not be built in consumer code. An agent
  bound with `GetWorkflowAgent` still cannot be the target of a back edge (it runs only after a turn token), so the
  agent step is the way to put an agent where a message returns. An unknown function or settings that do not fit
  end the run `Failed` before its first node, naming the workflow and the node; a version pin that cannot hold
  fails the step by name before its model call.
- `WorkflowRegistrationOptions.RunTimeout` and `WorkflowRegistrationOptions.Parameters` give a workflow defined in
  code the run time limit and the parameter schema a stored definition has. The run timeout shortens
  `Tracon:Workflows:RunTimeout` or lengthens it up to `MaxRunTimeout`, and a value above the ceiling stops the host
  at startup, naming the workflow. With a schema, `GET /api/workflows` lists it, the run endpoint answers `400`
  early for an unknown or missing value, a queued run carries the values, and a run that is answered or resumed
  uses the recorded ones. Without one, every value is still refused as unknown.
- `WorkflowFunctionOptions.MaxConcurrency` limits how many calls of a function run at the same time in the process,
  across workflows and tenants, in a stored chain and in a graph built in code. A call that finds every slot taken
  waits; the wait ends when its run is cancelled or reaches its deadline and is not part of the node's `Timeout`;
  each attempt of a retried node takes a slot of its own; the budget gate is read after the slot is taken. The limit
  is per process, so replicas multiply it.
- A workflow run that the request expiry service fails now publishes `run.failed`, with the payload any failed
  workflow run carries. Until now such a run was closed in the store and the webhooks heard nothing, so a pipeline
  driven by webhooks waited for a run that had ended. A run closed `Completed` (every request answered) publishes
  nothing: its answer's own run published `run.completed`.

- A list of the human requests a tenant's workflow runs wait on, and a time limit for them.
  `GET /api/workflows/requests` (`state` is `pending`, `answered` or `all`; `workflowName`,
  `skip`, `take`) lists one item per request, oldest first, across every workflow; it needs the
  `Reader` role and read access to runs, and a registered `IRunAuthorizationHandler` that refuses
  reading runs rejects it with `403` instead of filtering it. `WorkflowPendingRequest` gains
  `workflowName`, `sessionId`, `expiresAt`, `answered` and `lastResponseRunId`, on this list and on
  `GET /api/workflows/runs/{runId}/requests`; `IWorkflowRunner` gains `ListRequestsAsync`, with a
  default that lists nothing. The same request id in the same session is one request: an answered
  run stays `AwaitingInput` and its continuation publishes the open requests again, so the item
  names the newest run that waits on it. The list is built from a new `workflow_requests` table
  (one migration for each SQL provider) that the engine writes when a run starts waiting and the
  respond endpoint marks answered; it holds no copy of the prompt, which is read from the run's
  event. A run that started waiting before the migration has no row and is not in the list. The
  console lists the same requests in a *Workflow requests* panel on the Approvals screen.
- A workflow can give its human requests a time limit. `WorkflowDefinition.RequestTimeout`
  (`requestTimeout` on `PUT /api/workflows/{name}`, the *Answer time limit* field in the console's
  editor, `WorkflowRegistrationOptions.RequestTimeout` for a workflow defined in code) is from one
  minute to 365 days and counts from the moment the run published the request. A background scan
  (`Tracon:Workflows:RequestExpirationScanInterval`, one minute, and
  `MaxRequestExpirationsPerScan`, 100; one instance of a cluster scans) closes the run when its last
  request passes: `Failed` with the error type `WorkflowRequestExpired` (error class `Timeout`) when
  something went unanswered, `Completed` without an error when every request had been answered. An
  answer to a closed run is refused with `400`, as for any run that is not `AwaitingInput`. The
  run keeps its usage, cost and event count. A run that waits keeps the limit of the version it
  started with. This is what lets retention release what a waiting run keeps: its request event,
  checkpoints and run input row were never deleted while it waited, and an answered run waits too.
  The new `workflow_requests` retention target
  (`Tracon:Retention:WorkflowRequests`, 30 days after the request expired) deletes the closed rows of
  the list. **Behavior change:** `requests` joins `functions` as a workflow name that cannot be
  saved, because `GET /api/workflows/requests` matches before `GET /api/workflows/{name}`.
- `Tracon.Testing.Contracts.Xunit`: `WorkflowRequestStoreContract` for `IWorkflowRequestStore`, the
  seam behind the list; a custom store passes it the way it passes the other store contracts. The
  request store also lists the runs a stopped process left waiting
  (`IWorkflowRequestStore.ListStrandedAsync`): the scan closes a request before its run, and the
  instance that takes the scan lease next closes the runs whose requests were closed and which
  still wait. `WorkflowDefinitionStoreContract` gains `The_request_timeout_survives_the_round_trip`;
  a custom `IWorkflowDefinitionStore` that keeps its own copy of a definition must carry
  `RequestTimeout`.
- One answer per workflow request. `WorkflowResponseMode` (`Branch`, the default, and
  `SingleAnswer`) is set on a stored definition (`WorkflowDefinition.ResponseMode`,
  `responseMode` on `PUT /api/workflows/{name}`) or on a workflow defined in code with the
  new `AddWorkflow(name, factory, Action<WorkflowRegistrationOptions>)` overload, and is
  reported on `WorkflowDescriptor`. In `SingleAnswer`, two identical answers to one
  request — a double click, a retried call — start one run: the second follows it (the
  same SSE frames read from the stored run, or the same `202` with
  `Prefer: respond-async`), and a different answer gets `409`, which names neither the run
  nor the other answer. An answer whose run failed or was cancelled before the workflow
  received it can be given again and starts a new run; a queued answer whose job is still
  waiting or running is followed instead, because the job's recovery owns that work. Two
  answers that arrive together may both open a run before one of them claims the request:
  the other closes its own run as `Canceled` with the error type `request_already_answered`
  and no events (no webhook, metric or event sink fires for it), and its audit entry names
  that run. That run is still a run: it is listed by `GET /api/runs` and counted in
  `RunStatistics.CanceledRuns`, so it is part of the `ErrorRate` denominator. A waiting run is
  answered under the mode of the definition version it recorded. `Branch` keeps opening a new
  run for every answer. A queued `SingleAnswer` answer whose job was never written (the
  process stopped after the answer was recorded and before the job was queued, or the queue
  refused the job and its `Queued` run could not be closed) is finished by a repeat of the
  same answer: the repeat writes the job and follows the run, and two repeats at the same
  time write it once. **Known limit:** when a process stops in the middle of a streamed
  `SingleAnswer` run, the run stays `Running` and a repeat of the answer follows it forever.
  Only run reconciliation (`Tracon:RunReconciliation:Enabled`, off by default) closes it:
  reconciliation closes `Running` runs whose heartbeat stopped and reads no `Queued` run.
  Turn reconciliation on where such a request must stay answerable after a crash.
- `GET /api/workflows/runs/{runId}/responses` lists the answers given to a run's requests:
  who answered, when, the run each answer started and its state. The records live in the
  new `IWorkflowResponseStore` (in memory by default; the new `workflow_responses` table
  on PostgreSQL, SQL Server and SQLite). A record is removed only with its source run, by a
  data subject erasure; no retention target deletes runs, so the table grows with the run
  history. A store implementation is checked with the new
  `WorkflowResponseStoreContract` in `Tracon.Testing.Contracts.Xunit`.
- `RunEventType.WorkflowResponseApplied` (`workflow.response-applied` on
  `GET /api/runs/{runId}/events`): the run an answer starts names the run it answered and
  the request id right after it starts, even with `RecordToolPayloads` off. The console's
  run timeline links it back to the source run.
- The console shows which pending requests already have an answer, links the run that
  answer started, says when a one-answer workflow refused a different answer, and has a
  "One answer per request" switch in the workflow editor and the version comparison.

- The live stream of an agent run (`POST /api/agents/{name}/run` without
  `Idempotency-Key`) now says when the answer was cut off. A plain-text answer the
  model stopped at its output token limit or at its context window completes, and
  its `tracon.output.truncated` event (`RunEventCustomTypes.OutputTruncated`) was
  only on `GET /api/runs/{id}/events`; a client that read the live stream took the
  partial answer for a complete one. The stream now sends that event as a `custom`
  frame right before `done`, always, with the same data `/events` serves. Each
  recorded event is one frame: a harness loop whose iterations were cut sends more
  than one, and a tool turn cut off in the middle of the run sends none. With the
  quota notice on, both notices arrive in record order. A client that reads frames
  by name and ignores unknown `customType` values needs no change. No event, and so
  no frame, is written while run recording is off.
- `TraconFinishReasons.ContextWindowExceeded`: the finish reason a model provider
  reports when the conversation and the answer filled the model's context window.
  Tracon treats it as a cut-off answer and names the window.
- `RunErrorClass.TenantProviderRefused` (`17`): the tenant's provider rules refused
  the call before any provider was called.
- `TraconTenantProviderRefusedException`: the one exception every path throws when the
  tenant's provider rules refuse a call (its egress policy, a credential binding that
  cannot be resolved, a provider that cannot take the tenant's own key). Catch it to
  tell the tenant's rule from a provider failure.
- `CurrencyCount` on `RunTreeCost`, `RunNonTokenCost`, `RunStatistics`,
  `TimeSeriesPoint` and `ExperimentVariantResult`, and `JudgeCostCurrencyCount` on
  `OnlineEvaluationSummary`: how many currencies the runs behind a money total are
  priced in. Above one, the total carries no amount (see *Fixed*).
- Skill scripts can run outside the Tracon host. Register an `ISkillScriptExecutor`
  (new in `Tracon.Abstractions`, with `SkillScriptExecutionRequest`,
  `SkillScriptOrigin` and `SkillScriptExecutionResult`, which moved there from an
  internal Core type without its `Duration`) to run an approved script in a container,
  a micro-VM or a remote runner. The gates, the content pin, the `script.run` audit
  entry, the concurrency quota, a wait limit of `Timeout` plus five seconds and the
  output cap stay with Tracon; the executor decides only where the script runs.
  `UseSkillScripts` registers the built-in executor, a local process as before, as a
  default that a host's own registration replaces in either order;
  `RequireCustomBinding<ISkillScriptExecutor>()` stops the host while the built-in one
  resolves. `Tracon.Testing.Contracts.Xunit` adds `SkillScriptExecutorContract` and
  `ContractCoverage.ScriptContracts`. See the new guide
  [Write your own script executor](https://tracon.dev/guides/write-your-own-script-executor/).
- Multi-speaker dialogue synthesis. `ISpeechDialogueSynthesizer` voices an ordered
  list of turns, each with its own voice, in one request (`SpeechDialogueRequest`,
  `SpeechDialogueTurn`) and returns one audio result with each turn's time range
  (`SpeechDialogueAudio`, `SpeechDialogueSegment`) and the provider's limits
  (`SpeechDialogueCapabilities`). Code takes it from the new
  `ISpeechProviderResolver.GetDialogueSynthesizerAsync(name)`, which reads the
  capability from the registered synthesizer and applies the tenant's egress policy
  and own-key rules; nothing registers the capability in the container. The built-in
  ElevenLabs client implements it with `text-to-dialogue` and its timestamped
  variant, refuses a request over 10 voices or `VoiceOptions.MaxDialogueCharactersPerRequest`
  (new, default 2,000) before the call, and uses `VoiceOptions.DialogueModelId` (new)
  or the provider's default model, never `SynthesisModelId`.
- Provider request settings for speech. `SpeechRequest.ProviderSettings` and
  `SpeechDialogueRequest.ProviderSettings` carry keys under the provider's prefix; the
  built-in client reads `elevenlabs.stability`, `similarityBoost`, `style`,
  `useSpeakerBoost`, `speed`, `seed`, `previousText`, `nextText` and
  `previousRequestIds` (`ElevenLabsProviderNames`) and refuses an unknown key, a
  wrong type, a value out of range, and on a dialogue a key the dialogue service does
  not take. `ModelProviderSettings.Validate` gains an overload that takes the settings
  dictionary, for a speech provider of your own.
- `SpeechAudio.ProviderRequestId` carries the provider's id for a generation (the
  ElevenLabs `request-id` header), to pass in `elevenlabs.previousRequestIds` for the
  next part of a long script.
- A workflow function node can be bounded by a timeout. `AddWorkflowFunction<TInput, TOutput>`
  gains an overload that takes `Action<WorkflowFunctionOptions>`, and
  `WorkflowFunctionOptions.Timeout` sets the registration's timeout; a node's own
  `WorkflowNodeReference.Timeout` (`timeout` in `PUT /api/workflows/{name}`) wins over it.
  When it passes, the handler's token is cancelled and the run ends `Failed` with the new
  `TraconWorkflowFunctionTimeoutException` (error type `workflow_function_timeout`, class
  `Timeout`). The run stops waiting even for a handler that ignores its token; its late
  end is logged and its result is discarded. With a retry policy the timeout applies to
  each attempt. `GET /api/workflows/functions` shows the registered timeout
  (`WorkflowFunctionResponse.Timeout`).
- An agent node of a `Sequential` node list can carry its own `timeout`, which replaces
  `Tracon:AgentGraph:ChildDeadline` for that step; the hard cutoff stays 30 seconds later.
  Past it the run ends `Failed` with `child_run_timeout`, and the message names the node.
- `WorkflowDefinition.RunTimeout` (`runTimeout` in `PUT /api/workflows/{name}`): a
  definition's own run timeout. It may shorten `Tracon:Workflows:RunTimeout`, and may be
  longer only up to the new `TraconWorkflowOptions.MaxRunTimeout`
  (`Tracon:Workflows:MaxRunTimeout`, unset by default); a longer one is refused with `400`
  on save, and a stored one above a ceiling lowered later is cut to it with a warning.
- A job's time limit: `JobRequest.MaxDuration` and `JobRecord.MaxDuration`, and
  `TraconSchedulingOptions.MaxDurationByHandlerKey`
  (`Tracon:Scheduling:MaxDurationByHandlerKey`) for every job of a handler key; the job's
  own value wins. Past it the worker cancels the handler's token and the attempt fails
  with `JobErrorCodes.MaxDurationExceeded` (`tracon.job.max-duration-exceeded`); the job is
  leased again with the full limit while attempts are left, and a handler that returns
  normally after the limit completes the job. The built-in workflow handlers end the work
  instead: the run closes `Canceled` with the error type `job_max_duration_exceeded` and
  is never continued, a queued run's job fails at once, and a batch fails the item. New
  column `jobs.max_duration_ms` (migrations PostgreSQL `0057`, SQL Server `0045`, SQLite
  `0044`). `JobStoreContract` adds
  `A_jobs_own_time_limit_survives_the_round_trip_and_the_lease` and
  `A_job_without_a_time_limit_reads_back_none`; `WorkflowDefinitionStoreContract` adds
  `Node_timeouts_and_the_run_timeout_survive_the_round_trip` and
  `Saving_again_without_timeouts_clears_them`. A third-party store must keep both fields.
- The console's workflow editor has a timeout field on each step of a chain with a
  function step, and a run timeout field.

- A workflow run, resume or answer can be queued: `POST /api/workflows/{name}/run`,
  `POST /api/workflows/runs/{runId}/resume` and `POST /api/workflows/runs/{runId}/respond`
  accept `Prefer: respond-async` and answer `202 Accepted` with the run id
  (`AcceptedRunResponse`, now in the OpenAPI document and both generated clients). The
  caller is checked before the `202` as on the streamed call, the run's row is
  `Queued` until a worker starts it, and `POST /api/runs/{id}/cancel` cancels it from
  the queue. A queued run no longer depends on the connection, so a client that stops
  reading does not cancel it. The job runs under the new built-in key
  `JobHandlerKeys.WorkflowRun` (`tracon.workflow-run`), which no schedule can use.
- `Idempotency-Key` on the three workflow run endpoints, accepted only together with
  `Prefer: respond-async`; a key on a streamed call is refused with `400`.
- `TraconWorkflowOptions.ResumeInterruptedRuns` (off by default) and
  `MaxResumeAttempts` (default 1): a queued workflow run or a `tracon.workflow` batch
  item interrupted by a crash, a deploy or a graceful stop continues from the latest
  checkpoint in its chain when its job is leased again, as a new run whose
  `ContinuedFromRunId` names the interrupted one. The step that was running repeats.
  Turning it on without `EnableCheckpointing` fails at startup. A queued run's job gets
  `2 + MaxResumeAttempts` attempts while it is on: the job's last attempt never starts
  a continuation, because the worker fails a lease past the limit before the handler
  runs; it closes the chain instead. A batch job keeps its own attempt limit and needs
  `2 + MaxResumeAttempts` attempts to get every continuation.
- `RunQuery.ContinuedFromRunId` and `GET /api/runs?continuedFromRunId=` walk a
  continuation chain forward.
- A structured `tracon.workflow` batch item may name a `sessionId`: the run's execution
  session, which its `run.completed` webhook and its continuations carry. An agent batch
  item that names one fails alone.
- `RunStoreContract` adds
  `A_second_start_without_a_continuation_link_keeps_the_first_one`,
  `A_queued_workflow_row_keeps_its_workflow_session_and_attribution_when_it_starts`,
  `Query_filters_by_the_run_a_continuation_continues` and
  `Query_by_continuation_does_not_return_another_tenants_run`. `JobStoreContract` adds
  `A_pending_report_marks_the_item_and_counts_nothing` and
  `A_report_for_a_finished_item_changes_nothing`. A third-party store needs the first
  and the last of these: the second start of a run keeps a stored
  `ContinuedFromRunId`, and a report for a finished item is ignored.
- Named speech providers: `AddSpeechSynthesizer(name, factory)` and
  `AddSpeechTranscriber(name, factory)` register more text-to-speech and
  speech-to-text engines next to the default one, and
  `ISpeechProviderResolver` (registered by `AddTracon()`) returns one by name
  after the tenant's checks — for a workflow function node, for example.
  `SpeechProviderDescriptor` and `SpeechProviderKind` describe a registration. A
  name is 1 to 64 characters of `a-z`, `0-9`, `.`, `_` and `-`; a repeated name
  throws at setup.
- `GET /api/voice/providers` lists the registered speech providers (new in the
  OpenAPI document and both generated clients). `POST /api/voice/speak` takes an
  optional `provider` and `GET /api/voice/voices` an optional `?provider=`; an
  unknown name answers `400`, a request without a name when no default is
  registered `501`.
- Tenant credentials for speech providers: `ISpeechSynthesizer` and
  `ISpeechTranscriber` gain `SupportsTenantCredentials` (default `false`),
  `SpeechRequest` and `SpeechTranscriptionOptions` gain `Credential`, and
  `ISpeechSynthesizer` gains `ListVoicesWithCredentialAsync`, whose default
  refuses a credential. All are default interface members or new init
  properties, so an existing implementation keeps compiling.
- `SpeechAudio.ModelId` and `SpeechTranscript.ModelId` carry the model that did
  the work, and `IVoicePricingReader` gains `ForSynthesis(providerName, modelId,
  characters)` and `ForTranscription(providerName, modelId, duration)` (default
  `null`). A speech call is priced by the model the provider reports, then the
  one the request named; the built-in client reports its model.
- `IWorkflowRunner.ValidateResponseAsync`: checks an answer against the pending
  request before the stream opens. A default interface member, so an existing
  implementation keeps compiling.
- `IRetentionStore.ArchiveBatchAsync` reads one batch, hands it to the archive,
  and deletes exactly that batch. Its default implementation keeps the old
  two-call behavior so an existing store compiles, and can delete rows it did not
  archive — override it. `RetentionStoreContract` adds
  `Archive_batches_delete_only_the_rows_they_archived`,
  `A_failed_archive_write_deletes_nothing` and a
  `SeedOldRowAsync(tenantId, startedAt)` hook.
- `EvalCaseDraft.Parameters`: the parameter values a promoted run was bound
  with. `EvalStoreContract` adds
  `AddCaseAsync_stores_the_parameter_values_of_a_promoted_run`.
- `RunStoreContract.ClaimOrphanedRunsAsync_reports_the_kind_and_the_tree_position_on_the_claimed_record`:
  a custom `IRunStore` returns `Kind`, `ParentRunId` and `Depth` on a claimed
  record, because continuation decides on them.
- `WebhookEvalSummary` and `WebhookEventPayload.Eval`: the payload of the
  `eval.completed` webhook.
- `WebhookRunSummary.Kind`: `Agent` or `Workflow`, on every `run.*` webhook.
- `OpenAIProviderNames.SettingsPrefix` (`openai`) and
  `OpenAIProviderNames.SupportedSettings` (empty).
- `HarnessSettings.EnableWebSearch`: turns on the model provider's hosted web
  search for a harness agent.
- `TraconEndpointOptions.StreamKeepAliveInterval`: the longest a streaming
  endpoint stays silent before it writes an SSE comment. Default 15 seconds;
  keep it below the shortest idle timeout between the server and its readers,
  and below 30 seconds while the console is in use.
- `JobErrorCodes.AttemptsExhausted` (`tracon.job.attempts-exhausted`).
- `TraconChildRunTimeoutException` (error type `child_run_timeout`, class
  `Timeout`), with `AgentName` and `Timeout`.

- A harness loop can fail the run instead of returning a response no criterion
  accepted. `LoopSettings.OnExhausted` (the ceiling is reached while a
  criterion still asks for another iteration) and
  `LoopSettings.OnCriterionError` (a criterion throws) take a `LoopOutcome`:
  `ReturnLastResponse`, the default and today's behavior, or `FailRun`.
  Exhaustion fails with `TraconLoopUnsatisfiedException` (error type
  `loop_unsatisfied`, new class `RunErrorClass.LoopUnsatisfied = 15`); a
  criterion error fails with the criterion's own error. A workflow stops at
  that agent. With `OnExhausted = FailRun` the turn at the ceiling is
  evaluated before the run is failed - one more evaluation, which for
  `aiJudge` is one more judge call - and the `LoopIterationCompleted` event
  gains `failsRun`. JSON takes the names (`"onExhausted": "FailRun"`); an
  unknown name is refused with `400`. A run the loop fails keeps the usage
  and cost of every turn it ran.
- `TraconMcpOptions.StaleToolRetention`.
- `ILiveVoiceProvider.SupportsTenantCredentials` and
  `ILiveVoiceProvider.AttachSessionAsync(LiveVoiceAttachRequest)`, both with
  default implementations, plus `LiveVoiceCreateRequest.Credential` and
  `LiveVoiceAttachRequest`. A live voice provider that sets
  `SupportsTenantCredentials` receives the tenant's own key on both calls of
  a session; one that does not is refused for a tenant with its own binding.
- `ToolApprovalRule.SourceFingerprint`.
- A workflow can declare run parameters, and a run carries values to every
  agent step. `WorkflowDefinition.Parameters`, `WorkflowDescriptor.Parameters`,
  `WorkflowSaveRequest.Parameters`, `WorkflowRunRequest.Parameters`,
  `WorkflowRunHttpRequest.Parameters` and `GetRunParameters()` (an extension on
  `IWorkflowContext`, for a function node). A step receives the values its own
  schema names; an invalid value is a `400` before the stream opens, and a
  participant whose required parameter nothing supplies fails the run before
  its first model call. A resume or an answer to a waiting run reads the values
  back, and is refused when the workflow now declares parameters and the run
  recorded none.
- A queued agent run (`Prefer: respond-async`) accepts `parameters` and
  `documents`, and a batch item can be a structured object
  (`{"message", "parameters", "documents"}`) for `tracon.agent-batch` and
  `tracon.workflow`. `jobs.payload` and the item inputs are not
  content-protected and now hold these values in plain text.
- `RunInputRecord.Parameters`, `ProtectedColumn.RunInputParameters` (`10`) and
  a nullable `run_inputs.parameters` column on all three storage providers
  (PostgreSQL `0056`, SQL Server `0044`, SQLite `0043`). `null` means nothing
  was recorded and `{}` means the run had no values; the retention policy keeps
  the row of a run waiting for a human.
- `RunReplayRequest.Parameters`: values laid over the ones the source run was
  bound with.
- A workflow function can take settings, so one function serves several
  workflows with a different configuration in each.
  `AddWorkflowFunction<TInput, TOutput, TSettings>` (two overloads: a plain one
  and one that takes an `Action<WorkflowFunctionOptions>` for the description
  and the retry policy), `WorkflowNodeReference.Settings` (a JSON object, or
  `null`), `WorkflowFunctionDescriptor.SettingsType` and `SettingsSchema`,
  `WorkflowFunctionResponse.SettingsSchema` (`GET /api/workflows/functions`) and
  `TraconWorkflowOptions.MaxNodeSettingsLength` (16 KiB). A save reads the
  settings into `TSettings`: an unknown field, a missing `required` member, a
  value of the wrong type and a `null` where the member does not allow one are a
  `400` that names the node and the member, as are settings on an agent node, on
  a function that declares none, or that are not an object. The read repeats when
  a run starts, so settings saved against an older shape fail the run by name
  before any node runs. A change applies to the next run, and an older
  checkpoint stays usable. Settings are stored in the definition and the audit
  trail: never put a secret in them. The `settings` member of a stored node is
  also part of the workflow list and the generated clients.
- The console builds the chain of a `Sequential` workflow: add an agent or a
  function (from `GET /api/workflows/functions`), reorder, remove, and edit a
  function step's settings as JSON with the function's fields listed under it.
  The editor writes `nodes` when the chain holds a function and `agentNames`
  otherwise, tells you when a save changes that, and warns that a run waiting
  for input cannot be resumed after a change of pattern, steps or order.
  The server accepts both forms, so a definition saved over HTTP in the other
  form keeps loading.
- `AddLoopEvaluator(kind, Func<IServiceProvider, LoopEvaluator> factory)`: a loop
  stop criterion created from the application's root services. The factory runs
  once, on the first compilation of an agent that names the kind, so it can take
  `IAgentCatalog`; a factory that throws is not cached and fails that compilation
  with the kind named. Each `AddLoopEvaluator` overload has a variant with a
  `description`, which the console shows next to the kind.
- `GET /api/loop-criteria` (`LoopCriterionCatalogResponse`,
  `LoopCriterionKindResponse`, `LoopJudgeModelResponse`, in the OpenAPI document
  and both generated clients): the built-in and code-registered loop criterion
  kinds with their descriptions, and the `aiJudge` judge model's provider and
  model, or `null`. Reader role, `AgentsRead` scope. Listing runs no factory.
- The console's agent editor edits the harness loop: criteria (add, remove,
  reorder, per-kind fields), the iteration ceiling, the fresh-context switch and
  both outcomes. A kind the host does not list is kept and marked. The version
  diff shows the loop.
- A response the model stopped at its output token limit is now its own
  outcome. A structured (`Json` or `JsonSchema`) response fails the run with error
  type `output_truncated` and the new `RunErrorClass.OutputTruncated`
  (`TraconOutputTruncatedException` in-process); no structured-response repair
  turn runs, and the `StructuredResponseRejected` event carries
  `repairSkippedTruncated` when one was left. A plain-text response completes and
  the run writes a `tracon.output.truncated` event
  (`RunEventCustomTypes.OutputTruncated`). Only the turn that ends the run decides;
  a tool call cut off in an intermediate turn does not. The tokens of the cut-off
  call count in the run's usage and cost. The new enum member is in the OpenAPI
  document and both generated clients.
- Anthropic provider settings `anthropic.effort` (`output_config.effort`:
  `low`, `medium`, `high`, `xhigh`, `max`), `anthropic.thinking.mode` (`enabled`
  or `adaptive`), `anthropic.promptCaching.ttl` (`5m` or `1h`) and
  `anthropic.promptCaching.placement` (`request` or `system`, which marks the end
  of the agent's instructions so requests with different documents share the
  cached prefix). A wrong value, a cache setting without
  `anthropic.promptCaching = true`, and a thinking budget with `adaptive` mode are
  errors. Nothing changes for an agent that sets none of them.
- `ModelDescriptor.SupportsSampling`, read from a provider's `Models` catalog
  entry. When it is `false`, a definition that sets `Temperature` or `TopP` (on
  the binding or a fallback link's model) fails to compile, and
  `POST /api/agents/validate` reports `sampling_unsupported` at
  `model.temperature` or `model.topP`. `GET /api/models` returns
  `supportsSampling`; `null` means unknown and checks nothing.
- `POST /api/agents/validate` warns with `output_truncation_risk` when a binding
  leaves `MaxOutputTokens` empty, the provider sends a lower default limit, and the
  agent asks for a structured response or high reasoning effort. A provider tells
  its default through `ModelOutputLimit`, returned from the chat client's
  `GetService`; the Anthropic provider does.
- `ModelProviderSettingsContract.InvalidSettingValue` and the scenario
  `A_supported_setting_with_an_invalid_value_is_rejected`: a provider that
  declares a key with a closed set of values proves that a wrong value is
  rejected and named. It is skipped when the property is left `null`.
- A workflow function node can report what it spent beyond tokens. The new extension
  `IWorkflowContext.ReportUsageAsync(ToolCallUsage)` (in `Tracon.Workflows`) records one
  item: a text-to-speech character, a render second, a minute of audio. It returns
  `ValueTask<bool>` and does not throw except for a `null` argument; it returns `false`
  outside a Tracon workflow run, for an invalid item (an empty `Unit`, a negative quantity
  or amount, or a value beyond what its column holds: a unit of 64 characters, a currency
  of 16, a provider of 100, a model of 200, a quantity above 9,999,999,999, an amount
  above 1,000,000,000) and once the run holds 1,000 items. An item is written at once and
  is not cancelled with the run, so a cancelled or failed run keeps what its node had
  spent, and a retried node keeps the items of its failed attempts. The item names the
  node that reported it; a custom executor in a graph built in code reports with no
  node name. An item reported after the run closed (a node that outlived its timeout)
  stays in the run's detail and does not change the total, the quota entry or the webhook.
- A run has a non-token cost, a total of its own beside the token cost.
  `RunNonTokenCost` (`Amount`, `Currency`, `IsEstimated`, `UnsummedItemCount`) is on
  `RunRecord.NonTokenCost` (the run itself) and `RunRecord.TreeNonTokenCost` (the run and
  every run below it, the run counted once), and `RunCompletion.NonTokenCost` carries it
  to the store when a run closes. `null` means the run reported nothing, which is not
  zero; an `Amount` of `null` with a positive `UnsummedItemCount` means items were
  reported and none could be priced. One rule decides what adds: an item adds only when
  it has an amount in `Tracon:Pricing:Currency` (an item with no currency label is in it).
  Items with no amount, or in another currency, are listed and counted in
  `UnsummedItemCount`, never added or converted, and a quantity is never added across
  units. An estimated item adds and raises `IsEstimated`. Tracon never prices a node's
  work: the node reports the amount it computed. `RunSpend.Total(RunCost?, RunNonTokenCost?)`
  and `RunSpend.Total(RunTreeCost?, RunNonTokenCost?)` are the one place the token cost and
  the reported amount are added; amounts in two currencies are never added.
- `ToolCallUsage.Provider` and `ToolCallUsage.Model`, names for the reader of the record
  that take no part in a total. The built-in `speak`, `transcribe` and `generate_image`
  tools fill them. A tool still reports with `TraconToolUsage.Report`, and its measurement
  now also joins the run's non-token total the moment the tool reports it.
- `GET /api/runs/{runId}/usage` (Reader role, `runs:read` scope) lists the items a run's
  function nodes reported, in the order reported. It lists the run's own items, not its
  children's; a tool's measurement stays on `GET /api/runs/{runId}/tools`. An unknown run,
  another tenant's run and a denied run all answer the same `404`. `GET /api/runs` and
  `GET /api/runs/{runId}` carry `nonTokenCost` and `treeNonTokenCost`. All of it is new in
  the OpenAPI document and both generated clients (`TraconListRunNonTokenUsageAsync`,
  `RunNonTokenCost`, `NonTokenUsageRecord`).
- `NonTokenUsageRecord` and the `IRunStore` members `RecordNonTokenUsageAsync` and
  `ListNonTokenUsageAsync`. Three migrations add a `run_non_token_usage` table (its rows are
  deleted with their run), four snapshot columns on `runs` (`non_token_cost`,
  `non_token_currency`, `non_token_estimated`, `non_token_unsummed`) and `usage_provider` and
  `usage_model` on `tool_invocations`: PostgreSQL `0058`, SQL Server `0046` and SQLite
  `0045`. Existing rows keep `NULL`: nobody reported a number for them.
- The console shows a tool call's measurement (quantity and unit, the amount or
  "unpriced", "estimated", provider and model) and, for a run that reported anything, a
  "Non-token usage" panel ending in "Reported in this run", "Reported in the whole tree"
  and "N not added".
- The `tracon.recording.stage` tag has a new value, `non_token_usage`: an item a function
  node reported could not be recorded. Alert rules that list the stages need it.
- `Tracon.Testing.Contracts.Xunit`: `NonTokenUsageContract`, and new scenarios in
  `RunStoreContract` and `ToolInvocationContract` for the snapshot, the tree total and a
  measurement's provider and model.
- A stored workflow keeps its version history. Every save appends a version and a rollback
  appends the old content as a new one; nothing is rewritten. `GET /api/workflows/{name}/versions`
  (Reader) lists the full snapshots, newest first, `GET /api/workflows/{name}/versions/{a}/diff/{b}`
  returns two of them as `left` and `right`, and `POST /api/workflows/{name}/rollback`
  (Admin, body `WorkflowRollbackRequest`) rolls back. A rollback is judged like a save: a version
  that names a function that is no longer registered, settings that no longer fit, or an agent
  version that no longer exists answers `400` and writes nothing. An unknown version is `404`, a
  workflow defined in code is `409` (its versions read `404`). The audit trail records
  `workflow.rollback` with the version it came from and the one it wrote. A version number is
  never reused: deleting a workflow keeps its history and a workflow saved again under the same
  name continues the numbering. New in the OpenAPI document and both generated clients
  (`TraconListWorkflowVersionsAsync`, `TraconGetWorkflowVersionDiffAsync`,
  `TraconRollbackWorkflowAsync`, `WorkflowVersionDiffResponse`, `WorkflowRollbackRequest`).
- `IWorkflowDefinitionStore.GetVersionAsync`, `ListVersionsAsync` and `RollbackAsync`. Three
  migrations add the `workflow_definition_versions` table (no foreign key to `workflows`):
  PostgreSQL `0059`, SQL Server `0047` and SQLite `0046`. Each stored workflow starts its history
  at the version it has today; the versions it had before were never kept. A save writes the
  current row and its history entry in one transaction.
- A workflow run's row records the version of the definition it was compiled from
  (`RunRecord.AgentVersion` of the workflow's root row; `null` for a workflow defined in
  code and for a row written before this release). A resume or a response is stamped with the
  version it ran.
- `definitionVersion` on `POST /api/workflows/runs/{runId}/resume` and `.../respond`
  (`WorkflowResumeHttpRequest.DefinitionVersion`, `WorkflowRespondHttpRequest.DefinitionVersion`,
  `WorkflowResumeRequest.DefinitionVersion`, `WorkflowRespondRequest.DefinitionVersion`) names the
  stored version to continue with. A version the workflow does not have is `400` before a stream
  opens or a job is queued, and throws before any run row is opened when the engine is called directly; a run is never
  continued with the current definition in its place. A queued resume and a queued response carry it.
- `WorkflowNodeReference.AgentVersion` pins an agent step to one version of that agent. The step
  runs that version's instructions, model and tools while the agent is edited, and its child run
  row records the version. Only an agent node in the `nodes` form can pin; a function node, a
  value below 1, an agent defined in code and a version the agent does not have are refused with
  `400` when the workflow is saved and when it is compiled. The pin is not part of the step's
  identity, so changing it does not make a waiting run's checkpoint unusable. The agent's own
  sub-agents and skills still resolve their current version.
- The console lists a workflow's versions, compares two of them and rolls back, and an agent
  step in the chain editor can pin a version of a stored agent.
- `Tracon.Testing.Contracts.Xunit`: new scenarios in `WorkflowDefinitionStoreContract` for the
  history, the numbering after a delete, rollback, concurrent saves, tenant isolation, a pin's
  round trip and cancellation, and the optional `SupportsRawHistory`, `ExecuteRawAsync`,
  `QualifiedWorkflowHistoryTable` and `RawNowExpression` hooks a SQL provider overrides to prove
  that a failed history write leaves the current definition as it was.

### Changed

- The agent step of a workflow, in a stored chain and in a graph built in code, now asks the agent for its whole
  answer instead of a stream. The step never forwarded a delta to the workflow's feed, so the stream bought
  nothing, and the streaming path has no structured-response repair. **Behavior change:** a step whose model
  answers JSON that does not fit the agent's schema is asked again up to `Tracon:StructuredResponse:MaxRepairAttempts`
  (before, the broken answer reached the next node), and the step's own `runs` row has `IsStreaming = false` and a
  `message.completed` event beside the `message.delta` it already had. Its tokens, cost and input are recorded as
  before. A loop agent still hands the next node its final iteration only.

- A workflow function node no longer starts once the call tree's cost or time budget is spent.
  Until now the budget refused a model call and a new agent step but let a function node run
  and do its paid work (speech, a render, a GPU minute), and a chain of function nodes only
  never stopped at all. **Behavior change:** with `Tracon:AgentGraph:MaxTotalCost` or
  `Tracon:AgentGraph:MaxDuration` set, the next function node does not start once the tree has
  passed either; the run ends `Failed` with `run_budget_exceeded` (class `QuotaExceeded`), the
  message names the node and the setting to raise, and no later node runs. Each attempt of a
  retried node is checked, and the refusal is never retried, whatever the registered
  `IRunErrorClassifier` says. `MaxTotalTokens` does not stop a node (it is on by default and a
  function node spends no tokens), and a host that sets neither ceiling is not affected. A node
  that is already running is never stopped, so a tree can pass its ceiling by as much as its last
  node spends. A node that spends nothing and has to run afterwards, such as a step that stores
  what the budget has just paid for, sets the new `WorkflowFunctionOptions.StartsWhenBudgetIsSpent`
  to `true` in its registration; an operator cannot set it in a definition. A run built in code
  with `AddWorkflow` and its own executors is not gated: read
  `TraconRunContext.Current?.Budget` there.
- `POST /api/workflows/runs/{runId}/respond` changes in the default `Branch` mode too.
  The run an answer starts now has its row opened (`Running` for a streamed answer,
  `Queued` for a queued one) before the answer is recorded and before the stream starts,
  and the answer's record is written before the run is handed over. **Behavior change:**
  when the record cannot be written (`workflow_responses` unavailable), the answer is
  refused with `500` and the opened run is closed `Failed` with the error type
  `answer_not_recorded` and no events; before, the answer was not recorded at all. A run
  store that cannot open the row refuses the streamed answer with `500` too; before, the
  engine's run writer logged that failure and the run went on unrecorded. Every
  run an answer starts now carries `WorkflowResponseApplied` at sequence 1, so its later
  events are numbered one higher than before.
- **Behavior change:** the in-memory job store (the default `IJobStore`) refuses a job whose
  id is already queued, as the PostgreSQL, SQL Server and SQLite stores' primary key does;
  before, it replaced the queued job, which could set a leased job back to `Pending`. The
  `IJobStore.EnqueueAsync` documentation now states the refusal, and `JobStoreContract`
  checks it with a new case. A queued run whose enqueue is refused because its job is
  already there (another call wrote it) is no longer closed as `Failed`; the call answers
  with the job that is there.
- `AddWorkflow(builder, name, factory, string? description = null)` is now two overloads,
  `AddWorkflow(builder, name, factory)` and `AddWorkflow(builder, name, factory, string? description)`,
  beside the new one that takes `Action<WorkflowRegistrationOptions>`. Every call compiles
  as before except one that passes a literal `null` as the third argument, which is now
  ambiguous; leave the argument out instead.

- **Behavior change:** a configuration entry Tracon cannot read now stops the
  application at startup instead of being dropped without a word. Four settings
  change:
  - `Tracon:Quotas:ThresholdPercents` and `Tracon:Webhooks:RetryDelays`: an entry that
    is not a number (a `TimeSpan` for the delays), or that is zero or below, was
    skipped, so the list came out shorter than written. It now fails startup and the
    message names the key and quotes the entry (`ThresholdPercents[1] is '9O'`).
  - `Tracon:ContentProtection:Columns`: an entry that is not one `ProtectedColumn`
    name — a misspelling, an empty entry, an undefined number, or two names joined by
    a comma, which was read as a third column — was skipped, and the column you meant
    stayed in plain text. It now fails startup and the message quotes the entry.
  - `Tracon:ContentProtection:Keys`: an entry with an empty configuration key name was
    skipped. It now fails startup and the message names the key id.
  - `Tracon:ContentGuard:Pattern:MaskedPii`: one misspelled name (`"Emial,CreditCard"`)
    turned PII masking off for the whole list, and a number with an undefined bit was
    accepted. It now fails startup and the message quotes the value. An empty value
    still means no pattern.

  The `Columns` and `Keys` checks run while content protection is off too: an old
  encrypted row is still read through `Keys`. A value that code sets for the same
  member after binding replaces the configured one and clears the error. An undefined
  `ProtectedColumn` or `PiiPatterns` value set in code (for example
  `options.MaskedPii = (PiiPatterns)64` in `AddPatternContentGuard`) now fails startup
  as well.
- **Behavior change:** a workflow run that waits to be resumed keeps the definition version
  it recorded. Before, `resume` and `respond` compiled the current definition: an edit made
  while the run waited changed its settings, timeouts and parameter schema without notice, and a
  structural edit (a step added, removed or reordered, the pattern or the stored form changed)
  made the run impossible to resume. Now such an edit changes nothing for that run. To carry a run
  over a fix, name the edited version in `definitionVersion`; a version whose graph differs from
  the checkpoint's fails the run with "the graph's structure differs", as before. A run whose row
  recorded no version (written before this release) resumes with the current definition, and a
  resume of a workflow that was deleted is still refused.
- **Breaking for implementers (preview):** `IWorkflowDefinitionStore` has three more members
  (`GetVersionAsync`, `ListVersionsAsync`, `RollbackAsync`). A store of your own has to keep the
  history; a default implementation would have dropped every pinned step the first time the
  workflow was edited. The in-memory store and the three SQL stores implement them, and
  `WorkflowDefinitionStoreContract` runs against yours.
- The console writes the `nodes` form of a chain when it has a function node **or** a pinned
  agent step (it was: a function node). A chain of agents alone with no pin is still saved as
  `agentNames`. Pinning the first step of such a chain changes the stored form, which is a graph
  change: the editor warns, and a run that waits keeps resuming the version it recorded.

- **Behavior change:** skill script results read differently. A timed-out script now
  reports `The script timed out and was stopped.` (was `… and the process tree was
  terminated.`); a script whose executor did not return within `Timeout` plus five
  seconds reports that it may still be running, and its tool call error is `Timed out;
  the script executor did not return in time.` The truncation notice is now one line at
  the end of the result, `[Tracon: output truncated at the N-byte limit per stream.]`,
  added only by the runner, which also caps each stream again. An executor that throws
  fails the call with only the exception type in the tool call record and the model's
  view; the message goes to the server log.
- **Behavior change:** `TraconSkillScriptOptions.MaxScriptContentLength` now limits a
  script file under `SkillRoots` too. A file larger than the limit, an empty file, or
  anything that is not a regular file (a FIFO, a link to a device) is refused from its
  metadata before it is opened and is written to the audit trail as `script.denied`.
  Before, a FIFO blocked the call while it held a concurrency slot, and a link to
  `/dev/zero` was read without end. A stored script whose name is not a plain file name
  is now refused the same way, before the `script.run` entry.
- **Behavior change:** `TraconSkillScriptOptions.Timeout` accepts at most about 49.7 days
  minus five seconds; a larger value fails at startup, because the runner's wait limit
  adds five seconds to it.
- `Tracon.Testing.Contracts.Xunit`: `ModelProviderSettingsContract`'s invalid-value
  case now also fails when the refusal message repeats a text `InvalidSettingValue`.
  **Behavior change:** a provider that echoes the rejected value fails the case;
  name the key and the accepted values instead.
- `ISpeechProviderResolver` gains `GetDialogueSynthesizerAsync`. The member has no
  default implementation: a resolver of your own must implement the dialogue gate.
- **Behavior change:** `POST /api/jobs/{id}/cancel` now reaches a running handler. The
  worker reads each running job's status every `Tracon:Scheduling:PollInterval` and
  cancels the handler's token when it finds the job cancelled or gone; before, a running
  job ran on until its handler called `JobContext.IsCancelledAsync`. This costs one store
  read per running job per poll interval. A job cancelled this way stays `Cancelled`.
- **Source break:** `builder.AddWorkflowFunction<TInput, TOutput>(name, factory, null)`
  no longer compiles (`CS0121`): a `null` third argument fits both the description
  parameter and the new `Action<WorkflowFunctionOptions>` overload. Name the argument
  (`description: null`) or leave it out.

- The generated C# client `TraconApiClient` changes three method signatures.
  `TraconListRunsAsync` gains a `continuedFromRunId` parameter before `skip` and
  `take`, `TraconVoiceListAsync` gains a `provider` parameter and
  `TraconEraseDataSubjectAsync` a `force` parameter before the cancellation token.
  The new parameters are optional, so a call that names its arguments compiles
  unchanged. A call that passes `skip`, `take` or the
  cancellation token by position no longer compiles; name the argument. Code
  compiled against the previous package must be rebuilt.
- **Behavior change:** the streamed workflow endpoints now check their input
  before the stream opens. `POST /api/workflows/{name}/run` with an invalid
  `sessionId`, `resume` of an unknown run or checkpoint, and `respond` to a run
  that does not wait for input answered `200` and reported the error inside the
  event stream; an unknown checkpoint also opened a new `Failed` run row. They
  now answer `400` (invalid session id, unknown checkpoint, a run that does not
  wait) or `404` (unknown run, or a run of another tenant) as problem details, and
  open no run.
- **Behavior change:** the names `functions` (workflows) and `handler-keys`
  (schedules) are reserved. `GET /api/workflows/functions` and
  `GET /api/schedules/handler-keys` are matched before `{name}`, so a definition
  saved under one of these names could never be read back. Saving one now answers
  `400`, and `AddWorkflow` throws `ArgumentException`. The check ignores case.
- The console's tenant provider panel offers speech providers next to the model
  providers, by the provider name a policy and a binding use. A name saved in a
  policy that no provider reports any more stays listed and can be removed;
  before, it was invisible and sent back on every save.
- `IWorkflowFunctionCatalog` gains `ValidateSettings(string name, JsonElement? settings)`,
  which returns a message that names the function and the problem, or `null`. An
  implementation of the interface outside Tracon must add it; the registry
  `AddWorkflowFunction` builds is the only implementation Tracon ships.
- `Tracon.Testing.Contracts.Xunit` adds two `WorkflowDefinitionStoreContract`
  cases: a function node's `Settings` survive the round trip, and saving the
  definition again without them clears them. A custom `IWorkflowDefinitionStore`
  that rebuilds a node from its own columns and drops the field now fails them.
- The generated C# client documents the 41 nullable object properties whose
  description was lost on the way from the OpenAPI document (for example
  `AgentDefinition.Harness`).
- Every endpoint that starts a run now refuses an attribution that breaks a
  label limit with `400` before the run starts, as the agent run endpoint
  already did: workflow run, resume and respond, run replay, the inbound
  trigger endpoint, and `/v1/chat/completions` and `/v1/responses` (in the
  OpenAI error shape, `type: invalid_run_attribution`). These endpoints
  started the run with no user and no labels, and answered `200`.
- A run that spends tokens on more than one model (a compaction summarizer or
  an `aiJudge` judge on a model other than the agent's) prices each model's
  share at that model's price, and `cost` is the sum. The three
  `*PricePerMillionTokens` fields of such a run are `null`: one rate cannot
  describe the total. A model with no price adds nothing to the cost and is not
  priced at the agent's rate. The cost is `Unknown` only when no model of the
  run has a price. `POST /api/stats/recalculate-costs` does not re-price such a
  run when any of its models had a price. A run whose summarizer or judge runs
  on the agent's own model is unchanged.
- `UseVoice()` and `UseOpenAILive()` now validate their settings when the
  application starts. Both validators already said so, but neither registration
  asked for it, so an invalid value — a missing ElevenLabs key, a headerless
  `OutputFormat`, a zero `MaxAppendCharacters`, a missing OpenAI key — surfaced at
  the first voice request or live session. A host registered with such a value
  now fails at startup, and the message names the setting.
- The OpenAI provider now rejects every `ModelBinding.ProviderSettings` key, as
  Azure OpenAI already did. The rule covers `openai`, `openai-responses` and
  every `UseOpenAICompatible()` registration; their settings prefix is `openai`
  (`OpenAIProviderNames.SettingsPrefix`) and `OpenAIProviderNames.SupportedSettings`
  is empty. Before, the provider never read the dictionary, so a key, for example
  `anthropic.promptCaching` left over after a switch from Anthropic, was ignored
  silently: the agent saved and ran without the behavior its author wrote. Now
  `POST /api/agents/validate` reports `invalid_setting` at
  `model.providerSettings`, saving the definition returns `400`, and a stored or
  code-defined agent with such a key fails compilation. Remove the key with
  `PUT /api/agents/{name}` or in code. The console does not edit
  `providerSettings` and keeps the stored value, so a console save of such an
  agent fails until the key is removed through the API.
- `ModelProviderSettingsContract.SupportedSetting` (Tracon.Testing.Contracts.Xunit)
  is now `virtual` and returns `KeyValuePair<string, JsonElement>?`, default
  `null`. Derive the contract for every provider; a provider that supports no
  key leaves it `null`, and the two scenarios that need an accepted key report as
  skipped. An existing override fails with `CS0508`; add `?` to its return type.
- A harness agent no longer gets the provider's hosted web search by default.
  Set `HarnessSettings.EnableWebSearch` to turn it on; the search runs at the
  provider and is billed by it, and the Chat Completions surface accepts it
  only for search models. A definition that sets both `EnableWebSearch` and
  `DisableWebSearch` is refused when it is compiled. The console's harness
  section shows "Enable web search" in place of "Disable web search".
- A failed workflow run's `error.type` is the same stable identity an agent
  run records - `loop_unsatisfied`, `run_budget_exceeded`, `upstream_error` -
  instead of the exception's CLR name, and the run now carries an error class
  and fingerprint. A consumer that matched a CLR name such as
  `Tracon.TraconLoopUnsatisfiedException` on a workflow row matches the
  identity instead.
- A non-streaming harness loop returns the final iteration's answer; its usage
  stays the sum of every iteration. A streaming loop still streams every
  iteration. Each iteration remains on the run as a `LoopIterationCompleted`
  event.
- A code workflow built with `GetWorkflowAgent` fails at a step that cannot
  answer, as the defined workflows do (see Fixed).
- A job's lease is renewed at a third of `Scheduling:LeaseDuration` instead of
  half, so the longest accepted lease is about 149 days.
- `IAgentDecorator.Decorate` receives the descriptor of the definition version
  the agent was compiled from - the pinned version on a pinned resolve.
- `Tracon.Testing.Contracts.Xunit` adds two `JobStoreContract` cases:
  `CompleteAsync` and `ReleaseForRetryAsync` leave a cancelled or finished job
  unchanged. A custom `IJobStore` that overwrites a final status now fails
  them.

- `CompiledAgentCache` holds one entry per tenant, agent name, definition and
  culture. A compile under a new dependency fingerprint (skills, egress policy,
  MCP tool bindings) replaces the entry instead of adding one, so the cache no
  longer grows when a remote server edits its tools; `Count` counts these
  entries.
- The `AddGeneratedTools()` extension that the `[TraconTool]` generator writes
  into your assembly is now `internal`. It was `public`, so a host that
  referenced a class library with tools saw the library's copy next to its
  own, and `AddGeneratedTools()` failed with `CS0121` (or with `TRC0005` in a
  host without tools). A library hands its tools to a host through its own
  public extension that calls `AddGeneratedTools()` from inside; a host that
  called a library's generated extension directly calls that library
  extension instead. The `TRC0005` message now says so.
- `Tracon.Testing.Contracts.Xunit` adds two `ToolApprovalRuleStoreContract`
  cases: `SourceFingerprint` round-trips, and two rules that differ only in it
  are two rules. A custom `IToolApprovalRuleStore` that drops the field or
  leaves it out of the rule's identity now fails them.
- `Tracon.Testing.Contracts.Xunit` adds three store contract cases.
  `ExperimentStoreContract` requires that `SaveAsync` keep the canary policy of
  a draft and never write one itself. `WebhookStoreContract` requires that
  `SaveSubscriptionAsync` write the failure count the subscription carries. A
  custom store that does otherwise now fails them.
- **A replay, an automatic continuation and a resume after a tool approval no
  longer refuse an agent that declares parameters.** They bind the values the
  source run recorded (a replay request can change some of them) and refuse a
  source that recorded none. Before, they refused every such agent. If you
  upgrade with an approval pending on a queued run of a parameterized agent
  that predates parameter recording, the decision cannot be applied and says so.
- The batch item rule changed: an item that is a JSON object with a string
  `message` member is now read as a structured item instead of as plain text.
  A text item whose content is such an object is the one ambiguity; the stored
  item keeps no type. A malformed structured item fails alone, and the schedule
  endpoints refuse it when it is saved or triggered. A schedule you saved
  before this release that holds such an item with a member the shape does not
  name (`{"message": "...", "user": "bob"}`) is not checked again; its item
  fails on the next run instead of running as text.
- An inbound trigger that targets a workflow now stores the sender's text as
  `{"message": "<text>"}`. The body of a webhook is not yours: read as a batch
  item, a body such as `{"message": "...", "parameters": {...}}` would have let
  the sender choose the workflow's parameter values. The job item's input shows
  the wrapped text, and the run still gets the body as its message.
- Online evaluation and `POST /api/runs/{id}/judge` skip a run whose recorded
  input has no messages, as they skip a run with no recorded input. A workflow
  run that declares parameters now has such a row (it holds the values).
- `GET /api/runs/{id}/input` answers `200` with an empty message list for a
  workflow run that recorded parameters; it answered `404` before. The values
  are not returned there. A replay of a workflow run answers `400` and points
  to resume.
- `POST /api/agents/validate` reports every loop problem with its own code
  (`loop_criteria_empty`, `loop_max_iterations_invalid`, `loop_outcome_invalid`,
  `loop_criterion_kind_missing`, `loop_criterion_unknown`, `loop_marker_missing`,
  `loop_judge_criteria_missing`, `loop_judge_unconfigured`,
  `loop_judge_unavailable`) and the field's path, for example
  `harness.loop.criteria[1].marker`. Before, it reported the first loop problem
  only, as a path-less `compilation_error`. Saving such a definition returns `400`
  with every loop message, and a compile error lists them all.
- An `aiJudge` loop criterion with a blank entry in `judgeCriteria` is now
  refused, with `loop_judge_criteria_missing` at the entry's path
  (`harness.loop.criteria[i].judgeCriteria[j]`). Before, such a definition
  compiled, and the judge received a criterion with no text to check. Remove the
  blank entries; the console drops them when you leave the field.
- A structured response cut off at the output limit no longer completes with a
  partial JSON document (validation off) or fails as `StructuredResponseInvalid`
  after spending every repair turn on the same limit (validation on); it fails
  once as `OutputTruncated`. A dashboard or alert rule that counted these runs
  under `StructuredResponseInvalid` needs the new class.
- Online evaluation does not retry a judge whose model answer was cut off at
  the output limit. The item fails with `judge_failed` on the first attempt, as
  for a permanent `4xx`; before, the job sent the same request with the same
  limit until its attempts ran out. Raise the judge binding's `MaxOutputTokens`.
- **Source break:** `IRunStore` gains two members, `RecordNonTokenUsageAsync(NonTokenUsageRecord,
  CancellationToken)` and `ListNonTokenUsageAsync(Guid, CancellationToken)`. They have no
  default implementation, so a custom `IRunStore` does not compile until it adds both.
  A store must also keep `RunCompletion.NonTokenCost` on the run and return it, with the
  tree total, as `RunRecord.NonTokenCost` and `TreeNonTokenCost`. Derive the new
  `NonTokenUsageContract` beside `RunStoreContract` to prove it. The shipped stores
  implement both members; only a store of your own needs the change.
- **Behavior change:** `WebhookRunSummary.Cost` on `run.completed` and `run.failed` now
  means the token cost and the amount the run reported beyond tokens, together. It already
  said "the total amount"; a run that reported nothing sends the same number as before.
  The new `WebhookRunSummary.NonTokenCost` is the reported part, absent when nothing was
  reported, so the token part is `Cost - NonTokenCost` whenever both are in the same
  currency. When a tree's token cost and its reported amount are priced in different
  currencies, `Cost` stays the token cost alone and `NonTokenCost` is still given. A
  consumer that read `Cost` as tokens only should subtract it.
- **Behavior change:** the amounts a run reported beyond tokens count against the
  tree budget (`Tracon:AgentGraph:MaxTotalCost`), a tenant's cost quota and the cost in
  both webhooks. An amount that adds is recorded into the budget the moment it is
  reported, so the tree's next model call is refused once the ceiling is passed, and the
  quota entry of an agent root and of a workflow root includes it. A tool's measurement
  joins the same total. A run that reports nothing is unaffected. Still token-only on
  purpose: `GET /api/stats`, the dashboard, the `tracon.run.cost` metric, the comparison
  of two runs and the console's Tools screen. A quota has no limit on a unit such as
  characters. The same ceiling also stops a function node from starting (see the entry that begins
  "A workflow function node no longer starts" at the top of this section).

## [1.0.0-preview.3] - 2026-09-24

The first security release. It closes the tenant-boundary and
credential-exposure defects of the earlier previews listed under Security,
and it changes the public API: every removed or changed type is named below.
Read Security and Changed before you upgrade.

### Security

Every change below except the audit trail one can refuse a request or a
record that a running setup accepted before. Each refusal names what to
change.

- A stored record may name only a configuration key inside its own tenant.
  The allowed prefix is one per installation, so a record of one tenant could
  name another tenant's key and point it at an address it controls. A
  non-default tenant now names keys under `{prefix}{tenant}:` (for tenant
  `acme`, `Tracon:McpSecrets:acme:GithubToken`); a flat name directly under the
  prefix belongs to the default tenant, so a single-tenant installation changes
  nothing. The rule covers MCP servers, tenant provider bindings, webhook
  subscriptions and inbound triggers, where the record is saved (`400`) and
  where its value is resolved. Move an out-of-tenant name under the tenant's
  segment.
- `/api/tenants/{tenantId}/providers`, `/api/tenants/{tenantId}/egress` and the
  tenant records (`/api/tenants`) act on a tenant other than the caller's own
  only with platform authority: an API key that also carries `PlatformAdmin`,
  the static `AuthToken`, or — for a claims principal while multi-tenancy is
  on — the new `TraconPolicies.PlatformAdmin` policy. A missing registration of
  that policy denies (`403`). Before, a key bound to one tenant with
  `SecurityAdmin`, or a claims-based Admin of one tenant, could rewrite another
  tenant's provider binding.
- With `AllowRemoteAccess` on and neither `AuthToken` nor an authorization
  policy configured, an anonymous remote request now returns `401`; API keys
  keep working. A request that still carries `X-Forwarded-For`, `Forwarded` or
  `X-Real-IP` counts as remote, so a reverse proxy on the same machine no longer
  makes every caller look local. Without a token or a policy, an anonymous
  request with a non-loopback `Host` or `Origin` returns `403`, which blocks DNS
  rebinding and cross-site requests; the voice WebSocket follows the same rule.
- Creating an API key that carries the `PlatformAdmin` scope now needs the same
  platform authority as acting on another tenant. Before, a claims-based Admin
  of one tenant, without the `TraconPolicies.PlatformAdmin` policy, could create
  such a key and use it to reach other tenants. An API key can still only
  create scopes it carries itself.
- `GET /api/mcp-servers` and the `PUT /api/mcp-servers/{name}` response no
  longer return stored extra header values: every header keeps its name and
  carries the value `***`. Before, any `Reader` or `AgentsRead` API key could
  read a header value such as an API key and call the MCP server directly, past
  the tool approval gate. Webhook subscriptions (`GET /api/webhooks`,
  `GET /api/webhooks/{name}` and the `PUT` response) follow the same rule. The
  stored value does not change and is still sent to the target.
- The MCP server audit trail records header names only. The values of headers
  whose names the secret filter does not recognize, such as `Cookie` or
  `Ocp-Apim-Subscription-Key`, no longer enter the audit log as plain text.
- A script grant now pins the content it was given for. A stored script, and a
  script of a skill registered in code, runs only while its content still has
  the hash the grant carries; a change stops it until it is granted again. A
  grant without a script name pins the whole script set, so adding, removing or
  changing any script stops them all. **An existing grant pins nothing and no
  longer authorizes a stored or code script: grant each one again.** Read
  `scripts[].contentHash` or `scriptSetHash` from `GET /api/skills/{name}` and
  send it as `expectedContentHash` to `POST /api/skill-script-grants` (missing
  or malformed `400`, unknown script `404`, changed content `409`). Scripts
  read from disk are not pinned and keep working; keep their directories
  read-only. Before, an administrator who could write skills could replace a
  script's content after a security administrator had approved it, and the old
  grant kept authorizing the new code.
- In a multi-tenant host, granting a stored script needs platform authority
  (an API key that also carries `PlatformAdmin`, the static `AuthToken`, or the
  `TraconPolicies.PlatformAdmin` policy; `403` otherwise). The script runs
  under the server's own operating-system identity and can read other tenants'
  data, so the grant is an installation decision, not a tenant's.
- A store of your own must keep `SkillScriptGrant.ContentHash`. A store that
  drops it fails the new `SkillScriptGrantContract` cases, and its grants
  refuse every stored script.
- A credential header of an MCP server or a webhook subscription is declared
  by configuration key name in the new `headerConfigurationKeys`, and a save
  whose plain `headers` carry a credential-looking name (`Authorization`,
  `Cookie`, a name containing `api-key`, `token`, `password` or `secret`, or a
  name ending in `-key`) returns `400`. The detail names the header and the new
  field and never repeats the value. Before, `Authorization` was the only
  header with a key reference, and `X-Api-Key` or `Ocp-Apim-Subscription-Key`
  was stored in the database as plain text. A stored row keeps working and is
  still sent; each connection or delivery logs a warning that names the header.
  Every key name follows the prefix and tenant rules above, on save (`400`) and
  again before each connection or delivery: an MCP server whose map names
  another tenant's key does not connect, and such a webhook delivery is dropped.
- A header name may appear only once across `headers` and
  `headerConfigurationKeys`, compared without regard to case, and must be a
  valid HTTP field name (`400` otherwise). Turning OAuth on for an MCP server
  whose kept plain `headers` still carry `Authorization` returns `400`: the MCP
  client skips its bearer token while that header is present. A webhook's two maps together may
  carry at most `Tracon:Webhooks:MaxExtraHeaders` entries (`400` instead of
  being cut at delivery), and `headerConfigurationKeys` may not name an
  `X-Tracon-*` header.
- `PUT /api/mcp-servers/{name}` and `PUT /api/webhooks/{name}` keep a stored
  header map when the request leaves it out or sends `null`; `{}` removes it.
  Saving from the admin UI therefore keeps the headers. The side effect: a save
  that changes only the address sends the kept headers, and the credential
  values they resolve, to the new address; the server logs a warning with the
  header names. Send the maps, or `{}`, in the same save when an address moves.
- An `OperationCanceledException` that an `IRunAuthorizationHandler` throws,
  but that the request itself did not cause (for example, an `HttpClient`
  timeout inside the handler), is now a failed check. A single resource answers
  the same `404` as a missing one. Before, it answered `500`, which revealed
  that the resource exists.

### Added

- `HeaderConfigurationKeys` on `McpServerDefinition`, `McpServerRequest`,
  `WebhookSubscription` and `WebhookSaveRequest`: a map from a header name to
  the configuration key its value is read from. The value is resolved on each
  connection or delivery and never stored; a response returns the map as
  stored. The `mcp_servers` and `webhook_subscriptions` tables gain a
  `header_configuration_keys` column (migration `0054` PostgreSQL, `0042` SQL
  Server, `0041` SQLite); existing rows read an empty map.
- `McpServerStoreContract.Header_configuration_keys_are_preserved`,
  `WebhookStoreContract.Header_configuration_keys_are_preserved` and
  `WebhookStoreContract.Header_names_that_differ_only_in_case_do_not_fail_the_save`.
  A store of your own must persist the new field and return it from the save
  as well as from a read.

### Fixed

- `Tracon.UI` now carries the notices of the third-party code in its embedded
  console: React, React DOM, `scheduler`, TanStack Query, `openapi-fetch`, and
  Tailwind CSS, all MIT. `THIRD-PARTY-NOTICES.txt` ships at the package root and
  inside `Tracon.UI.dll`. Before, the package redistributed that code without
  them.
- A webhook subscription whose headers differ only in case (`X-A` and `x-a`)
  no longer fails the SQL save with `500`, and such an MCP server no longer
  fails to connect.
- The MCP OAuth authorization flow now sends the same headers as every other
  connection to the server, including the ones resolved from configuration.
- A header that the MCP transport cannot add (a content header such as
  `Content-Type`, or a value with a line break) is left out with a warning.
  Before, the transport's exception carried the header value into the log.
- The `TRC0201` analyzer names the header for a literal secret in a header
  dictionary (`McpServerDefinition.Headers["X-Api-Key"]`) and points at
  `HeaderConfigurationKeys`.
- A slow or unresponsive database no longer blocks the metrics collection
  thread while the quota or queue-depth gauge refreshes. Before, this delayed
  the export of every other instrument of the meter provider.
- The quota threshold notification cache in `QuotaEnforcer` no longer grows for
  the life of the process. Entries of closed quota periods are now dropped.
- A failed or cancelled durable threshold claim no longer keeps a quota
  threshold notification silent until the end of the period. The next run in
  the same period retries the claim.
- The quota admission check, the threshold accounting, the quota gauge and
  `GET /api/quotas/usage` now read only the counters of the current periods.
  Before, every read returned the tenant's whole usage history, twice per run,
  and that history only grows.
- `GET /api/models/health` no longer fails for every provider when one
  provider's health check throws. The failing provider is reported `Unhealthy`
  with the exception type in `detail` (`The health check failed (...)`), and the
  exception is logged at Warning level. The background health refresh also
  continues past that provider.
- An Azure OpenAI `CredentialFactory` credential that throws while it gets a
  token (for example `DefaultAzureCredential` without an Azure sign-in) now
  reports `Unhealthy` with `Credential error (<exception type>)` and logs the
  exception, instead of escaping the health check.
- `UseAzureOpenAI(IConfiguration)` now binds a relative `Endpoint` and a
  `Models` entry without a `Name`, so start-up validation rejects them with the
  specific message, the same as the other three providers. Before, a relative
  endpoint was reported as missing and a nameless entry was silently dropped.
  An application that relied on the silent drop now fails at start-up.
- The out-of-catalog log entry of an `UseOpenAICompatible()` provider now names
  `OpenAIProviderOptions.Models` instead of the `Tracon:Providers:OpenAI`
  section, which that provider does not read.
- Two approval rules whose argument conditions differ are no longer merged
  into one by the SQL stores when a condition path carries the U+001E or
  U+001F control character. Before, saving the second rule returned the first
  one unchanged. Existing rules keep their stored fingerprint; no migration
  runs.
- The in-memory approval rule store now treats a list value that differs only
  in whitespace (`["eu", "us"]` and `["eu","us"]`) as the same condition, the
  same as the SQL stores. Before, it kept two rules.

### Removed

These public types are now `internal`. None is part of a seam you implement
or a call you make: the same behavior is reached through the public
registration methods, options, and interfaces. The API is not frozen in the
preview line, and the counts below are types, not members.

- `Tracon.PostgreSql`, `Tracon.SqlServer`, `Tracon.Sqlite`: `MigrationRunner`.
  It existed once in each provider package under the same name, so an
  application that referenced two providers could not name it (`CS0433`).
  Resolve `IMigrationApplier` to apply migrations and
  `ISqlPersistenceDiagnostics` for the migration snapshot; both resolve to the
  same runner. The `tracon migrate` command is unchanged.
- `Tracon.Anthropic`, `Tracon.Azure`, `Tracon.Google`, `Tracon.OpenAI`:
  `AnthropicChatClientFactory`, `AnthropicModelCatalog`,
  `AzureOpenAIChatClientFactory`, `AzureOpenAIModelCatalog`,
  `GoogleChatClientFactory`, `GoogleModelCatalog`, `OpenAIChatClientFactory`,
  `OpenAIModelCatalog`, and `OpenAIApiSurface`. The `Use*` registration methods and the `*ProviderOptions` types are the
  configuration surface; a factory created through `FromClient` could not be
  plugged into a registered provider anyway.
- `Tracon.Abstractions` (11): `ChatHistoryState`, `ExperimentAssignment`,
  `JobPayload`, `ReplayToolMismatchException`, `RunAttributionReader`,
  `SafeErrorText`, `SchemaReadyGate`, `ToolArgumentConditionLimits`,
  `TraconSessionStateKeys`, `WebhookEventPayloadJsonContext`, and
  `WorkflowCheckpointState`. A store's checkpoint listing still returns an empty
  JSON object (`{}`) as `State`; the documentation of `IWorkflowCheckpointStore`
  now says so.
- `Tracon.Core` (69): `AgentCallGraph`, `AgentCallGraphProblem`,
  `AgentSessionIdentity`, `AttachmentTypeGuard`, `AttachmentUriReference`,
  `AttachmentValidationResult`, `AuditActorContext`, `AuditChainHasher`,
  `AuditChainWalker`, `AuditPayload`, `AuditRecorder`, `AuditSecretFilter`,
  `AuthorizingAIFunction`, `CanaryEvaluator`, `ChildRunApproval`,
  `CodeAgentRegistration`, `ConfigurationKeyGuard`, `CronExpression`,
  `DefaultProviderRetryClassifier`, `DocumentAttachmentSummary`,
  `DocumentChannelMessageBuilder`, `EgressAddressPolicy`,
  `EgressAddressValidator`, `EgressAddressVerdict`, `EgressSocketGuard`,
  `InMemoryWorkflowCheckpointStore`, `InboundTriggerDispatchResult`,
  `InboundTriggerOutcome`, `InboundTriggerRateLimiter`,
  `InboundTriggerSecretResolver`, `InboundTriggerValidatedRequest`,
  `InboundTriggerValidationResult`, `InstructionCultureResolver`,
  `InstructionParameterBinder`, `OnlineEvalSummaryService`,
  `ProviderCredentialClientCache`, `QuotaPeriodCalculator`,
  `ResolvedRetentionPolicy`, `RetentionExecutor`, `RetentionPolicyResolver`,
  `RunPromotionOutcome`, `RunPromotionStatus`, `RunReplayOutcome`,
  `RunReplayPreparation`, `SessionBranchOutcome`, `SessionBranchStatus`,
  `SkillScriptExecutionResult`, `SkillScriptNaming`, `StateGenerationCount`,
  `StatePreflight`, `StatePreflightReport`, `StateSampleFailure`, `TextChunker`,
  `TextTrimming`, `ToolApprovalPolicyRegistration`,
  `ToolApprovalPolicyRegistry`, `ToolApprovalRuleEvaluator`,
  `TraconEvalCheckRegistration`, `TruncatingAIFunction`, `ValidatingAIFunction`,
  `VoiceAudioFormats`, `VoiceConnectionLease`, `VoiceConnectionLimiter`,
  `VoiceConversationProtocol`, `VoiceConversationRequest`, `WebhookHttpClient`,
  `WebhookUrlValidator`, `WebhookUrlVerdict`, `WorkflowDefinitionValidator`.
- `Tracon.Voice`: `VoiceProviderNames`. The provider value stays the plain
  string `elevenlabs`.
- `Tracon.Abstractions` (3 more): `QuotaDecision`, `QuotaThresholdCrossing`,
  and `SqlPersistenceRegistrationMarker`. Only the SQL provider packages
  register the marker; a marker registered by other code made background
  services and approval requests wait for a migration that never ran.
- `Tracon.Core` (16 more): `AgentSkillCatalog`, `CallableAgentResolver`,
  `ContentGuardPipeline`, `ModelProviderCircuitBreaker`,
  `ModelProviderHealthCache`, `ProviderConcurrencyLimiter`, `QuotaEnforcer`,
  `RunSampleRequest`, `RunSampler`, `RunTraceCollector`,
  `SandboxedSkillScriptRunner`, `SkillScriptSupport`,
  `TenantProviderCredentialResolver`, `ToolApprovalPresenterRunner`,
  `TraconLoopEvaluatorRegistration`, and `TraconMetrics`. Metrics stay
  available through the `TraconDiagnostics.MeterName` meter, loop evaluators
  through `AddLoopEvaluator`, and quotas through `TraconQuotaOptions` and the
  quota endpoints.
- The public constructors of the service types that the container or the run
  pipeline builds are now `internal`: `RunRecordingAgent`,
  `AgentDefinitionCompiler`, `TraconDiagnosticsCollector`,
  `ModelProviderRegistry`, `SandboxedSkillScriptRunner`, `ChildAgentInvoker`,
  `ContentGuardPipeline`, `RunEventWriter`, `AgentSessionManager`,
  `QuotaEnforcer`, `ModelProviderHealthCache`, `RunSampler`,
  `SkillScriptSupport`, `ModelProviderCircuitBreaker`, and `TraconMetrics`.
  Each took optional parameters, so a new dependency after `1.0.0` would have
  needed one more overload. Resolve the service that `AddTracon()` registers:

  ```csharp
  // Before (1.0.0-preview.1 / preview.2)
  var registry = new ModelProviderRegistry([provider]);

  // After: resolve the service Tracon registers
  var services = new ServiceCollection();
  services.AddTracon().AddModelProvider(provider);
  using var serviceProvider = services.BuildServiceProvider();
  var registry = serviceProvider.GetRequiredService<IModelProviderRegistry>();
  ```

  `RunRecordingAgent` wraps every agent that `IAgentCatalog.ResolveAsync`
  returns, and `ChildAgentInvoker` wraps each callable agent of a compiled
  definition. The run writer's lifecycle methods
  (`RunEventWriter.StartAsync`, `RunEventWriter.CompleteAsync`,
  `RunEventWriter.RecordToolInvocationAsync` and
  `RunEventWriter.CompleteLateToolInvocationAsync`) are now `internal` too:
  code inside a run reads the writer from `TraconRunContext.Current` and keeps
  `AppendAsync` and the read-only properties.

### Changed

- `Tracon.AspNetCore` now depends on exact versions of its five pre-release
  packages: `Microsoft.Agents.AI.Hosting`, `.Hosting.A2A`, `.Hosting.AspNetCore`,
  `.Hosting.OpenAI`, and `A2A.AspNetCore`. Before, each was a lower bound, so a
  newer Hosting preview restored without a warning and failed at run time: in
  `1.22.0-preview`, `Microsoft.Agents.AI.Hosting.AgentSessionStore` moved out of
  the Hosting assembly (`TypeLoadException`). A direct reference to another
  version now reports `NU1608` at restore, and a transitive one `NU1107`. Move
  to a newer Hosting preview together with the Tracon release built against it.
- `TraconToolRegistration` takes only the tool in its constructor. Every other
  setting is an `init` property with the same default as before, so a setting
  added later does not change the constructor again:

  ```csharp
  // Before (1.0.0-preview.1 / preview.2)
  new TraconToolRegistration(fn, requiresApproval: true, maxOutputBytes: 4096);

  // After
  new TraconToolRegistration(fn) { RequiresApproval = true, MaxOutputBytes = 4096 };
  ```

  The old named arguments fail to compile with `CS1739`, which names the
  argument. `AddTool` and `AddScopedTool` with `ToolRegistrationOptions` do not
  change.
- `ITraconBuilder` now declares only `Services`. Its 27 registration methods
  (`Configure`, `AddTool`, `AddScopedTool`, `AddToolsFrom`, `AddAgent`,
  `AddSkill`, `AddAgentSource`, `AddAgentDecorator`, `AddRunJudge`,
  `AddModelProvider`, `AddEvalCheck`, `AddLoopEvaluator`,
  `RequireCustomBinding` and `RequireProductionProfile`) are extension methods
  on the new `TraconBuilderExtensions` class, in the `Tracon` namespace next to
  `AddTracon()`. A new registration method therefore never changes the
  interface. Calling code does not change; `using Tracon;` is enough.
  - An assembly compiled against an earlier `1.0.0-preview.N` release
    (`1.0.0-preview.1`, `1.0.0-preview.2`) that creates a
    `TraconToolRegistration` or calls an `ITraconBuilder` method throws
    `MissingMethodException` until it is compiled again. This includes the code
    the `[TraconTool]` source generator wrote into your assembly: the exception
    comes from the `AddGeneratedTools()` call.
  - Upgrade every Tracon package together. A provider, MCP, Voice or Testing
    package from an earlier preview next to the new `Tracon.Core` fails while
    it registers, for example with `MissingMethodException` inside
    `UseOpenAI()`, before the start-up version check can run.
  - An `ITraconBuilder` implementation of your own needs only `Services`. An
    explicit implementation of a removed method (`ITraconBuilder
    ITraconBuilder.AddTool(...)`) fails to compile with `CS0539`; delete it. A
    public method with the same name still compiles, but it runs only when the
    caller holds your concrete type. Through `ITraconBuilder`, Tracon's
    extension method runs and writes to your `Services`, so a test double must
    return a real service collection from it.
  - Every registration method now throws `ArgumentNullException` for a `null`
    chain (`NullReferenceException` before).
  - An extension method of your own with the same signature as one of these
    no longer loses to the interface member. Declared in a namespace nearer to
    the call than `Tracon` (for example in your own `namespace MyApp`), it now
    runs instead of Tracon's method, with no warning. Imported at the same
    level as `Tracon`, the call is ambiguous (`CS0121`). Rename or remove such
    an extension.
- Every Tracon package now depends on its Tracon siblings at exactly its own
  version (`[1.0.0-preview.3]`), not at that version or any later one.
  Upgrading one Tracon package and not the others now fails restore with
  `NU1107`, or warns `NU1608` when your project references the shared package
  directly.
- A host whose loaded Tracon package assemblies come from more than one release
  no longer starts. It stops before any hosted service starts, with a
  `TraconException` that lists each Tracon assembly and its version. Before, it
  started and failed later, at the first call into a member the other release
  no longer has. Every Tracon library package is compared except
  `Tracon.Client`, which talks to a server over HTTP and may call another
  release by design. The check has no setting to turn it off. A process that
  never starts a host (a bare `BuildServiceProvider()`, or a test project that
  runs the store contracts) does not run it.
- A project created with `dotnet new tracon-api` treats `NU1608` as an error, so
  such a graph stops at restore. The template's project file explains the line;
  remove it to keep `NU1608` a warning.
- Upgrade every Tracon package together, `Tracon.Testing.Contracts.Xunit`
  included. Measured against `1.0.0-preview.2`, these calls fail at run time
  when a `1.0.0-preview.2` package runs next to a newer sibling:
  `Tracon.AspNetCore` calls `TenantProviderCredentialResolver.ValidatePrefix`
  (a tenant provider binding `PUT`) and `InboundTriggerSecretResolver.ValidatePrefix`
  (a trigger save), which no longer exist (`MissingMethodException`), and
  `ConfigurationKeyGuard.RequirePrefix` (an MCP server or webhook save), which
  is no longer reachable (`MethodAccessException`); `Tracon.Mcp` calls
  `ConfigurationKeyGuard.RequirePrefix` when it opens an MCP transport; and
  `Tracon.Testing.Contracts.Xunit` calls `JobPayload.ExtractItems` (two
  `JobScheduleStoreContract` cases) and `WorkflowCheckpointState.IsOmitted` (one
  `WorkflowCheckpointStoreContract` case), which are now internal
  (`MethodAccessException`). The published `1.0.0-preview.1` and
  `1.0.0-preview.2` packages accept any newer sibling, so restore does not stop
  that graph: a host stops at start-up, and a test project that runs the store
  contracts without a host fails at those calls.
- `QuotaUsageQuery` has a new `PeriodStarts` filter: for each period, the first
  day whose counters to return, computed by the caller from the configured time
  zone. Without it, `IQuotaStore.GetUsageAsync` returns every period's counters,
  and its documentation now says so. A custom `IQuotaStore` must apply the
  filter; `QuotaStoreContract` has four new scenarios for it.
- An interval that drives a background timer now fails startup validation when
  it is outside 1 millisecond to about 49.7 days: `Approvals:ScanInterval`,
  `Canary:ScanInterval`, `RunReconciliation:HeartbeatInterval` and
  `ScanInterval`, `Scheduling:PollInterval`, `Health:BackgroundInterval` and
  `Mcp:RefreshInterval`. `Scheduling:LeaseDuration` may be at most about 99 days
  and `SingletonExecution:LeaseDuration` about 149 days, because each lease
  renews at a fraction of its length. Each of these checks applies only while
  its feature is on. `Retention:BatchDelay` may be zero and is always held to
  at most about 49.7 days. Before, such a value let the host report that it had started and then
  stopped it; approval expiration is on by default, so
  `Approvals:ScanInterval=00:00:00` did this to a default setup.
- The `tracon.quota.usage`, `tracon.quota.limit` and `tracon.job.queue.depth`
  gauges no longer read the database inside the metrics collection callback.
  When a gauge is enabled, a background service reads the values once at
  startup and then every `QuotaUsageRefreshInterval` /
  `JobQueueDepthRefreshInterval`. A collection only reads the last result. The
  first collection after startup can be empty, and a value can be up to one
  interval old.
- `EnableQuotaUsageGauge`, `EnableJobQueueDepthGauge` and their refresh
  intervals are now read at host start. Turning a gauge on, or changing its
  interval, takes effect at the next start.
- An enabled gauge whose refresh interval is outside 1 millisecond to about
  49.7 days now fails startup validation. Before, zero was accepted and meant
  a refresh on every collection.
- A `PUT /api/mcp-servers/{name}` or `PUT /api/webhooks/{name}` with a header
  value of `***` is rejected with `400`. A client that reads, edits and saves a
  record must send the real value of every header again.
- When an `IRunAuthorizationHandler` throws, the request is still denied
  (fail-closed), and Tracon now writes one `Error` log line in the
  `Tracon.RunAuthorization` category. The line holds the handler type, the
  access kind, the tenant, agent, run and session ids, and the exception. A
  `403` now says `The run authorization check failed. Retry the request.`
  instead of claiming that the handler denied the call. This covers run starts,
  the session list, the run, attachment and approval lists, replay, and
  workflow resume and respond. A `404` does not change. The exception text
  never enters the response.
- A session management policy (`TraconSessionOwnershipOptions.ManagementPolicy`)
  whose policy provider or requirement handler throws is now logged as an
  `Error` in the `Tracon.SessionOwnership` category, and the caller still gets
  the narrowed result. An unregistered policy writes no log line. An
  `IRunAttributionContext` that throws during an authorization check is logged
  once per request, and the caller is treated as having no identity.
- An `IAuthorizationPolicyProvider` that throws while `MapTracon` resolves a
  role policy is now logged as a `Warning` in the `Tracon.RolePolicies`
  category. The role is still treated as not registered. With
  `RequireRolePolicies` on, the startup exception carries the provider's
  exception as `InnerException`.
- `SandboxedSkillScriptRunner.RunStoredScriptAsync` takes the skill and the
  script name (`RunStoredScriptAsync(AgentSkillDefinition skill, string
  scriptName, JsonElement? arguments, CancellationToken cancellationToken)`),
  so the runner compares the grant with the content it is about to run. The
  `(string skillName, AgentSkillScriptDefinition script, ...)` overload is gone.
- `GET /api/skills/{name}` resolves the name the way the runtime does: a skill
  registered in code wins over a stored one with the same name, and the new
  `origin` field says which one was returned. A name that exists only in code
  now returns the skill instead of `404`. Each script carries the new
  `contentHash` and the skill the new `scriptSetHash`; both are computed, and a
  value sent in a request is ignored.
- `PUT /api/skills/{name}` answers `409` for a name registered in code with
  `AddSkill`, the same rule as a code-defined agent: the code skill wins the
  name, so a stored skill under it never ran. Before, the save succeeded and
  wrote a record that never ran. `DELETE` still removes such a stored copy and
  answers `409` when the name has none. The console opens a code skill read
  only.
- The in-memory script grant store keeps a revoked grant, with `revokedAt`
  set, the same as the SQL stores. Before, it deleted the row, so
  `GET /api/skill-script-grants` lost the record of who granted what.
- `TenantProviderCredentialResolver` takes `IOptions<TraconOptions>` as a third
  constructor argument, and `ValidatePrefix(string)` is replaced by
  `ValidateKeyName(string tenantId, string configurationKeyName)`. The old
  name checked only the prefix; the rename keeps a caller from compiling
  against the weaker rule unchanged.
- `ToolApprovalRuleStoreContract` (in `Tracon.Testing.Contracts.Xunit`) has two
  new cases. A store of your own must keep two condition sets apart even when a
  path carries a control character, and must treat a list value that differs
  only in whitespace between its elements as the same condition. The identity
  rule is now written on `IToolApprovalRuleStore.AddAsync`. A store that compares
  a list value's raw JSON text fails the second case.
- The out-of-catalog log entry of the OpenAI, Anthropic, and Google providers
  now has one shared wording (`Use the <key> setting to add the model to the
  catalog.`). The Gemini health detail for an unparsable model list is now
  `The response is not valid JSON.`, the same as the other providers.

### Deprecated

- `McpServerDefinition.AuthorizationConfigurationKey` and
  `McpServerRequest.AuthorizationConfigurationKey`
  (`authorizationConfigurationKey` on the wire). They still save, resolve and
  read back, and are removed in `1.0.0`. Use
  `HeaderConfigurationKeys["Authorization"]`; a record that names
  `Authorization` in both, or in the new map while OAuth is on, returns `400`.
  Code that sets the field compiles with warning `CS0618`.
- `QuotaUsageQuery.AsOf`. No store ever applied it, and a store cannot turn an
  instant into a period without the configured time zone. Use
  `QuotaUsageQuery.PeriodStarts`.
- The `net8.0` and `net9.0` targets. Microsoft support for .NET 8 and .NET 9
  ends on 2026-11-10, and the first Tracon release after that date drops both
  targets from every package; `net10.0` stays. An urgent security release may
  still carry them. Move an application that targets `net8.0` or `net9.0` to
  `net10.0` before you take that release.

A version section is not written ahead of time. At tag time this heading is
renamed to the version and the date it shipped on, and a fresh empty
`## [Unreleased]` is opened above it, so a section always names artifacts that
actually exist. Until then the release rehearsal and the GitHub release body
both read the notes from here.

## [1.0.0-preview.2] - 2026-09-20

The consumer-entry repair release. It keeps the same public API as preview.1
and corrects the package, documentation, and registry paths a new consumer
meets first.

### Fixed

- `Tracon.Templates` now stamps its own resolved package version into generated
  projects. `dotnet new tracon-api` therefore restores the published preview
  without a hidden `--TraconVersion` override. The override remains available
  and is now visible in template help.
- The root README agent-catalog example now calls the shipped `ResolveAsync`
  overload with its required culture and cancellation arguments.
- Package descriptions, package READMEs, API counts, target-framework claims,
  extension samples, and console screenshots now match the shipped artifacts.
- NuGet-rendered package documentation no longer relies on Mermaid rendering.

### Added

- `tracon --version` and `tracon -v` report the informational package version.
- The TypeScript client README documents all seven SSE operations and its
  exported `readSse`/`SseDecoder` helpers.
- Regression gates now verify the packed template's default version, rendered
  GitHub edit links, package README operation counts, shipped-language scope,
  and console screenshot freshness against UI source.

### Changed

- Preview npm releases use the `next` dist-tag, so install previews with
  `npm install @tracon/client@next`. npm does not let the `latest` tag be
  removed, and a package's first publish binds `latest` to it, so `latest`
  tracks the newest preview until the first stable release claims it.
- GitHub repository metadata, Discussions, preview release classification, and
  public documentation links now describe the published product.

## [1.0.0-preview.1] - 2026-09-20

The first published version: twenty packages on one version line.

The public API is not frozen: `PublicAPI.Shipped.txt` is empty in every
package, and the surface may still be reduced before 1.0.

### Added

- `RequireProductionProfile()` on the Tracon chain. `AddTracon()` brings every
  security-sensitive switch up permissive, so a deployment can reach production
  having never separated tenants, never decided who owns a session and never
  registered a content guard — in silence. This call refuses to start such a
  host. It **changes no setting and secures nothing by itself**: it sets no
  value, chooses no policy and turns nothing on; the only thing it does is turn
  a skipped decision into a startup failure. Six decisions are asked about —
  tenant separation, session ownership, at-rest content protection, content
  inspection, request rate limiting and retention — and each is either answered
  by turning the feature on or accepted by name with
  `profile.Accept(TraconProductionRisk.SingleTenant)`. There is no way to accept
  all six at once, and every accepted risk is logged at information level, by
  name, on each host start. It is off by default: a host that never calls it
  behaves exactly as before and resolves nothing extra at startup.
  **The set of decisions is a versioned contract**: a later release that adds
  one stops a host that calls this method until the new decision is answered or
  accepted, and such a release declares the addition as a behavioural breaking
  change naming the new risk and why it was added. `IProductionProfileCheck` is
  the seam behind it — more than one check may carry the same risk, and the
  strictest answer wins, which is how `Tracon.AspNetCore` adds the
  `UseTenancy(options => options.Enabled = false)` case the core cannot see.
- `Tracon:SessionOwnership:RefuseUnownedSessions` (default `false`).
  Session ownership is not retroactive, so rows written before it was turned
  on belong to nobody; until now those stayed readable by id to anyone in the
  tenant, and only disappeared from owner-filtered listings. With this on they
  are refused instead — `404` on the session and `/v1/conversations` routes,
  `403` (`errorType` `session_owner_required`) on a run that names one, `404`
  on a voice socket. A caller who satisfies `ManagementPolicy` still reads
  them, so support keeps the access it already had in the management listing;
  that exemption does not extend to starting a run. A session that does not
  exist yet is unaffected: the first turn still opens it and claims it.
- `TraconEndpointOptions.MapOpenAIConversations` (default `true`). Set it
  to `false` in `MapTracon` to leave the four `/v1/conversations` routes
  unmapped; they then answer `404` and disappear from the OpenAPI document.
  `/v1/responses` and `/v1/chat/completions` are unaffected.

### Changed

- **Licence.** Tracon now ships under the **PolyForm Small Business License
  1.0.0** instead of MIT. Use is free of charge for an individual, an open source
  project, and any company with fewer than 100 total individuals working as
  employees and independent contractors and less than 1,000,000 USD (2019,
  inflation adjusted) revenue in the prior tax year; above that threshold a
  commercial licence applies (hfarukatasoy@gmail.com). Three packages stay MIT so
  that writing an extension, proving it against the behaviour contracts, and
  owning the code `dotnet new` generates never need one: `Tracon.Abstractions`,
  `Tracon.Testing.Contracts.Xunit` and `Tracon.Templates`. The npm client
  `@tracon/client` follows its NuGet twin and is PolyForm. No package contains
  a licence key, an activation call or a feature gate, and the licence of a
  published version never changes. Because PolyForm is not OSI approved, packages
  now declare `<license type="file">` and carry the text inside the `.nupkg`
  rather than naming an SPDX expression. Nothing was published under MIT, so no
  existing consumer is affected. See
  <https://tracon.dev/reference/licensing/>.

- **The `/v1/conversations` read and delete routes now go through your
  registered `IRunAuthorizationHandler`.** `GET /v1/conversations/{id}`,
  `GET /v1/conversations/{id}/items` and `DELETE /v1/conversations/{id}` ask
  it with `SessionAccess.Read`, `Read` and `Delete`; they previously never
  asked it at all, while `/api/sessions/{id}` did. If you have a handler
  registered that refuses some sessions, it now refuses them on this surface
  too. The direction is fail-closed and it closes a real gap — an installation
  whose handler denied `GET /api/sessions/{id}` had
  `GET /v1/conversations/{id}/items` hand back the same chat history — but it
  is a behaviour change for existing setups. `POST /v1/conversations` is not
  gated: it reserves an identifier and writes nothing.

### Added — foundation

- Model provider adapters for OpenAI (Chat Completions and Responses),
  Anthropic (Claude), Google (Gemini), and Azure OpenAI, plus an
  `IModelProvider` extension point for any other provider — with per-tenant
  bring-your-own-key (BYOK) support and per-tenant egress policy.
- Persistence backends for PostgreSQL, SQL Server, and SQLite, each with
  embedded migrations; the runtime (`Tracon.Core`) needs no database.
- An embedded React console — 30 screens across 36 routes (Dashboard,
  Agents, Skills, Playground, Sessions, Runs, Workflows, Jobs, Evals,
  Experiments, Approvals, Tools, Models, MCP, Triggers, Audit, Diagnostics,
  Settings) — with zero JavaScript dependency in the consuming project.
- A management HTTP API alongside OpenAI-compatible endpoints
  (`/v1/responses`, `/v1/chat/completions`, `/v1/conversations`). Multi-tenancy
  is opt-in: `TraconTenancyOptions.Enabled` is `false` by default and
  every request resolves to the single default tenant until you turn it on.
- Run recording with spans, metrics, and cost; a tamper-evident audit trail
  with a verifiable hash chain; data subject export and erasure.
- Cost provenance: a priced run records the unit prices actually applied and
  the provider that answered it, so a historical cost stays explainable after
  the price list changes.
- Named job lanes: a job carries a lane, a worker subscribes to the lanes it
  serves, and each lane can hold its own concurrency budget — unrelated kinds
  of background work no longer block one another. Queue depth, throughput, and
  duration are reported as OpenTelemetry metrics.
- Opt-in structured-response validation: when an agent asks for JSON or a JSON
  schema, the response can be checked before the run closes, with a bounded
  repair turn that stays inside the same run's budget, cost accounting, and
  cancellation. A run that carries a durable session gets no repair budget:
  the underlying agent framework persists a turn as soon as that one model
  call completes, so a repaired run would return an answer its own session
  never recorded. Such a rejection fails the run exactly as it would with
  repair switched off, and its rejection event carries
  `repairSuppressedBySession` to tell that apart from a run that simply had no
  repair configured.
- Tool schemas generated from your method signatures express JSON Schema
  constraints taken from standard `System.ComponentModel.DataAnnotations`
  attributes, and support nested object and object-array parameters.
- Extension points for custom tools, model providers, run stores, run
  judges, agent sources, and scheduled job handlers, each with a published
  behavior-contract test suite (`Tracon.Testing.Contracts.Xunit`) so a
  third-party implementation can be verified against the same tests
  Tracon's own implementations run.
- Workflow execution with five orchestration patterns, checkpoints, resume,
  and human-in-the-loop approval.
- MCP tool discovery from remote servers, and agent exposure over MCP and
  A2A.
- A typed management client generated from the OpenAPI document, published
  both as a NuGet package (`Tracon.Client`) and an npm package
  (`@tracon/client`).
- A `dotnet new tracon-api` project template and an `tracon` global
  CLI tool (`migrate`, `migrate status`, `health`, `eval`).
- Native AOT and trimming compatibility for `Tracon.Abstractions`,
  `Tracon.Core`, `Tracon.PostgreSql`, `Tracon.OpenAI`,
  `Tracon.Anthropic`, `Tracon.Google`, `Tracon.Azure`, and
  `Tracon.Voice`.
