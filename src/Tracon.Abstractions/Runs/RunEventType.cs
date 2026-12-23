using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>
/// Event types produced during a run. The user interface maps these directly onto
/// visual elements, so the values must stay stable.
/// </summary>
/// <remarks>
/// <para>
/// Written to JSON <strong>by name</strong> (<c>"Code"</c>), not by number. The
/// wire contract explains itself that way and survives a change in value order.
/// The converter sits on the type, so the format is the same everywhere without
/// touching the consumer's application-wide JSON options. No enum is PERSISTED as
/// JSON (RunStatus and RunEventType are smallint in the database,
/// AgentDefinitionOrigin is rebuilt on read), so a format change does not affect
/// stored data.
/// </para>
/// <para>
/// <strong>Every member's <c>Payload</c> is written only when
/// <c>TraconRunRecordingOptions.RecordToolPayloads</c> is on.</strong>
/// With it off the event still appears in the stream and <c>Text</c> still
/// carries its summary, but <c>Payload</c> is <see langword="null"/> — so a
/// payload described below is what the field holds when it is written, not a
/// promise that it is always there. Five exceptions always carry theirs,
/// because there the payload is the function rather than an observability
/// detail: <see cref="WorkflowRequest"/>, which is the only place a pending
/// human request can be read from, <see cref="RunAwaitingInput"/> of a waiting
/// <em>workflow</em>, whose payload names its requests by id and port and nothing
/// they ask (the same event of an agent run that waits for an approval or an input
/// follows the option, because it names tools; an agent step of a workflow that waits for a
/// tool approval then keeps its request ids alone), <see cref="WorkflowResponseApplied"/>, which
/// is the only link from an answer's run back to the run it answered,
/// <see cref="LoopIterationCompleted"/>, whose payload is counters, flags and criterion kinds (never
/// the feedback text) and is what a client reads to tell which iteration just ended and whether another
/// follows, and
/// <see cref="Custom"/> of the reserved notice types <c>RunEventCustomTypes.QuotaThreshold</c>,
/// <c>RunEventCustomTypes.OutputTruncated</c>, <c>RunEventCustomTypes.OutputFiltered</c>,
/// <c>RunEventCustomTypes.ToolInputDeclined</c>, <c>RunEventCustomTypes.ClientCallWithheld</c>,
/// <c>RunEventCustomTypes.Context</c>, <c>RunEventCustomTypes.RunInjected</c>,
/// <c>RunEventCustomTypes.WorkflowStepIncomplete</c> and
/// <c>RunEventCustomTypes.ToolProgress</c>, whose payload names what happened (the dedup key a client acts
/// on, the provider, a reason code, a count of messages by source, the step of a workflow, the numbers of a progress report) and
/// never carries a tool's input or output, the answer text, or a server's free text. A consumer's OWN
/// <see cref="Custom"/> event is not exempt, and neither are the other reserved types
/// (<c>RunEventCustomTypes.Content</c>, <c>RunEventCustomTypes.Citation</c>,
/// <c>RunEventCustomTypes.WorkflowEvent</c>).
/// </para>
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<RunEventType>))]
public enum RunEventType
{
    /// <summary>The run started.</summary>
    RunStarted = 0,

    /// <summary>A text fragment arrived from the model. Produced only for streaming runs.</summary>
    MessageDelta = 1,

    /// <summary>A message completed.</summary>
    MessageCompleted = 2,

    /// <summary>A tool is about to be called. The arguments are in the event payload.</summary>
    ToolInvoking = 3,

    /// <summary>A tool completed successfully. The result is in the event payload.</summary>
    ToolInvoked = 4,

    /// <summary>A tool failed.</summary>
    ToolFailed = 5,

    /// <summary>The run finished successfully.</summary>
    RunCompleted = 6,

    /// <summary>The run ended with an error.</summary>
    RunFailed = 7,

    /// <summary>
    /// This run started a child agent run. <c>Text</c> carries the child agent's
    /// name and <c>Payload</c> the child run id.
    /// </summary>
    /// <remarks>
    /// The child run's own events are not mirrored into the root stream; only its
    /// start and end are reported. Full mirroring would multiply the event volume
    /// along the tree and send the same text to the client twice.
    /// </remarks>
    ChildRunStarted = 8,

    /// <summary>
    /// A child agent run finished. <c>Text</c> carries the child agent's name and
    /// <c>Payload</c> the child run id.
    /// </summary>
    ChildRunCompleted = 9,

    /// <summary>
    /// The chat history was compacted. <c>Text</c> carries a short summary sentence
    /// and <c>Payload</c> the before/after message and token counts.
    /// </summary>
    HistoryCompacted = 10,

    /// <summary>
    /// A workflow execution started. <c>Text</c> carries the workflow name.
    /// </summary>
    /// <remarks>
    /// This is separate from <see cref="RunStarted"/>: that one reports that the
    /// <c>runs</c> row was opened, this one reports that the Microsoft Agent
    /// Framework execution engine actually took over the graph. Compilation and
    /// validation happen in between, and an error there ends the run before the
    /// graph ever starts.
    /// </remarks>
    WorkflowStarted = 11,

    /// <summary>
    /// A super-step started. <c>Text</c> carries the step number and <c>Payload</c>
    /// the names of the executors that sent messages.
    /// </summary>
    SuperStepStarted = 12,

    /// <summary>
    /// A super-step completed. <c>Text</c> carries the step number and
    /// <c>Payload</c> the activated executor names plus the checkpoint id, if any.
    /// </summary>
    SuperStepCompleted = 13,

    /// <summary>An executor was invoked. <c>Text</c> carries the executor id.</summary>
    ExecutorInvoked = 14,

    /// <summary>An executor completed. <c>Text</c> carries the executor id.</summary>
    ExecutorCompleted = 15,

    /// <summary>
    /// An executor failed. <c>Text</c> carries the executor id and <c>Payload</c>
    /// a display-safe error text: a Tracon exception's own message, otherwise
    /// <c>An internal error occurred. (ref: &lt;id&gt;)</c>, where the id names the
    /// log entry that holds the full exception.
    /// </summary>
    /// <remarks>
    /// A graph-level error is written with the same type; its <c>Text</c> is
    /// the error code: a Tracon exception's <see cref="TraconException.ErrorType"/>,
    /// otherwise <see cref="TraconErrorTypes.InternalError"/>.
    /// </remarks>
    ExecutorFailed = 16,

    /// <summary>
    /// The workflow produced an output. <c>Text</c> carries a text summary of it.
    /// </summary>
    WorkflowOutput = 17,

    /// <summary>
    /// The workflow waits for an external answer (human in the loop). <c>Text</c>
    /// carries the request id and <c>Payload</c> a JSON summary of the request.
    /// </summary>
    /// <remarks>
    /// The payload carries <em>enough to rebuild</em> the pending request: port id,
    /// request id, request and response type names, and the data to display.
    /// Pending requests are read from these events; no separate table was added.
    /// That is why this event is one of the two exempt from
    /// <c>TraconRunRecordingOptions.RecordToolPayloads</c> (see the type's
    /// remarks): suppressing this payload would leave the user unable to see
    /// the question they have to answer.
    /// </remarks>
    WorkflowRequest = 18,

    /// <summary>
    /// The run stopped because it waits for a human answer. It is the last event of
    /// the stream.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separate from <see cref="RunCompleted"/> and <see cref="RunFailed"/>: the
    /// work neither finished nor failed. On this event the user interface shows the
    /// pending request card.
    /// </para>
    /// <para>
    /// Produced for two different terminal statuses, and <c>Payload</c> differs between
    /// them. For a workflow closing with <see cref="RunStatus.AwaitingInput"/>, the
    /// details already arrived on the preceding <see cref="WorkflowRequest"/> events and
    /// <c>Payload</c> is a JSON array that names them, one entry per request the run waits
    /// on: <c>requestId</c> and <c>portId</c>. It never carries the request's prompt or data;
    /// those are read from the <see cref="WorkflowRequest"/> event or the run's pending
    /// request list. It is written with <c>TraconRunRecordingOptions.RecordToolPayloads</c>
    /// off too, so a client that follows the stream can name the request it must answer.
    /// <c>Payload</c> is <see langword="null"/> when the requests could not be
    /// read; the same requests are then read from the run's pending request list. For a root run closing with
    /// <see cref="RunStatus.AwaitingApproval"/>, <c>Payload</c> is a JSON array, one
    /// entry per pending tool call: <c>requestId</c>, <c>toolName</c>, and — when a
    /// consumer registered an <see cref="IToolApprovalPresenter"/> and it resolved
    /// something — <c>entityType</c>, <c>entityId</c>, <c>entityName</c>, and
    /// <c>message</c> from <see cref="ToolApprovalPresentation"/>. It never carries the
    /// call's raw arguments; those are read from <see cref="PendingApproval.Arguments"/>
    /// or from the <c>ToolApprovalRequestContent</c> already present in the response.
    /// </para>
    /// <para>
    /// An agent step of a workflow closes the same way when its workflow waits for the approval. With
    /// <c>TraconRunRecordingOptions.RecordToolPayloads</c> off its <c>Payload</c> is still written and names the
    /// <c>requestId</c> of each call, nothing else: the step is closed by that id when the workflow ends with the
    /// request unanswered.
    /// </para>
    /// <para>
    /// For a root agent run closing with <see cref="RunStatus.AwaitingInput"/> because an MCP server
    /// asked the user for input in the middle of a tool call, <c>Payload</c> is a JSON array, one
    /// entry per suspended call: <c>requestId</c>, <c>toolName</c> and <c>serverName</c>. It never
    /// carries the requested fields or the call's arguments; the caller got them in the response.
    /// </para>
    /// </remarks>
    RunAwaitingInput = 19,

    /// <summary>
    /// An <see cref="IContentGuard"/> masked content. <c>Text</c> carries the guard
    /// name, the rule name and the direction; <c>Payload</c> carries the same four
    /// facts as JSON (<c>guard</c>, <c>rule</c>, <c>direction</c>, <c>action</c>).
    /// </summary>
    /// <remarks>
    /// Neither <c>Text</c> nor <c>Payload</c> carries the <strong>masked
    /// content</strong> — they only report THAT masking happened. When the text the
    /// model sees differs from what the user wrote, that is an event and it cannot
    /// stay silent (that rule: a decision that cannot be recorded is a decision
    /// that was not taken).
    /// </remarks>
    ContentMasked = 20,

    /// <summary>
    /// An <see cref="IContentGuard"/> blocked content. <c>Text</c> carries the guard
    /// name, the rule name and the direction; <c>Payload</c> carries the same four
    /// facts as JSON (<c>guard</c>, <c>rule</c>, <c>direction</c>, <c>action</c>) —
    /// the same shape <see cref="ContentMasked"/> writes.
    /// </summary>
    /// <remarks>
    /// The payload <strong>does not carry the blocked content</strong>. After the
    /// event the run becomes <c>Failed</c> and <c>runs.error_type</c> is written as
    /// <c>content_blocked</c>.
    /// </remarks>
    ContentBlocked = 21,

    /// <summary>
    /// The primary model provider was unavailable and a
    /// <see cref="ModelBinding.Fallbacks"/> link answered instead. <c>Text</c>
    /// carries the fallback provider and model (<c>"{provider}/{model}"</c>);
    /// <c>Payload</c> carries the primary and fallback bindings and the reason
    /// the primary was skipped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A model switch is never silent. This event is written in
    /// addition to a span tag, not instead of it — an operator reading only
    /// the run record must still see which model actually answered.
    /// </para>
    /// <para>
    /// Only the agent's own binding writes it. A fallback on a binding the run
    /// calls on the side (the compaction summarizer, an <c>aiJudge</c> judge)
    /// does not change the run's model, so it is logged instead.
    /// </para>
    /// </remarks>
    ModelFallbackUsed = 22,

    /// <summary>
    /// A reasoning (thinking) delta arrived from the model. Off by default
    /// (<c>TraconRunRecordingOptions.RecordReasoningDeltas</c>).
    /// </summary>
    ReasoningDelta = 23,

    /// <summary>
    /// A document was attached to the run through the document channel.
    /// <c>Text</c> carries the document's name; <c>Payload</c> carries its
    /// size in bytes and a content hash as JSON - never the document's
    /// content itself.
    /// </summary>
    DocumentAttached = 24,

    /// <summary>
    /// Automatic continuation of this interrupted run was refused. <c>Text</c>
    /// carries the reason (a tool whose effect cannot be safely repeated).
    /// Written on a run already closed <see cref="RunStatus.Failed"/> by
    /// orphaned-run reconciliation; the row itself does not change again.
    /// </summary>
    RunContinuationBlocked = 25,

    /// <summary>
    /// A tool result was trimmed to its byte limit. <c>ToolName</c> carries
    /// the tool's name; <c>Text</c> a short summary of how many bytes were
    /// dropped and the limit. <c>Payload</c> carries the same information as JSON.
    /// </summary>
    /// <remarks>
    /// Neither field carries the dropped content itself — the point of
    /// trimming is to reduce volume, and writing the discarded part back
    /// into <c>run_events</c> would undo that.
    /// </remarks>
    ToolOutputTruncated = 26,

    /// <summary>
    /// The response failed structured output validation and the run is
    /// ending as <see cref="RunStatus.Failed"/>. <c>Text</c> carries the
    /// safe rejection reason; <c>Payload</c> carries the same reason plus
    /// <c>kind</c>, <c>schemaName</c>, <c>provider</c> and <c>model</c> as JSON.
    /// </summary>
    /// <remarks>
    /// Neither field carries the model's raw response text — see
    /// <see cref="IStructuredResponseValidator"/>.
    /// </remarks>
    StructuredResponseRejected = 27,

    /// <summary>
    /// A bounded repair turn is about to run after a rejected structured
    /// response. <c>Text</c> carries the attempt count as <c>"{attempt}/{max}"</c>;
    /// <c>Payload</c> carries the same two numbers plus <c>kind</c> and
    /// <c>schemaName</c> as JSON.
    /// </summary>
    /// <remarks>
    /// Written once per repair round, immediately before the extra model call
    /// it describes, and only when <c>TraconStructuredResponseOptions.MaxRepairAttempts</c>
    /// is greater than zero. See <see cref="StructuredResponseRejected"/>, which
    /// always precedes it: a repair round only starts after a rejection, never
    /// on its own.
    /// </remarks>
    StructuredResponseRepairAttempted = 28,

    /// <summary>
    /// A consumer-defined event, written directly with
    /// <c>AgentRunScope.Writer.AppendAsync</c>. <c>CustomType</c> (a
    /// namespaced string, see <see cref="RunEventCustomTypes"/>) names it;
    /// <c>Payload</c> carries whatever the consumer put there. Tracon
    /// makes no claim about the payload's shape — it is the consumer's own
    /// and out of scope for this contract. A consumer's own <c>Custom</c> event
    /// follows the general rule in the type's remarks: with
    /// <c>TraconRunRecordingOptions.RecordToolPayloads</c> off it still
    /// appears in the stream but <c>Payload</c> is <see langword="null"/>. Only
    /// <see cref="RunEventCustomTypes.QuotaThreshold"/>,
    /// <see cref="RunEventCustomTypes.OutputTruncated"/>,
    /// <see cref="RunEventCustomTypes.OutputFiltered"/>,
    /// <see cref="RunEventCustomTypes.ToolInputDeclined"/>,
    /// <see cref="RunEventCustomTypes.ClientCallWithheld"/>, <see cref="RunEventCustomTypes.Context"/>,
    /// <see cref="RunEventCustomTypes.RunInjected"/> and <see cref="RunEventCustomTypes.ToolProgress"/> are
    /// exempt.
    /// </summary>
    /// <remarks>
    /// The escape hatch for the otherwise closed set of event types above.
    /// When a built-in event type already fits, use that instead —
    /// <see cref="Custom"/> is for events Tracon has no name for. A type
    /// under the <see cref="RunEventCustomTypes.ReservedPrefix"/> namespace
    /// is rejected at write time, so a future built-in custom type can never
    /// collide with a consumer's own.
    /// </remarks>
    Custom = 29,

    /// <summary>
    /// A sub-agent run passed its wait limit. <c>Text</c> carries the child
    /// agent's name; <c>Payload</c> is a JSON object with the child run id
    /// (<c>childRunId</c>) and whether the cutoff was a hard one
    /// (<c>hardCutoff</c>). When <c>hardCutoff</c> is <see langword="false"/>,
    /// the sub-agent's own cancellation was honored and its resources were
    /// released. When <see langword="true"/>, the sub-agent ignored
    /// cancellation and keeps running in the background; its eventual
    /// result is discarded without producing a further event, a metric, or
    /// an unobserved exception.
    /// </summary>
    /// <remarks>
    /// 30, not inserted earlier in the list: <see cref="Custom"/> is 29 and
    /// <c>run_events.type</c> is a <c>smallint</c> column — the enum's numeric
    /// value is what is stored. Shifting an existing member's value would
    /// silently reinterpret every already-persisted event of that type.
    /// </remarks>
    ChildRunTimedOut = 30,

    /// <summary>
    /// One harness loop iteration was evaluated (see <see cref="LoopSettings"/>).
    /// <c>Text</c> carries a one-line summary; <c>Payload</c> is a JSON object
    /// with the 1-based iteration number (<c>iteration</c>), whether a criterion
    /// asked for another iteration (<c>continued</c>), the <c>kind</c> of that
    /// criterion (<c>continuedBy</c>, <see langword="null"/> when every criterion
    /// was satisfied), whether it handed the agent feedback (<c>hasFeedback</c>),
    /// the <c>kind</c> of a criterion that failed to evaluate
    /// (<c>failedCriterion</c>, <see langword="null"/> otherwise), whether
    /// the iteration ceiling is what ends the loop (<c>ceilingReached</c>),
    /// whether this evaluation fails the run (<c>failsRun</c>, see
    /// <see cref="LoopSettings.OnExhausted"/> and <see cref="LoopSettings.OnCriterionError"/>),
    /// and every criterion that was evaluated, in order (<c>criteria</c>): its <c>kind</c> and its
    /// <c>decision</c> (<c>stop</c>, <c>continue</c> or <c>failed</c>), plus the <c>judge</c>
    /// (<c>provider</c> and <c>model</c> an <c>aiJudge</c> really called) or the <c>reviewer</c>
    /// (<c>agentName</c>, <c>agentVersion</c> and the child <c>runId</c> of an <c>agentReview</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The event marks an <strong>evaluated</strong> iteration, not a model
    /// turn. The turn that reaches <see cref="LoopSettings.MaxIterations"/> is
    /// not evaluated — there is nothing left to decide — so a loop that ends at
    /// its ceiling writes one event fewer than it takes turns, and its last
    /// event carries <c>ceilingReached</c>. The exception is
    /// <see cref="LoopOutcome.FailRun"/> on <see cref="LoopSettings.OnExhausted"/>:
    /// the last turn is evaluated, the events match the turns, and an
    /// unsatisfied last evaluation carries both <c>ceilingReached</c> and
    /// <c>failsRun</c>.
    /// </para>
    /// <para>
    /// The criterion's feedback <strong>text</strong> is deliberately absent:
    /// it is free-form text written for the model, and the run event stream is
    /// readable by the client. Its presence is reported, its content is not.
    /// </para>
    /// <para>
    /// <c>criteria</c> answers "who decided". Evaluation stops at the first criterion that asks
    /// for another iteration or fails, so the list ends there; an iteration every criterion
    /// satisfied lists them all. A criterion that reports no judge and no reviewer carries only
    /// its <c>kind</c> and <c>decision</c>. <c>reviewer.runId</c> is <see langword="null"/> when the
    /// call was refused before a run started, and <c>reviewer.agentVersion</c> is the version that run
    /// recorded (1 for an agent defined in code).
    /// </para>
    /// <para>
    /// The payload is written even when <c>RecordToolPayloads</c> is off: it holds no free text, and the
    /// <c>loop.iteration-completed</c> frame of the native agent stream, which is this event, would
    /// otherwise reach a client with nothing to read.
    /// </para>
    /// <para>
    /// 31, not 30: <see cref="ChildRunTimedOut"/> already holds 30 and
    /// <c>run_events.type</c> is a <c>smallint</c> column, so an existing
    /// member's numeric value can never be shifted.
    /// </para>
    /// </remarks>
    LoopIterationCompleted = 31,

    /// <summary>
    /// The run finished, but the session write that follows it lost a race and
    /// the session record was not changed. <c>Text</c> carries the session id. With a SQL
    /// history provider the turn's messages were already written to the conversation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run itself is <see cref="RunStatus.Completed"/> and that is the
    /// truthful status: the model was called, tokens were spent, an answer was
    /// produced. What failed is the session write that happens AFTER the run,
    /// and the caller was told — it received a 409.
    /// </para>
    /// <para>
    /// Before this event the conflict left no trace at all in the record:
    /// the operator saw two successful runs for the same session
    /// and the losing side existed only in the response the caller already
    /// consumed. When a session owner says a message went missing, the run
    /// record now carries the evidence.
    /// </para>
    /// <para>
    /// 32, not 30 or 31: <c>run_events.type</c> is a <c>smallint</c> column, so
    /// an existing member's numeric value can never be shifted.
    /// </para>
    /// </remarks>
    SessionWriteConflicted = 32,

    /// <summary>
    /// This run continues a workflow run by answering one of its pending human
    /// requests. <c>Text</c> carries the request id; <c>Payload</c> is
    /// <c>{"sourceRunId": "...", "requestId": "..."}</c>, the run that waited and the
    /// request this run answers.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Written right after <see cref="RunStarted"/> by every run that answers a
    /// request, whoever started it. The answer itself is not written here: it can
    /// hold anything the answering person typed, and the run event stream is readable
    /// by the client. Read the decision record from
    /// <c>GET /api/workflows/runs/{runId}/responses</c> of the source run.
    /// </para>
    /// <para>
    /// The payload is written even when <c>RecordToolPayloads</c> is off: it is the
    /// only place this run names its source.
    /// </para>
    /// <para>
    /// 33, not a lower free number: <c>run_events.type</c> is a <c>smallint</c>
    /// column, so an existing member's numeric value can never be shifted.
    /// </para>
    /// </remarks>
    WorkflowResponseApplied = 33,
}
