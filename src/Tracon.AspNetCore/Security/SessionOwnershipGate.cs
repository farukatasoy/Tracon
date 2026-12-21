using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Applies <see cref="TraconSessionOwnershipOptions"/> at the HTTP
/// boundary: narrows a listing to the caller, and refuses a single session
/// that belongs to somebody else.
/// </summary>
/// <remarks>
/// <para>
/// The sibling of <see cref="RunAuthorizationGate"/> and called the same way —
/// <strong>explicitly</strong>, from the body of every endpoint that reaches a
/// session, never as an endpoint filter. The endpoints that touch sessions do
/// not share one route shape, and each already produces its own
/// <c>404</c> body which a denial has to match byte for byte. A filter
/// could not write those bodies; this helper deliberately returns a
/// <see langword="bool"/> and lets each caller keep its own wording.
/// </para>
/// <para>
/// The two halves answer different questions on purpose:
/// </para>
/// <list type="bullet">
/// <item>
/// <description>
/// <see cref="ResolveListOwnerFilterAsync"/> narrows a LISTING. A caller who
/// satisfies <see cref="TraconSessionOwnershipOptions.ManagementPolicy"/>
/// gets today's whole-tenant listing, which is the only path by which a row
/// written before ownership existed stays reachable at all.
/// </description>
/// </item>
/// <item>
/// <description>
/// <see cref="DeniesAsync"/> guards ONE session on the session endpoints,
/// answering with each endpoint's own <c>404</c>. A management role buys no
/// access to an OWNED session here: it is a reason to see that a session
/// exists, never a reason to read one user's conversation as another user. It
/// does exempt the caller from
/// <see cref="TraconSessionOwnershipOptions.RefuseUnownedSessions"/>,
/// which refuses a row that belongs to nobody — there no user's conversation
/// can leak, and the same caller already sees that row in the management
/// listing.
/// </description>
/// </item>
/// <item>
/// <description>
/// <see cref="CheckRunSessionAsync"/> guards the run-STARTING endpoints, which
/// reach a session through a different door — continuing a conversation reads
/// its whole history back into the model. It answers <c>403</c>, the shape a
/// denied run start already uses.
/// </description>
/// </item>
/// </list>
/// <para>
/// A management policy that is not registered is the documented fallback and
/// is silent. A policy provider or requirement handler that THROWS is a
/// failure: it lands on the same refusing side, and it is written to the log
/// as an error (category <c>Tracon.SessionOwnership</c>).
/// </para>
/// </remarks>
internal static class SessionOwnershipGate
{
    /// <summary>The log category a failed management-policy evaluation is written under.</summary>
    internal const string LoggerCategory = "Tracon.SessionOwnership";

    /// <summary>
    /// Resolves the owner a session listing must be narrowed to.
    /// </summary>
    /// <param name="options">The ownership settings, or <see langword="null"/> when unregistered.</param>
    /// <param name="attribution">The identity pipeline the caller is read from.</param>
    /// <param name="httpContext">The request, used to evaluate the management policy.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The owner to filter by, or <see langword="null"/> to apply no owner
    /// filter — which happens when ownership is off, or when the caller
    /// satisfies the management policy.
    /// </returns>
    /// <remarks>
    /// <strong>Fail-closed in both directions.</strong> With ownership on
    /// and no identity resolvable, this returns a value that matches NOTHING
    /// rather than <see langword="null"/>: returning <see langword="null"/>
    /// would hand an unidentified caller the whole tenant's listing, which is
    /// the exact leak the option exists to close. Every failure of the
    /// management-policy evaluation — unregistered policy, throwing handler,
    /// no authorization services at all — also lands on the narrow side.
    /// </remarks>
    public static async ValueTask<string?> ResolveListOwnerFilterAsync(
        IOptionsMonitor<TraconSessionOwnershipOptions>? options,
        IRunAttributionContext? attribution,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (options?.CurrentValue is not { Enabled: true } settings)
        {
            return null;
        }

        if (await SatisfiesManagementPolicyAsync(settings, httpContext, sessionId: null).ConfigureAwait(false))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var userId = AuthorizationGateDiagnostics.ReadUserId(attribution, httpContext);

        // A caller with no resolvable identity owns nothing, so they see
        // nothing. The sentinel is an id no session can carry: RunLabels caps
        // a real identity at MaxUserIdLength, and this is longer.
        return userId ?? UnresolvableOwnerSentinel;
    }

    /// <summary>
    /// Answers whether the caller must be refused access to one session.
    /// </summary>
    /// <param name="options">The ownership settings, or <see langword="null"/> when unregistered.</param>
    /// <param name="attribution">The identity pipeline the caller is read from.</param>
    /// <param name="store">The session store the stored owner is read from.</param>
    /// <param name="sessionId">The session being reached.</param>
    /// <param name="httpContext">The request, used to evaluate the management policy.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the caller must get the endpoint's own
    /// "session not found" answer; <see langword="false"/> when the access may
    /// proceed.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Two cases deliberately do NOT deny, and both would break working
    /// deployments if they did:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// <description>
    /// <strong>The session does not exist.</strong> A session that was
    /// never opened is not refused here — the endpoint's own lookup
    /// answers it, and the voice endpoint legitimately opens a fresh session
    /// under an id nothing has written yet. Denying here would turn "not yet
    /// created" into "forbidden" and close that path.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <strong>The stored row is unowned, and the deployment has not asked for
    /// those to be refused.</strong> Every row written before ownership was
    /// turned on carries a <see langword="null"/> owner, and Tracon cannot
    /// invent one for a session it did not watch being opened. By default those
    /// rows keep exactly the tenant-wide reachability they had the day before
    /// the option was turned on; ownership is documented as not retroactive,
    /// and denying them would strand every conversation that was live at the
    /// moment of the flip. They are still absent from every owner-filtered
    /// LISTING, so they stop being discoverable.
    /// <see cref="TraconSessionOwnershipOptions.RefuseUnownedSessions"/>
    /// turns that default around and refuses them, and a caller who satisfies
    /// the management policy is exempt from that refusal.
    /// </description>
    /// </item>
    /// </list>
    /// <para>
    /// What IS denied: the row carries an owner and the caller is not that
    /// owner — including a caller with no resolvable identity at all, who can
    /// prove ownership of nothing. No policy exempts a caller from that one.
    /// </para>
    /// </remarks>
    public static async ValueTask<bool> DeniesAsync(
        IOptionsMonitor<TraconSessionOwnershipOptions>? options,
        IRunAttributionContext? attribution,
        ISessionStore store,
        string sessionId,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(httpContext);

        if (options?.CurrentValue is not { Enabled: true })
        {
            return false;
        }

        var record = await store.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);

        return await DeniesRecordAsync(options, attribution, record, httpContext).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads a session record once and checks ownership against it, avoiding a second store read by the endpoint.
    /// </summary>
    /// <param name="options">The ownership settings, or <see langword="null"/> when unregistered.</param>
    /// <param name="attribution">The identity pipeline the caller is read from.</param>
    /// <param name="store">The session store.</param>
    /// <param name="sessionId">The session being reached.</param>
    /// <param name="httpContext">The request, used to evaluate the management policy.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <c>(true, null)</c> when access is denied; <c>(false, record)</c> when access is allowed (where <c>record</c> may be
    /// <see langword="null"/> if the session does not exist).
    /// </returns>
    public static async ValueTask<(bool Denied, SessionRecord? Record)> TryLoadAsync(
        IOptionsMonitor<TraconSessionOwnershipOptions>? options,
        IRunAttributionContext? attribution,
        ISessionStore store,
        string sessionId,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(httpContext);

        var record = await store.GetAsync(sessionId, cancellationToken).ConfigureAwait(false);

        if (record is null)
        {
            return (false, null);
        }

        if (await DeniesRecordAsync(options, attribution, record, httpContext).ConfigureAwait(false))
        {
            return (true, null);
        }

        return (false, record);
    }

    /// <summary>Answers whether the caller must be refused access to an already-loaded session record.</summary>
    public static async ValueTask<bool> DeniesRecordAsync(
        IOptionsMonitor<TraconSessionOwnershipOptions>? options,
        IRunAttributionContext? attribution,
        SessionRecord? record,
        HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (options?.CurrentValue is not { Enabled: true } settings || record is null)
        {
            return false;
        }

        if (record.OwnerId is not { } ownerId)
        {
            return settings.RefuseUnownedSessions &&
                   !await SatisfiesManagementPolicyAsync(settings, httpContext, record.Id).ConfigureAwait(false);
        }

        var userId = AuthorizationGateDiagnostics.ReadUserId(attribution, httpContext);

        return !string.Equals(ownerId, userId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Answers whether the caller must be refused the deletion of a workflow's session: an id no session record carries,
    /// anchored by the root workflow runs that carry it.
    /// </summary>
    /// <param name="options">The ownership settings, or <see langword="null"/> when unregistered.</param>
    /// <param name="attribution">The identity pipeline the caller is read from.</param>
    /// <param name="workflowRuns">The root workflow runs that carry the id; at least one.</param>
    /// <param name="httpContext">The request, used to evaluate the management policy.</param>
    /// <returns>
    /// <see langword="true"/> when the caller must get the endpoint's own "session not found" answer;
    /// <see langword="false"/> when the deletion may proceed.
    /// </returns>
    /// <remarks>
    /// Each run is judged the way <see cref="DeniesAsync"/> judges a session record: a run of another user denies, with no
    /// exemption; a run with no user denies only while
    /// <see cref="TraconSessionOwnershipOptions.RefuseUnownedSessions"/> is on, and a caller who satisfies the management
    /// policy is exempt from that refusal. Letting the owner of any one run delete would let a user erase what another
    /// user's steps kept under the same id.
    /// </remarks>
    public static async ValueTask<bool> DeniesWorkflowSessionAsync(
        IOptionsMonitor<TraconSessionOwnershipOptions>? options,
        IRunAttributionContext? attribution,
        IReadOnlyList<RunRecord> workflowRuns,
        HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(workflowRuns);
        ArgumentNullException.ThrowIfNull(httpContext);

        if (options?.CurrentValue is not { Enabled: true } settings)
        {
            return false;
        }

        var userId = AuthorizationGateDiagnostics.ReadUserId(attribution, httpContext);
        var hasUnowned = false;

        foreach (var run in workflowRuns)
        {
            if (run.UserId is not { } owner)
            {
                hasUnowned = true;

                continue;
            }

            if (!string.Equals(owner, userId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return hasUnowned
            && settings.RefuseUnownedSessions
            && !await SatisfiesManagementPolicyAsync(settings, httpContext, workflowRuns[0].SessionId).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers whether the caller must not see the totals of the whole tenant beside one session: the size of the session
    /// workspaces of every user.
    /// </summary>
    /// <param name="options">The ownership settings, or <see langword="null"/> when unregistered.</param>
    /// <param name="httpContext">The request, used to evaluate the management policy.</param>
    /// <returns>
    /// <see langword="true"/> when ownership is on and the caller does not satisfy the management policy;
    /// <see langword="false"/> when ownership is off, or the caller manages sessions.
    /// </returns>
    /// <remarks>
    /// With ownership on, a user sees only the sessions it owns, and a tenant total would tell it how much the other users
    /// keep. A caller who manages sessions already sees every session of the tenant. Every failure of the policy evaluation
    /// lands on the hiding side.
    /// </remarks>
    public static async ValueTask<bool> HidesTenantTotalsAsync(
        IOptionsMonitor<TraconSessionOwnershipOptions>? options,
        HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        return options?.CurrentValue is { Enabled: true } settings
            && !await SatisfiesManagementPolicyAsync(settings, httpContext, sessionId: null).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers whether a run that names a session may start.
    /// </summary>
    /// <param name="options">The ownership settings, or <see langword="null"/> when unregistered.</param>
    /// <param name="attribution">The identity pipeline the caller is read from.</param>
    /// <param name="store">The session store the stored owner is read from.</param>
    /// <param name="runs">The run store the owners of a workflow's session are read from.</param>
    /// <param name="sessionId">The session the run would continue, or <see langword="null"/> for a sessionless run.</param>
    /// <param name="httpContext">The request, used to log an identity that cannot be read.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The <c>403</c> to return if the run may not start; otherwise <see langword="null"/>.</returns>
    /// <remarks>
    /// <para>
    /// Checked at the run-STARTING endpoints, and not only at the session
    /// endpoints, because a run is a way of reading a session: continuing
    /// somebody else's conversation replays its history into the model and
    /// appends to it. Gating <c>GET /api/sessions/{id}</c> alone would leave
    /// the wider door open.
    /// </para>
    /// <para>
    /// It is also checked HERE rather than inside
    /// <c>AgentSessionManager</c>, where the invariant would cover every
    /// caller at once. The manager serves background work too — an approval
    /// resume, a run continuation — and that work has no caller whose identity
    /// could be compared against the row. Refusing there would fail those jobs
    /// permanently on every retry. "Whose request is this" is a question only
    /// the HTTP boundary can ask.
    /// </para>
    /// <para>
    /// Three answers, deliberately: an owned session that is not the caller's
    /// is refused; a session that does not exist yet is refused only when
    /// nothing can be resolved to own it; and an UNOWNED row is refused only
    /// while
    /// <see cref="TraconSessionOwnershipOptions.RefuseUnownedSessions"/> is
    /// on, with no management exemption — that exemption lets support READ a
    /// legacy conversation, not append to one. A run against a FRESH id by an
    /// identified caller proceeds and claims the session, which is how every
    /// owned session is born.
    /// </para>
    /// <para>
    /// An id with no record that root workflow runs carry is a workflow's
    /// session: each of those runs is judged like a record, by its user. The
    /// session workspace and conversation memory are keyed by the session id,
    /// so a run started under another user's workflow session, agent or
    /// workflow alike, would reach what that workflow's steps kept.
    /// </para>
    /// <para>
    /// A refusal here confirms that the named session exists — a fresh id
    /// proceeds, an owned one does not. That is unavoidable on this surface:
    /// the alternative is to refuse fresh ids too, which would forbid opening
    /// any session at all. The identity-hiding <c>404</c> is kept where it CAN
    /// be kept, on the session resource endpoints, and the run surface follows
    /// the <c>403</c> shape a denied run start already uses.
    /// </para>
    /// </remarks>
    public static async ValueTask<ProblemHttpResult?> CheckRunSessionAsync(
        IOptionsMonitor<TraconSessionOwnershipOptions>? options,
        IRunAttributionContext? attribution,
        ISessionStore store,
        IRunStore runs,
        string? sessionId,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(httpContext);

        var verdict = await RunAdmissionRules
            .CheckSessionAsync(
                options?.CurrentValue,
                store,
                runs,
                sessionId,
                () => AuthorizationGateDiagnostics.ReadUserId(attribution, httpContext),
                cancellationToken)
            .ConfigureAwait(false);

        return verdict switch
        {
            SessionOwnershipVerdict.OwnerRequired => Refused(
                "Session owner required",
                RunAdmissionRules.SessionOwnerRequiredDetail(sessionId!)),

            // 🚨 One refusal for "not yours" and "nobody's", word for word: wording that told the two apart would
            // let a caller learn which sessions predate ownership.
            SessionOwnershipVerdict.NotAuthorized => RefusedAsAnotherUsers(),
            _ => null,
        };
    }

    /// <summary>
    /// Builds the single refusal both "not yours" and "nobody's" answer with
    /// on a run-starting endpoint.
    /// </summary>
    /// <returns>The <c>403</c> to return.</returns>
    private static ProblemHttpResult RefusedAsAnotherUsers()
        => Refused(
            "Session not authorized",
            RunAdmissionRules.SessionNotAuthorizedDetail);

    /// <summary>
    /// Builds the <c>403</c> an ownership refusal returns from a run-starting
    /// endpoint.
    /// </summary>
    /// <param name="title">The problem title.</param>
    /// <param name="detail">The problem detail.</param>
    /// <returns>The problem response.</returns>
    /// <remarks>
    /// The <c>errorType</c> extension is what makes the refusal MACHINE
    /// readable, and it has to be the same value
    /// <see cref="TraconSessionOwnerRequiredException"/> writes when the
    /// same refusal is raised deeper, at the write itself. Two spellings of one
    /// decision would force a client to match on prose.
    /// </remarks>
    private static ProblemHttpResult Refused(string title, string detail)
        => TypedResults.Problem(
            title: title,
            detail: detail,
            statusCode: StatusCodes.Status403Forbidden,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["errorType"] = TraconSessionOwnerRequiredException.SessionOwnerRequiredErrorType,
            });

    /// <summary>
    /// An owner value no real session can carry, used to make an
    /// unidentified caller's listing empty instead of unfiltered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Longer than <see cref="RunLabels.MaxUserIdLength"/>, so
    /// <see cref="RunAttributionReader"/> would have rejected it as an
    /// identity long before it could ever be written to a row.
    /// </para>
    /// <para>
    /// The filler is written as an ESCAPE and is deliberately neither a space
    /// nor a raw control character. A space-only sentinel would match a row
    /// whose owner is an empty string or a run of spaces on SQL Server, which
    /// ignores trailing spaces when comparing <c>nvarchar</c> (ANSI padding) -
    /// silently, on that provider alone, and in exactly the listing this value
    /// exists to keep empty. A raw unprintable byte would compare correctly but
    /// makes the source itself unreadable: tools treat a file containing one as
    /// binary and stop reporting matches in it, so the next reader cannot even
    /// grep for this field.
    /// </para>
    /// </remarks>
    private static readonly string UnresolvableOwnerSentinel =
        new('\uFFFD', RunLabels.MaxUserIdLength + 1);

    /// <summary>
    /// Evaluates the management policy for the current caller, failing closed
    /// on every uncertainty.
    /// </summary>
    /// <param name="settings">The ownership settings.</param>
    /// <param name="httpContext">The request.</param>
    /// <param name="sessionId">The session being reached, or <see langword="null"/> for a listing.</param>
    /// <returns><see langword="true"/> only when the policy is registered AND succeeds.</returns>
    /// <remarks>
    /// Two different answers used to share one silent <c>catch</c>: a policy
    /// that is not registered (the documented fallback, common in a setup that
    /// registers no role policies) and a consumer's provider or requirement
    /// handler that threw. The name is therefore resolved first, so the
    /// fallback stays silent and only a real failure is logged. The lookup
    /// stays INSIDE the <c>try</c>: resolving the name runs the consumer's
    /// provider too, and a lookup that escaped would turn the fail-closed
    /// narrowing into a <c>500</c>.
    /// </remarks>
    private static async ValueTask<bool> SatisfiesManagementPolicyAsync(
        TraconSessionOwnershipOptions settings,
        HttpContext httpContext,
        string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(settings.ManagementPolicy))
        {
            return false;
        }

        // A caller acting on another tenant evaluates the management policy lazily in its own tenant when a session
        // endpoint actually asks, and caches the answer on the request. Evaluating inside the target tenant would not
        // find a grant bound to the caller's own tenant, and evaluating eagerly on every cross-tenant request would
        // invoke (and log errors from) a throwing policy on non-session endpoints.
        if (TargetTenantRequestContext.GetOwnTenant(httpContext) is { } ownTenant)
        {
            if (TargetTenantRequestContext.TryGetManagesSessions(httpContext, out var cached))
            {
                return cached;
            }

            bool manages;

            using (AmbientTenantScope.Suspend())
            {
                manages = await EvaluateManagementPolicyAsync(settings.ManagementPolicy, httpContext, sessionId)
                    .ConfigureAwait(false);
            }

            TargetTenantRequestContext.SetManagesSessions(httpContext, manages);

            return manages;
        }

        return await EvaluateManagementPolicyAsync(settings.ManagementPolicy, httpContext, sessionId).ConfigureAwait(false);
    }

    /// <summary>
    /// Evaluates the management policy for a caller about to act on another tenant, while its own tenant is still in
    /// effect.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <returns>
    /// <see langword="true"/> only when ownership is on, the policy is registered and it succeeds; nothing is evaluated
    /// when ownership is off.
    /// </returns>
    public static async ValueTask<bool> SatisfiesManagementPolicyInOwnTenantAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (httpContext.RequestServices.GetService<IOptionsMonitor<TraconSessionOwnershipOptions>>()?.CurrentValue is not
            { Enabled: true } settings || string.IsNullOrWhiteSpace(settings.ManagementPolicy))
        {
            return false;
        }

        return await EvaluateManagementPolicyAsync(settings.ManagementPolicy, httpContext, sessionId: null).ConfigureAwait(false);
    }

    private static async ValueTask<bool> EvaluateManagementPolicyAsync(
        string policyName,
        HttpContext httpContext,
        string? sessionId)
    {
        var services = httpContext.RequestServices;
        var provider = services.GetService<IAuthorizationPolicyProvider>();
        var authorization = services.GetService<IAuthorizationService>();

        if (provider is null || authorization is null)
        {
            return false;
        }

        try
        {
            var policy = await provider.GetPolicyAsync(policyName).ConfigureAwait(false);

            if (policy is null)
            {
                // Not registered: the caller is an ordinary user. Documented,
                // and not a fault — no log line.
                return false;
            }

            var result = await authorization
                .AuthorizeAsync(httpContext.User, resource: null, policy)
                .ConfigureAwait(false);

            return result.Succeeded;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, httpContext.RequestAborted))
        {
            // A consumer's provider or requirement handler failed. It may not
            // hand out an unfiltered listing, and it may not stay invisible.
            AuthorizationGateDiagnostics.CreateLogger(httpContext, LoggerCategory).LogError(
                exception,
                "Evaluating the session management policy '{PolicyName}' threw (session '{SessionId}'). " +
                "The caller is treated as not satisfying it (fail-closed).",
                policyName,
                sessionId);

            return false;
        }
    }
}
