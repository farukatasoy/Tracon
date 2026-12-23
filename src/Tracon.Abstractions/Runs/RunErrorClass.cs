using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Tracon;

/// <summary>
/// A run error's class.
/// </summary>
/// <remarks>
/// <para>
/// The taxonomy is kept small and stable. <see cref="Unknown"/> is not a
/// failure but a measurement tool: a classifier that finds no matching rule
/// does NOT GUESS an error's class, it writes into this bucket. A high
/// proportion here shows the taxonomy is incomplete.
/// </para>
/// <para>
/// Written <strong>as a name</strong> in JSON; stored as <c>smallint</c> in
/// the database (the same pattern as every other <c>runs</c> enum, for
/// example <see cref="RunKind"/>). Once assigned, numeric values are
/// <strong>never renumbered</strong>: they are stored permanently in past
/// rows. A new class is added to the end of the list, not inserted in order.
/// </para>
/// </remarks>
[Description("The class of a run error: a small, stable set; Unknown means no rule matched.")]
[JsonConverter(typeof(JsonStringEnumConverter<RunErrorClass>))]
public enum RunErrorClass
{
    /// <summary>Matched no rule. Not a failure, a measurement tool.</summary>
    Unknown = 0,

    /// <summary>
    /// The model provider or an HTTP call failed: a 5xx, a 4xx, or a
    /// connection failure that is not a timeout.
    /// </summary>
    /// <remarks>
    /// This class tells which fault occurred, not whether a retry helps. A
    /// permanent 4xx (any 4xx except 408 and 429, for example a 401 or a 404)
    /// is in this class too, and a workflow node retry and the model fallback
    /// chain never repeat it.
    /// </remarks>
    ProviderError = 1,

    /// <summary>The circuit breaker is open (<see cref="TraconProviderUnavailableException"/>).</summary>
    ProviderUnavailable = 2,

    /// <summary>The provider returned 429.</summary>
    RateLimited = 3,

    /// <summary>
    /// A Tracon quota was exhausted, a tenant's quota refused new work inside a run
    /// tree that was already running (<see cref="TraconTenantQuotaExceededException"/>),
    /// or a run tree's token, cost, or time budget ran out mid-run
    /// (<see cref="TraconRunBudgetExceededException"/>), or a Handoff workflow run made more handoffs than
    /// <see cref="WorkflowDefinition.MaxHandoffs"/> allows (error type <c>handoff_limit_exceeded</c>).
    /// </summary>
    QuotaExceeded = 4,

    /// <summary>
    /// The model response was cut off by the <strong>provider's</strong>
    /// safety/content filter.
    /// </summary>
    /// <remarks>
    /// This is NOT the class for a decision made by Tracon's own guard;
    /// see <see cref="ContentBlocked"/>. Merging the two would make the
    /// operator lose the distinction between "the model refused" and "our
    /// policy refused." A filtered response whose final turn already has text does not fail
    /// its run; the run records a <see cref="RunEventCustomTypes.OutputFiltered"/>
    /// event instead.
    /// </remarks>
    ContentFiltered = 5,

    /// <summary>A tool threw an exception.</summary>
    ToolError = 6,

    /// <summary>The run exceeded its time limit.</summary>
    Timeout = 7,

    /// <summary>The agent definition failed to compile.</summary>
    CompilationFailed = 8,

    // 🚨 9 is a RETIRED GAP, never a free slot. It held BudgetExceeded ("the
    // tree or context budget was exceeded"), which no code path could produce:
    // when the tree budget runs out ChildAgentInvoker returns text to the model
    // instead of throwing, so the run ends successfully. The member still
    // reached consumers through the OpenAPI document, the TypeScript schema and
    // both UI dictionaries, advertising a state that never occurred. (A
    // workflow step that hits the budget throws TraconRunBudgetExceededException,
    // which is QuotaExceeded, not this.) It was
    // removed while PublicAPI.Shipped.txt was still empty. Reusing 9
    // would give stored records and older clients a second, conflicting
    // meaning. RunErrorClassContractTests pins this.

    /// <summary>Cancelled.</summary>
    Canceled = 10,

    /// <summary>
    /// The content was blocked by Tracon's own <see cref="IContentGuard"/>
    /// policy (<see cref="TraconContentBlockedException"/>).
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="ContentFiltered"/>: the cause is not the
    /// provider but the installation's own rule set. The corresponding action
    /// is also different — one calls for loosening provider settings, the
    /// other for reviewing the policy.
    /// </remarks>
    ContentBlocked = 11,

    /// <summary>
    /// The process running the run disappeared without ever talking to the
    /// provider (example: an <c>agent.RunAsync</c> crash with no retry).
    /// </summary>
    /// <remarks>
    /// Only orphaned-run reconciliation falls into this class.
    /// Every other class relies on a response from the provider/tool/quota;
    /// this one requires a separate class because NO response was ever received.
    /// </remarks>
    Infrastructure = 12,

    /// <summary>
    /// A tool call did not settle within its configured timeout
    /// (<see cref="TraconToolTimeoutException"/>).
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Canceled"/>: the wrapper's own linked
    /// cancellation looks identical to a user cancellation at the exception
    /// type level (<see cref="OperationCanceledException"/>), and merging the
    /// two would hide the reason for every tool timeout behind "the user
    /// canceled". This class does not fail a run — the run continues with a
    /// tool error — but the taxonomy applies wherever this exception's stable
    /// identity is classified.
    /// </remarks>
    ToolTimeout = 13,

    /// <summary>
    /// The response failed structured output validation
    /// (<see cref="TraconStructuredResponseException"/>).
    /// </summary>
    StructuredResponseInvalid = 14,

    /// <summary>
    /// A harness loop reached its iteration ceiling while a criterion still asked for
    /// another iteration, and its <see cref="LoopSettings.OnExhausted"/> fails the run
    /// (<see cref="TraconLoopUnsatisfiedException"/>).
    /// </summary>
    /// <remarks>
    /// A quality rejection, not a fault: the agent and its model answered. A criterion
    /// that THROWS under <see cref="LoopSettings.OnCriterionError"/> keeps its own class
    /// (for an unreachable judge, <see cref="ProviderUnavailable"/> or
    /// <see cref="Timeout"/>), so a provider outage is never counted here.
    /// </remarks>
    LoopUnsatisfied = 15,

    /// <summary>
    /// The model stopped at its output token limit before a structured (JSON) response
    /// was complete (<see cref="TraconOutputTruncatedException"/>).
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="StructuredResponseInvalid"/>: the model did not write
    /// the wrong JSON, it ran out of room. The action is to raise
    /// <see cref="ModelBinding.MaxOutputTokens"/>, not to change the prompt or the
    /// schema, and a repair turn would hit the same limit again, so none runs. A
    /// plain-text response cut off at the limit does not fail its run; the run
    /// records a <see cref="RunEventCustomTypes.OutputTruncated"/> event instead.
    /// </remarks>
    OutputTruncated = 16,

    /// <summary>
    /// The tenant's provider rules refused the call before it left the process: the
    /// tenant's egress policy does not allow the provider, or the tenant has its own
    /// credential for a provider path that cannot use it, or a binding whose key has
    /// no value. The error type is <c>tenant_provider_refused</c>.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="CompilationFailed"/> and <see cref="ProviderError"/>:
    /// no provider was called, and the agent definition is not at fault. The action is
    /// to change the tenant's egress policy or provider binding. The model, a fallback,
    /// the summarizer, image generation, speech, embeddings and live voice all report
    /// it the same way, and a retry never repeats it.
    /// </remarks>
    TenantProviderRefused = 17,

    /// <summary>
    /// The response asked for input that Tracon cannot carry back to the caller: a
    /// Microsoft.Extensions.AI <c>InputRequestContent</c> other than a tool approval request
    /// (<see cref="TraconInputRequestException"/>).
    /// </summary>
    /// <remarks>
    /// The chat client, an agent extension or a framework layer produced it. No answer can be sent back,
    /// so the run fails instead of ending <see cref="RunStatus.Completed"/> with an open question. A
    /// workflow node retry and the job queue do not repeat it.
    /// </remarks>
    InputRequestUnsupported = 18,

    /// <summary>
    /// A content guard could not inspect the content (<see cref="TraconContentGuardException"/>): its
    /// service answered with an error or did not answer, or the guard itself threw. The content was not let
    /// through.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="ProviderError"/> and <see cref="ContentBlocked"/>: the model provider is not
    /// at fault, and no guard decided anything about the content. The model fallback chain does not move to
    /// its next link, because every link asks the same guard. A workflow node retry and the job queue treat it
    /// as transient. The action is to check the guard's service.
    /// </remarks>
    ContentGuardFailed = 19,
}
