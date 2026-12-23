namespace Tracon;

/// <summary>
/// Queues user messages for delivery into running agent runs within the current tenant.
/// </summary>
/// <remarks>
/// <para>
/// This service is the single entry point shared by the HTTP endpoint and embedded host code.
/// It checks the run's tenant, status, kind, and definition opt-in before writing to
/// <see cref="IRunInjectionStore"/>.
/// </para>
/// <para>
/// <strong>Tenant behavior — ambient tenant.</strong> Resolves the target run within the current
/// <c>ITenantContext</c> and reports <see cref="RunInjectionOutcome.NotFound"/> for runs
/// belonging to another tenant.
/// </para>
/// <para>
/// <strong>Lifetime — scoped.</strong> Registered scoped per request or host scope so it
/// reads the caller's tenant and attribution contexts.
/// </para>
/// <para>
/// <strong>Delivery semantics — best-effort.</strong> Accepted messages are persisted as pending and
/// claimed before the next model call; accepting a message does not guarantee delivery if
/// the run ends before making another model call.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class SteerRun(IRunInjectionService injections)
/// {
///     public async ValueTask SendAsync(Guid runId, string message, CancellationToken cancellationToken)
///     {
///         var result = await injections.InjectAsync(runId, message, cancellationToken);
///
///         if (result.Outcome == RunInjectionOutcome.Accepted)
///         {
///             Console.WriteLine($"Queued injection {result.Injection!.Id}");
///         }
///     }
/// }
/// </code>
/// </example>
public interface IRunInjectionService
{
    /// <summary>
    /// Validates and enqueues a user message for delivery on the next model call of <paramref name="runId"/>.
    /// </summary>
    /// <param name="runId">The target run identifier.</param>
    /// <param name="text">The user message text to deliver.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The outcome and, when accepted, the stored injection.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="runId"/> is empty, or <paramref name="text"/> is empty, whitespace,
    /// or longer than <see cref="RunInjection.MaxTextLength"/> characters.
    /// </exception>
    /// <exception cref="TraconAgentSourceException">
    /// An agent source failed while the run's agent was looked up, so whether the agent allows injection is not known.
    /// </exception>
    ValueTask<RunInjectionResult> InjectAsync(Guid runId, string text, CancellationToken cancellationToken = default);
}

/// <summary>The result of attempting to inject a message into a run.</summary>
public enum RunInjectionOutcome
{
    /// <summary>The message was stored and awaits the next model call.</summary>
    Accepted = 0,

    /// <summary>The run does not exist in the current tenant.</summary>
    NotFound = 1,

    /// <summary>The run is not queued or running (for example, already ended or awaiting input or approval).</summary>
    NotRunning = 2,

    /// <summary>The run is not an agent run backed by a definition with message injection enabled.</summary>
    NotEnabled = 3,

    /// <summary>The run already holds <see cref="RunInjection.MaxPendingPerRun"/> pending messages.</summary>
    QueueFull = 4,
}

/// <summary>The outcome of <see cref="IRunInjectionService.InjectAsync"/>.</summary>
public sealed record RunInjectionResult
{
    /// <summary>Gets the outcome of the injection request.</summary>
    public required RunInjectionOutcome Outcome { get; init; }

    /// <summary>Gets the stored injection when <see cref="Outcome"/> is <see cref="RunInjectionOutcome.Accepted"/>.</summary>
    public RunInjection? Injection { get; init; }
}
