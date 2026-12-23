using System.Text;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the rationale is the same as in
// AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

/// <summary>
/// The endpoints that read a session's workspace: the files the agents of a session wrote with their file tools.
/// </summary>
/// <remarks>
/// <para>
/// They live with the other session endpoints so that every refusal comes from the one <c>SessionNotFound</c> factory:
/// a session that does not exist, one the authorization handler denies and another user's session must answer byte for
/// byte alike.
/// </para>
/// <para>
/// They only read. Writing a file from outside a run would give an operator a way to steer what the agent reads next,
/// and deleting one is a destructive act that needs a role, a scope and an audit line of its own.
/// </para>
/// </remarks>
internal static partial class SessionEndpoints
{
    /// <summary>The default page size of the file listing.</summary>
    private const int DefaultWorkspaceTake = 100;

    /// <summary>The largest page size of the file listing; a larger value is clamped, not refused.</summary>
    private const int MaxWorkspaceTake = 500;

    /// <summary>Maps the two workspace endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    private static void MapWorkspace(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/sessions/{sessionId}/workspace", GetSessionWorkspaceAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconGetSessionWorkspace")
            .WithTags("Tracon", "Sessions")
            .WithSummary("Lists the files of a session's workspace and the quota they use.")
            .WithDescription(
                "Each file names the agent whose workspace holds it, its path in that workspace, its size and when it last " +
                "changed; the content is read from the file endpoint. Files are ordered by agent and then by path, both " +
                "compared ordinally. Paging is offset based: 'skip' defaults to 0 and 'take' to 100, and 'take' is clamped to " +
                "the 1..500 range rather than rejected; 'totalFiles' counts the whole workspace. A size is the UTF-8 bytes of " +
                "the file's text, whichever database keeps it and whether or not its content is protected at rest. 'usage' " +
                "counts the way a write is checked: the bytes of every file and a fixed amount for each, against the session " +
                "limit and the tenant limit. 'usage.tenantBytes' is null when session ownership is on and the caller does " +
                "not satisfy the session management policy. A session with no files answers 200 with an empty list. An id " +
                "no session record carries may be a workflow's session: the root workflow runs of this tenant that carry it " +
                "anchor the files its agent steps wrote. If a registered IRunAuthorizationHandler denies the caller, the " +
                "response is 404, identical to a session that does not exist; with session ownership turned on, another " +
                "user's session answers that same 404.")
            .Produces<SessionWorkspaceResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        builder.MapGet("/api/sessions/{sessionId}/workspace/file", GetSessionWorkspaceFileAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconGetSessionWorkspaceFile")
            .WithTags("Tracon", "Sessions")
            .WithSummary("Returns the text of one file of a session's workspace.")
            .WithDescription(
                "'agent' names the agent whose workspace holds the file and 'path' its path there, as the listing gives " +
                "them. The value of 'path' is cleaned the way the file tools clean it: a backslash is a slash and a leading " +
                "or trailing slash goes. A '.' or '..' segment, a control character, an 'agent' that is not one segment, " +
                "or a path longer than the store keeps answers 400, before the session is looked up. Encode both values: " +
                "a '+' that is not encoded reads as a space. The answer is the text as 'text/plain; charset=utf-8' with " +
                "'Content-Disposition: attachment' and 'X-Content-Type-Options: nosniff', so a browser downloads it " +
                "instead of rendering it: the file is model output and may hold HTML. The text comes back as written, also " +
                "when content protection is on and whatever RecordToolPayloads says. A file that is not there answers 404 " +
                "'Workspace file not found'. The session gates are the listing's: a denied, missing or another user's " +
                "session answers the same 404 'Session not found'.")
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/plain")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Results<Ok<SessionWorkspaceResponse>, ProblemHttpResult>> GetSessionWorkspaceAsync(
        string sessionId,
        int? skip,
        int? take,
        HttpContext httpContext,
        ISessionStore store,
        IRunStore runs,
        ITenantContext tenants,
        [FromServices] IOptionsMonitor<TraconWorkspaceOptions> workspaceOptions,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        sessionId = SentRouteValue.Of(httpContext, sessionId, segmentsAfter: 1);

        if (await OpenWorkspaceAsync(
                sessionId, httpContext, store, runs, tenants, runAuthorizationHandler, attributionContext, ownershipOptions, cancellationToken)
                .ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var tenantId = AmbientTenantScope.Normalize(tenants.TenantId);
        var tree = WorkspaceTree(httpContext);
        var limits = workspaceOptions.CurrentValue;
        var root = SessionWorkspacePaths.SessionRoot(tenantId, sessionId);

        // The measure comes first: on a SQL store it sizes the files written before sizes were kept, and the listing then
        // reads the same sizes the measure added up.
        var session = await tree.MeasureAsync(tenantId, root, cancellationToken).ConfigureAwait(false);
        var items = await tree.ListAsync(tenantId, root, cancellationToken).ConfigureAwait(false);

        long? tenantBytes = null;

        if (!await SessionOwnershipGate.HidesTenantTotalsAsync(ownershipOptions, httpContext).ConfigureAwait(false))
        {
            var tenant = await tree
                .MeasureAsync(tenantId, SessionWorkspacePaths.TenantRoot(tenantId), cancellationToken)
                .ConfigureAwait(false);

            tenantBytes = SessionWorkspaceQuota.Used(tenant, limits.FileOverheadBytes);
        }

        var listed = items
            .Select(static item => ToFile(item))
            .OrderBy(static file => file.Agent, StringComparer.Ordinal)
            .ThenBy(static file => file.Path, StringComparer.Ordinal)
            .ToList();

        return TypedResults.Ok(new SessionWorkspaceResponse
        {
            SessionId = sessionId,
            Files = [.. listed.Skip(Math.Max(skip ?? 0, 0)).Take(Math.Clamp(take ?? DefaultWorkspaceTake, 1, MaxWorkspaceTake))],
            TotalFiles = listed.Count,
            Usage = new SessionWorkspaceUsage
            {
                SessionFiles = session.Files,
                SessionBytes = SessionWorkspaceQuota.Used(session, limits.FileOverheadBytes),
                MaxSessionBytes = limits.MaxSessionBytes,
                TenantBytes = tenantBytes,
                MaxTenantBytes = limits.MaxTenantBytes,
                MaxFileBytes = limits.MaxFileBytes,
            },
        });
    }

    private static async Task<Results<FileContentHttpResult, ProblemHttpResult>> GetSessionWorkspaceFileAsync(
        string sessionId,
        string? agent,
        string? path,
        HttpContext httpContext,
        ISessionStore store,
        IRunStore runs,
        ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        sessionId = SentRouteValue.Of(httpContext, sessionId, segmentsAfter: 2);

        var tenantId = AmbientTenantScope.Normalize(tenants.TenantId);

        // 🚨 Before the gates, and the same for every session: an answer that depended on the session would tell a caller
        // that it exists.
        if (!IsWorkspaceAgent(agent))
        {
            return TypedResults.Problem(
                title: "Invalid workspace agent",
                detail: "'agent' must name one agent: a single path segment with no '/', '\\' or control character, and not '.', '..' or a reserved name.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (WorkspaceRelativePath(path) is not { } relative)
        {
            return TypedResults.Problem(
                title: "Invalid workspace path",
                detail: "'path' must name a file below the agent's workspace, with no '.' or '..' segment and no control character.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var stored = SessionWorkspacePaths.AgentRoot(tenantId, sessionId, agent) + "/" + relative;

        // The stored path has a leading "/".
        if (stored.Length + 1 > SessionWorkspacePaths.MaxPathLength)
        {
            return TypedResults.Problem(
                title: "Invalid workspace path",
                detail: $"The path is longer than a workspace file path can be ({SessionWorkspacePaths.MaxPathLength} characters with the tenant, the session key and the agent).",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (await OpenWorkspaceAsync(
                sessionId, httpContext, store, runs, tenants, runAuthorizationHandler, attributionContext, ownershipOptions, cancellationToken)
                .ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        // Read here, in the handler, not when the result is written: a target tenant's scope is open only in the handler.
        var content = await WorkspaceTree(httpContext)
            .ReadFileAsync(tenantId, stored, cancellationToken)
            .ConfigureAwait(false);

        if (content is null)
        {
            return TypedResults.Problem(
                title: "Workspace file not found",
                detail: "The session's workspace has no file at this agent and path.",
                statusCode: StatusCodes.Status404NotFound);
        }

        httpContext.Response.Headers.XContentTypeOptions = "nosniff";

        // fileDownloadName makes the answer an attachment; ASP.NET Core writes a name outside ASCII as filename* (RFC 6266).
        return TypedResults.File(
            Encoding.UTF8.GetBytes(content),
            "text/plain; charset=utf-8",
            fileDownloadName: relative[(relative.LastIndexOf('/') + 1)..]);
    }

    /// <summary>Asks the session gates of a workspace read, in the order the session detail endpoint asks them.</summary>
    /// <returns>The <c>404</c> to answer, or <see langword="null"/> when the caller may read the session's workspace.</returns>
    /// <remarks>
    /// An id no session record carries may be a workflow's session. Its anchor is the set of root workflow runs that carry
    /// it, and its owner is the one user of those runs.
    /// </remarks>
    private static async ValueTask<ProblemHttpResult?> OpenWorkspaceAsync(
        string sessionId,
        HttpContext httpContext,
        ISessionStore store,
        IRunStore runs,
        ITenantContext tenants,
        IRunAuthorizationHandler? runAuthorizationHandler,
        IRunAttributionContext? attributionContext,
        IOptionsMonitor<TraconSessionOwnershipOptions>? ownershipOptions,
        CancellationToken cancellationToken)
    {
        if (await RunAuthorizationGate
                .CheckSessionAsync(runAuthorizationHandler, tenants, sessionId, attributionContext, SessionAccess.Read, httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var (denied, record) = await SessionOwnershipGate
            .TryLoadAsync(ownershipOptions, attributionContext, store, sessionId, httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (denied)
        {
            return SessionNotFound(sessionId);
        }

        if (record is not null)
        {
            return null;
        }

        var workflowRuns = await WorkflowSessionRuns
            .ReadAsync(runs, tenants.TenantId, sessionId, cancellationToken)
            .ConfigureAwait(false);

        if (workflowRuns.Count == 0
            || await SessionOwnershipGate
                .DeniesWorkflowSessionAsync(ownershipOptions, attributionContext, workflowRuns, httpContext)
                .ConfigureAwait(false))
        {
            return SessionNotFound(sessionId);
        }

        return null;
    }

    /// <summary>Gets the directory operations of the host's agent file store.</summary>
    /// <remarks>
    /// Resolved here rather than bound as a handler parameter: the generated request delegate would name the store's type,
    /// which the Microsoft Agent Framework marks as an evaluation API, in code this file's suppression does not reach.
    /// </remarks>
    private static IAgentFileTree WorkspaceTree(HttpContext httpContext)
        => AgentFileTreeResolver.Resolve(httpContext.RequestServices.GetRequiredService<AgentFileStore>());

    /// <summary>Splits a path below a session's directory into the agent and the path in that agent's workspace.</summary>
    private static SessionWorkspaceFile ToFile(AgentFileTreeItem item)
    {
        var slash = item.Path.IndexOf('/', StringComparison.Ordinal);

        return new SessionWorkspaceFile
        {
            Agent = slash < 0 ? item.Path : item.Path[..slash],
            Path = slash < 0 ? string.Empty : item.Path[(slash + 1)..],
            Bytes = item.Bytes,
            UpdatedAt = item.UpdatedAt,
        };
    }

    /// <summary>Answers whether a value can name the directory of one agent below a session's directory.</summary>
    private static bool IsWorkspaceAgent([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? agent)
        => !string.IsNullOrEmpty(agent)
           && agent is not ("." or "..")
           && !agent.StartsWith(SessionWorkspacePaths.RootName, StringComparison.Ordinal)
           && agent.IndexOfAny(['/', '\\']) < 0
           && !agent.Any(char.IsControl);

    /// <summary>Cleans a path the way the file tools clean it.</summary>
    /// <returns>The path below the agent's workspace; <see langword="null"/> when it is refused or names the root.</returns>
    private static string? WorkspaceRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        try
        {
            var relative = SessionWorkspacePaths.Relative(path);

            return relative.Length == 0 ? null : relative;
        }
        catch (TraconException)
        {
            return null;
        }
    }
}
#pragma warning restore MAAI001
