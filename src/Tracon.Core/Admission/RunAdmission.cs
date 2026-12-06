using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Asks the three questions Tracon's own HTTP endpoints ask before a run starts, for a caller that runs an
/// agent in process: may this user start this agent, may this user continue this session, and does the tenant
/// still have quota.
/// </summary>
/// <remarks>
/// <para>
/// An agent obtained from <see cref="IAgentCatalog.ResolveAsync"/> and run with <c>RunAsync</c> is recorded
/// and its tools are authorized, but nothing in that path asks these questions: the checks sit in front of
/// the HTTP endpoints, because the work that starts without a caller (queued runs, approval resumes,
/// scheduled triggers) has no identity to check. A host that runs agents on behalf of a user calls
/// <see cref="CheckAsync(string, string?, CancellationToken)"/> itself, first, and starts the run only when the answer allows it.
/// </para>
/// <para>
/// The answer is the same one the HTTP endpoints give: the registered <see cref="IRunAuthorizationHandler"/>
/// decides first (a handler that throws denies the run), then session ownership, then the tenant's quota.
/// The tenant comes from <see cref="ITenantContext"/>. The user comes from <see cref="AmbientRunAttributionScope"/>
/// when one is open and otherwise from <see cref="IRunAttributionContext"/>, which is the identity the session
/// manager records as the owner of a session it opens, so the user who passes the check is the user who owns
/// the session.
/// </para>
/// <para>
/// Nothing here runs a model, opens a session or spends quota. The quota is read at the door and counts runs
/// that already ended, so a burst of simultaneous callers can pass it together by the work that was running when
/// the limit was reached.
/// </para>
/// </remarks>
public sealed class RunAdmission
{
    private readonly IRunAuthorizationHandler _handler;
    private readonly ITenantContext _tenants;
    private readonly IRunAttributionContext? _attribution;
    private readonly IOptionsMonitor<TraconSessionOwnershipOptions>? _ownership;
    private readonly ISessionStore _sessions;
    private readonly IRunStore _runs;
    private readonly QuotaEnforcer? _quota;
    private readonly ILogger _logger;

    internal RunAdmission(
        IRunAuthorizationHandler handler,
        ITenantContext tenants,
        IRunAttributionContext? attribution,
        IOptionsMonitor<TraconSessionOwnershipOptions>? ownership,
        ISessionStore sessions,
        IRunStore runs,
        QuotaEnforcer? quota,
        ILogger<RunAdmission>? logger)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(tenants);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(runs);

        _handler = handler;
        _tenants = tenants;
        _attribution = attribution;
        _ownership = ownership;
        _sessions = sessions;
        _runs = runs;
        _quota = quota;
        _logger = logger ?? NullLogger<RunAdmission>.Instance;
    }

    /// <summary>Checks whether the current user may start a run of an agent, optionally on a session.</summary>
    /// <param name="agentName">The name of the agent the run would start.</param>
    /// <param name="sessionId">
    /// The session the run would continue or open, or <see langword="null"/> for a run that keeps no session.
    /// </param>
    /// <param name="cancellationToken">The cancellation token of the caller.</param>
    /// <returns>
    /// The decision. A refusal is a value, not an exception: it is an expected answer, as it is for
    /// <see cref="IRunAuthorizationHandler"/>.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="agentName"/> is blank.</exception>
    /// <exception cref="OperationCanceledException">The caller's own token was canceled.</exception>
    public ValueTask<RunAdmissionDecision> CheckAsync(
        string agentName,
        string? sessionId = null,
        CancellationToken cancellationToken = default)
        => CheckAsync(RunChannel.Embedded, agentName, sessionId, cancellationToken);

    /// <summary>Checks a run start the way <see cref="CheckAsync(string, string?, CancellationToken)"/> does, for a surface of Tracon's own.</summary>
    /// <param name="channel">The surface that asks; the handler reads it as <see cref="RunAuthorizationRequest.Channel"/>.</param>
    /// <param name="agentName">The name of the agent the run would start.</param>
    /// <param name="sessionId">The session the run would continue or open, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token of the caller.</param>
    /// <returns>The decision.</returns>
    /// <remarks>
    /// The public overload says <see cref="RunChannel.Embedded"/>: the host's own code is the caller. A surface Tracon
    /// serves itself (the voice socket) names its own channel, so a handler can tell the two apart.
    /// </remarks>
    internal async ValueTask<RunAdmissionDecision> CheckAsync(
        RunChannel channel,
        string agentName,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);

        var tenantId = _tenants.TenantId;
        var userId = ReadUserId();

        var request = new RunAuthorizationRequest
        {
            TenantId = tenantId,
            AgentName = agentName,
            SessionId = sessionId,
            UserId = userId,
            Access = RunAccess.Start,
            Channel = channel,
        };

        var outcome = await RunAdmissionRules.AuthorizeStartAsync(_handler, request, cancellationToken).ConfigureAwait(false);

        if (outcome.Failure is { } failure)
        {
            _logger.LogError(
                failure,
                "The registered run authorization handler threw while checking agent '{AgentName}' for tenant '{TenantId}'; the run is denied.",
                agentName,
                tenantId);

            return Denied(RunAdmissionDenial.NotAuthorized, RunAdmissionRules.FailedCheckDetail);
        }

        if (!outcome.IsAllowed)
        {
            return Denied(RunAdmissionDenial.NotAuthorized, outcome.Reason ?? RunAdmissionRules.HandlerDeniedDetail);
        }

        var ownership = await RunAdmissionRules
            .CheckSessionAsync(_ownership?.CurrentValue, _sessions, _runs, sessionId, () => userId, cancellationToken)
            .ConfigureAwait(false);

        switch (ownership)
        {
            case SessionOwnershipVerdict.OwnerRequired:
                return Denied(
                    RunAdmissionDenial.SessionOwnerRequired,
                    RunAdmissionRules.SessionOwnerRequiredDetail(sessionId!));

            case SessionOwnershipVerdict.NotAuthorized:
                return Denied(RunAdmissionDenial.SessionNotAuthorized, RunAdmissionRules.SessionNotAuthorizedDetail);

            case SessionOwnershipVerdict.Allowed:
            default:
                break;
        }

        if (_quota is null)
        {
            return RunAdmissionDecision.Allowed;
        }

        var quota = await _quota.CheckAsync(tenantId, agentName, cancellationToken).ConfigureAwait(false);

        return quota.IsAllowed
            ? RunAdmissionDecision.Allowed
            : new RunAdmissionDecision
            {
                IsAllowed = false,
                Denial = RunAdmissionDenial.QuotaExceeded,
                Reason = quota.Reason ?? RunAdmissionRules.QuotaExceededDetail,
                QuotaMetric = quota.Metric,
                QuotaPeriod = quota.Period,
                QuotaLimit = quota.Limit,
                QuotaUsed = quota.Used,
                QuotaResetsAt = quota.ResetsAt,
                QuotaAgentName = quota.AgentName,
            };
    }

    /// <summary>
    /// Checks whether the current user may continue a run: resume it from a checkpoint, or answer a request it waits on.
    /// </summary>
    /// <param name="sourceRunId">The run that is resumed or answered: the source run, which is never rewritten.</param>
    /// <param name="cancellationToken">The cancellation token of the caller.</param>
    /// <returns>
    /// The decision. A refusal is a value, not an exception. A run that does not exist for this tenant, or belongs to
    /// another one, is <see cref="RunAdmissionDecision.Allowed"/>: the handler is never asked about another tenant's run,
    /// and the workflow queue answers "not found" for it, as the HTTP endpoints do.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="sourceRunId"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">The caller's own token was canceled.</exception>
    /// <remarks>
    /// <para>
    /// Resuming or answering opens a NEW run from somebody's checkpoint, so the registered
    /// <see cref="IRunAuthorizationHandler"/> is asked the question the HTTP resume and respond endpoints ask: a
    /// <see cref="RunAccess.Start"/> that names the SOURCE run in <see cref="RunAuthorizationRequest.RunId"/> (with its agent
    /// and session), on the channel <see cref="RunChannel.Embedded"/>. A rule such as "a user continues only their own
    /// runs" is judged from that run id; <see cref="CheckAsync(string, string?, CancellationToken)"/> carries none, so a
    /// handler that applies such a rule would allow what the HTTP endpoints refuse.
    /// </para>
    /// <para>
    /// Only the handler is asked, as on the HTTP endpoints: a resume or an answer is not a new run for the tenant's quota,
    /// and the session is the source run's own.
    /// </para>
    /// </remarks>
    public async ValueTask<RunAdmissionDecision> CheckContinuationAsync(
        Guid sourceRunId,
        CancellationToken cancellationToken = default)
    {
        if (sourceRunId == Guid.Empty)
        {
            throw new ArgumentException("The source run identifier must not be empty.", nameof(sourceRunId));
        }

        var tenantId = _tenants.TenantId;

        if (await _runs.GetRunAsync(sourceRunId, cancellationToken).ConfigureAwait(false) is not { } source ||
            !string.Equals(source.TenantId, tenantId, StringComparison.Ordinal))
        {
            return RunAdmissionDecision.Allowed;
        }

        var request = RunAdmissionRules.ResourceRequest(
            tenantId,
            source.Id,
            source.AgentName,
            source.SessionId,
            ReadUserId(),
            RunAccess.Start,
            RunChannel.Embedded);

        var outcome = await RunAdmissionRules.AuthorizeStartAsync(_handler, request, cancellationToken).ConfigureAwait(false);

        if (outcome.Failure is { } failure)
        {
            _logger.LogError(
                failure,
                "The registered run authorization handler threw while checking the continuation of run '{RunId}' for tenant '{TenantId}'; the run is denied.",
                sourceRunId,
                tenantId);

            return Denied(RunAdmissionDenial.NotAuthorized, RunAdmissionRules.FailedCheckDetail);
        }

        return outcome.IsAllowed
            ? RunAdmissionDecision.Allowed
            : Denied(RunAdmissionDenial.NotAuthorized, outcome.Reason ?? RunAdmissionRules.HandlerDeniedDetail);
    }

    private static RunAdmissionDecision Denied(RunAdmissionDenial denial, string reason)
        => new() { IsAllowed = false, Denial = denial, Reason = reason };

    private string? ReadUserId()
    {
        if (AmbientRunAttributionScope.IsActive)
        {
            return AmbientRunAttributionScope.CurrentUserId;
        }

        var (userId, _) = RunAttributionReader.Read(
            _attribution,
            (message, exception) => _logger.LogWarning(
                exception,
                "{Message} The admission check treats the caller as having no identity.",
                message));

        return userId;
    }
}
