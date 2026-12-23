using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the rationale is the same as in
// AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

/// <summary>
/// The endpoints that list, read and erase an agent's file memory: the directory the agent name owns, which no deletion
/// of a session, a data subject or the agent reaches.
/// </summary>
/// <remarks>
/// <para>
/// Administrators only, for the read too. The content comes from the conversations of many users, and no session
/// ownership rule can be asked about it: a file carries no session.
/// </para>
/// <para>
/// The erasure takes the whole directory. A delete of one file would leave the memory index, which only the
/// Microsoft Agent Framework rebuilds, naming a file that is gone.
/// </para>
/// <para>
/// A directory that can hold another agent's files too is refused with <c>409</c> by all three: the memory of an agent
/// named below this one, and on a store that is not a SQL one the memory of a name that differs only in letter case or
/// Unicode form. Such a store may open one directory under several spellings, so what it lists decides whether the name
/// reaches the agent's directory, has none, or is refused: <see cref="AgentFileMemoryPaths.Decide"/>.
/// </para>
/// </remarks>
internal static partial class AgentEndpoints
{
    /// <summary>The default page size of the file listing.</summary>
    private const int DefaultFileMemoryTake = 100;

    /// <summary>The largest page size of the file listing; a larger value is clamped, not refused.</summary>
    private const int MaxFileMemoryTake = 500;

    /// <summary>Maps the three file memory endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    private static void MapFileMemory(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/agents/{name}/file-memory", ListFileMemoryAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconListAgentFileMemory")
            .WithTags("Tracon", "Agents")
            .WithSummary("Lists the files of an agent's file memory.")
            .WithDescription(
                "An agent's file memory is one directory of the file store, '{tenant}/{agent}'. It carries no user: every " +
                "session of a plain agent reads the same files, and a harness agent keeps a folder for each session inside " +
                "it. The agent's text search reads the whole directory, so files the application put there for search are " +
                "listed too. The agent does not have to exist: the memory of a deleted agent is listed under its old name, " +
                "and a name with no files answers 200 with an empty list. Only the caller's tenant is reached. Files are " +
                "ordered by path, compared ordinally. Paging is offset based: 'skip' defaults to 0 and 'take' to 100, and " +
                "'take' is clamped to the 1..500 range rather than rejected; 'totalFiles' and 'totalBytes' are of the whole " +
                "directory. The content of a file is read from the file endpoint. A name that is not one path segment answers " +
                "400: a '/', a '\\', '%2F' or a control character, a trailing space, '.', '..', or a name that starts with " +
                "the reserved '~workspace' in any letter case or Unicode form. A directory that can hold another agent's " +
                "files too answers 409 and nothing is read: an agent of this tenant whose name is this one followed by '/' " +
                "and more, and, with a file store that is not one of the SQL stores, one whose name differs only in letter " +
                "case or Unicode form, or reaches the directory through '\\' or an extra '/'. The answer names that agent. " +
                "Such a store can also keep a directory under another spelling: it counts as this agent's when an agent of " +
                "the tenant has exactly the name. Otherwise, or when the directory the agent writes is empty while that one " +
                "is not, the answer is 409 and names the directory. It answers as a name with no files only when the store " +
                "keeps no directory it could read as this one; a trailing '.' answers 400 there. With invariant " +
                "globalization the server cannot compare composed and decomposed letters, so another name with letters " +
                "outside ASCII can answer 409 too. When the agents cannot be read, the " +
                "answer is 503 and " +
                "nothing is read. When the size of a file written before sizes were kept cannot be read because its content " +
                "is protected and its key is missing, the answer is 500 'File memory could not be read'; the erasure still " +
                "works.")
            .Produces<AgentFileMemoryResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        builder.MapGet("/api/agents/{name}/file-memory/file", GetFileMemoryFileAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconGetAgentFileMemoryFile")
            .WithTags("Tracon", "Agents")
            .WithSummary("Returns the text of one file of an agent's file memory.")
            .WithDescription(
                "'path' is a path as the listing gives it, below the agent's directory. An empty or absolute path, an empty, " +
                "'.' or '..' segment, a '\\' or a control character, a path longer than the store keeps, or a name that is not " +
                "one segment answers 400. Encode the value: a '+' that is not encoded reads as a space. The answer is the text " +
                "as 'text/plain; charset=utf-8' with 'Content-Disposition: attachment' and 'X-Content-Type-Options: nosniff', " +
                "so a browser downloads it instead of rendering it: the content comes from conversations and may hold HTML. " +
                "The text comes back as written, also when content protection is on. A file that is not there answers 404 " +
                "'File memory file not found'. When the server cannot decrypt the file, the answer is 500 'File memory could " +
                "not be read'. A name whose directory can hold another agent's files answers 409, and agents that cannot be " +
                "read answer 503, as for the listing. A read is not written to the audit trail.")
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/plain")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        builder.MapDelete("/api/agents/{name}/file-memory", EraseFileMemoryAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconEraseAgentFileMemory")
            .WithTags("Tracon", "Agents")
            .WithSummary("Erases an agent's file memory.")
            .WithDescription(
                "Deletes every file of the directory '{tenant}/{agent}' of the file store: the memory files, the memory index, " +
                "the description files and every file the application put there for the agent's text search. There is no " +
                "delete of one file, because the memory index would go on naming it. The agent does not have to exist, and a " +
                "name with no files answers 'deletedFiles' 0. A directory that can hold another agent's files too answers 409 " +
                "and nothing is deleted or audited, as for the listing; agents that cannot be read answer 503. Session " +
                "workspace files, conversation memory and sessions stay. The call does not stop a run: a run of the agent that " +
                "is in progress can write again afterwards, so cancel it or wait for it when nothing may remain. An audit entry " +
                "('agent.file-memory.erased': the agent and the number of files, no file name or content) is written before " +
                "anything is deleted; when it cannot be written the call fails with 500 and nothing is deleted. The SQL file " +
                "stores delete the directory in one statement. A file store the application brings is walked file by file, " +
                "which is not atomic: a call that fails part way leaves the rest, and the next call finishes it. Nothing else " +
                "erases file memory: deleting a session, a data subject or the agent, and retention, leave it in place. A name " +
                "that is not one path segment answers 400, as the listing does.")
            .Produces<AgentFileMemoryEraseResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<Results<Ok<AgentFileMemoryResponse>, ProblemHttpResult>> ListFileMemoryAsync(
        string name,
        int? skip,
        int? take,
        HttpContext httpContext,
        ITenantContext tenants,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var tree = FileMemoryTree(httpContext);

        if (!AgentFileMemoryPaths.IsAgentName(name, KeepsNames(tree)))
        {
            return InvalidFileMemoryAgent();
        }

        var tenantId = tenants.TenantId;

        var opened = await OpenDirectoryAsync(name, tenantId, tree, httpContext, loggerFactory, cancellationToken).ConfigureAwait(false);

        if (opened.Refusal is { } refused)
        {
            return refused;
        }

        IReadOnlyList<AgentFileTreeItem> items;

        try
        {
            items = opened.Held
                ? await tree.ListAsync(tenantId, AgentFileMemoryPaths.Root(tenantId, name), cancellationToken).ConfigureAwait(false)
                : [];
        }
        catch (TraconException exception)
        {
            return UnreadableFileMemory(loggerFactory, name, exception);
        }

        var files = items
            .OrderBy(static item => item.Path, StringComparer.Ordinal)
            .Skip(Math.Max(skip ?? 0, 0))
            .Take(Math.Clamp(take ?? DefaultFileMemoryTake, 1, MaxFileMemoryTake))
            .Select(static item => new AgentFileMemoryFile { Path = item.Path, Bytes = item.Bytes, UpdatedAt = item.UpdatedAt })
            .ToArray();

        return TypedResults.Ok(new AgentFileMemoryResponse
        {
            AgentName = name,
            Files = files,
            TotalFiles = items.Count,
            TotalBytes = items.Sum(static item => item.Bytes),
        });
    }

    private static async Task<Results<FileContentHttpResult, ProblemHttpResult>> GetFileMemoryFileAsync(
        string name,
        string? path,
        HttpContext httpContext,
        ITenantContext tenants,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var tree = FileMemoryTree(httpContext);

        if (!AgentFileMemoryPaths.IsAgentName(name, KeepsNames(tree)))
        {
            return InvalidFileMemoryAgent();
        }

        var tenantId = tenants.TenantId;

        if (!AgentFileMemoryPaths.TryGetFilePath(AgentFileMemoryPaths.Root(tenantId, name), path, out var stored))
        {
            return TypedResults.Problem(
                title: "Invalid file memory path",
                detail: "'path' must name a file of the agent's directory, with no leading '/', empty, '.' or '..' segment, '\\' or " +
                        "control character, and no longer than a stored path can be.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var opened = await OpenDirectoryAsync(name, tenantId, tree, httpContext, loggerFactory, cancellationToken).ConfigureAwait(false);

        if (opened.Refusal is { } refused)
        {
            return refused;
        }

        string? content;

        try
        {
            // Read here, in the handler, not when the result is written: a target tenant's scope is open only in the handler.
            content = opened.Held
                ? await tree.ReadFileAsync(tenantId, stored, cancellationToken).ConfigureAwait(false)
                : null;
        }
        catch (TraconException exception)
        {
            return UnreadableFileMemory(loggerFactory, name, exception);
        }

        if (content is null)
        {
            return TypedResults.Problem(
                title: "File memory file not found",
                detail: "The agent's file memory has no file at this path.",
                statusCode: StatusCodes.Status404NotFound);
        }

        httpContext.Response.Headers.XContentTypeOptions = "nosniff";

        // fileDownloadName makes the answer an attachment; ASP.NET Core writes a name outside ASCII as filename* (RFC 6266).
        return TypedResults.File(
            Encoding.UTF8.GetBytes(content),
            "text/plain; charset=utf-8",
            fileDownloadName: stored[(stored.LastIndexOf('/') + 1)..]);
    }

    private static async Task<Results<Ok<AgentFileMemoryEraseResult>, ProblemHttpResult>> EraseFileMemoryAsync(
        string name,
        HttpContext httpContext,
        ITenantContext tenants,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] TraconMetrics metrics,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TimeProvider? timeProvider,
        CancellationToken cancellationToken)
    {
        var tree = FileMemoryTree(httpContext);

        if (!AgentFileMemoryPaths.IsAgentName(name, KeepsNames(tree)))
        {
            return InvalidFileMemoryAgent();
        }

        var tenantId = tenants.TenantId;
        var root = AgentFileMemoryPaths.Root(tenantId, name);

        var opened = await OpenDirectoryAsync(name, tenantId, tree, httpContext, loggerFactory, cancellationToken).ConfigureAwait(false);

        if (opened.Refusal is { } refused)
        {
            return refused;
        }

        // A count reads no content, so the erasure works when the key of protected content is missing.
        var files = opened.Held ? await tree.CountAsync(tenantId, root, cancellationToken).ConfigureAwait(false) : 0;

        // 🚨 Before the delete, and fail-closed: a file memory erased with no record of who erased it is worse than one
        // that stays because the trail is down.
        await AuditRecorder.WriteOrThrowAsync(
            auditLog,
            actorResolver.Resolve(),
            loggerFactory.CreateLogger("Tracon.AgentFileMemory"),
            metrics,
            tenantId,
            action: "agent.file-memory.erased",
            entity: $"agent:{name}",
            before: null,
            after: DescribeFileMemoryErasure(name, files),
            refusal: $"The file memory of agent '{name}' was not erased",
            timeProvider,
            cancellationToken).ConfigureAwait(false);

        // The entry is written: the delete runs to its end even when the caller gives up now.
        var deleted = opened.Held ? await tree.DeleteAsync(tenantId, root, CancellationToken.None).ConfigureAwait(false) : 0;

        return TypedResults.Ok(new AgentFileMemoryEraseResult { DeletedFiles = deleted });
    }

    /// <summary>What the gate of one request found: a refusal to answer, or whether there is a directory to read.</summary>
    private readonly record struct OpenedDirectory(ProblemHttpResult? Refusal, bool Held);

    /// <summary>
    /// Answers what the named agent's directory is before anything of it is read or deleted.
    /// </summary>
    /// <returns>
    /// A <c>503</c> when the agents cannot be read; a <c>409</c> when the directory can hold another agent's files, or
    /// when a store that may open a directory under several spellings keeps one that could be this one and nothing says
    /// it is the agent's; otherwise whether the store holds a directory for the name.
    /// </returns>
    /// <remarks>
    /// The one rule an empty answer keeps: no directory the store could open under the name holds a file.
    /// </remarks>
    private static async ValueTask<OpenedDirectory> OpenDirectoryAsync(
        string name,
        string tenantId,
        IAgentFileTree tree,
        HttpContext httpContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> agents;

        try
        {
            agents = await ListAgentNamesAsync(httpContext.RequestServices, cancellationToken).ConfigureAwait(false);
        }
        // A database failure goes on to the answer every endpoint gives for one.
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken) && !StoreFailure.Is(exception))
        {
            loggerFactory.CreateLogger("Tracon.AgentFileMemory")
                .LogError(exception, "The agents could not be read, so the file memory of agent '{AgentName}' was left alone.", name);

            return new OpenedDirectory(TypedResults.Problem(
                title: "Agent catalog could not be read",
                detail: "The server could not read every agent, so it cannot tell whose files this directory holds. Nothing was " +
                        "read or erased. The server log names the cause.",
                statusCode: StatusCodes.Status503ServiceUnavailable), Held: false);
        }

        var other = agents.FirstOrDefault(candidate => AgentFileMemoryPaths.SharesDirectory(name, candidate, KeepsNames(tree)));

        if (other is not null)
        {
            return new OpenedDirectory(TypedResults.Problem(
                title: "File memory is shared with another agent",
                detail: $"The directory of '{name}' can also hold the files of the agent '{other}', so nothing was read or erased. " +
                        $"Rename or delete '{other}' if it is not needed, or handle the files in the file store itself.",
                statusCode: StatusCodes.Status409Conflict), Held: false);
        }

        if (tree is not GenericAgentFileTree walk)
        {
            return new OpenedDirectory(Refusal: null, Held: true);
        }

        var exists = agents.Contains(name, StringComparer.Ordinal);
        var lookup = await walk
            .LookUpAsync(tenantId, name, exists, cancellationToken)
            .ConfigureAwait(false);

        if (lookup.Access == DirectoryAccess.Refused)
        {
            return new OpenedDirectory(KeptUnderAnotherSpelling(name, lookup.Similar, exists), Held: false);
        }

        // An empty answer is true only when no directory that could be this one holds a file.
        if (lookup.Others.Count > 0
            && await tree.CountAsync(tenantId, AgentFileMemoryPaths.Root(tenantId, name), cancellationToken).ConfigureAwait(false) == 0)
        {
            foreach (var (tenant, agent) in lookup.Others)
            {
                if (await tree.CountAsync(tenantId, AgentFileMemoryPaths.Root(tenant, agent), cancellationToken).ConfigureAwait(false) > 0)
                {
                    return new OpenedDirectory(KeptUnderAnotherSpelling(name, agent, exists), Held: false);
                }
            }
        }

        return new OpenedDirectory(Refusal: null, Held: lookup.Access == DirectoryAccess.Open);
    }

    private static ProblemHttpResult KeptUnderAnotherSpelling(string name, string? directory, bool exists)
        => TypedResults.Problem(
            title: "File memory is kept under another spelling",
            detail: directory is null
                ? "The file store keeps no directory under this tenant's name, only one it may read as the same. Nothing was " +
                  "read or erased. Handle the files in the file store itself."
                : $"The file store keeps a directory '{directory}' that it may read as the one of '{name}', and the server cannot " +
                  "tell whose it is. Nothing was read or erased. " +
                  (exists
                      ? "Handle the directory in the file store itself."
                      : $"If it holds the memory of an agent named '{name}', create that agent and try again; otherwise handle " +
                        "the directory in the file store itself."),
            statusCode: StatusCodes.Status409Conflict);

    /// <summary>Reads the name of every agent of the caller's tenant.</summary>
    /// <remarks>
    /// Every agent source is read on its own, not only the catalog's listing: that listing leaves out a source that fails
    /// and goes on, and an agent the check did not see would have its files read or deleted. A source that fails here
    /// fails the request. A catalog the application put in place of Tracon's is asked too.
    /// </remarks>
    private static async ValueTask<IReadOnlyList<string>> ListAgentNamesAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var names = new List<string>();

        foreach (var source in services.GetServices<IAgentSource>())
        {
            var listed = await source.ListAsync(cancellationToken).ConfigureAwait(false);
            names.AddRange(listed.Select(static agent => agent.Name));
        }

        var catalog = services.GetRequiredService<IAgentCatalog>();

        if (catalog is not CompositeAgentCatalog)
        {
            var listed = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
            names.AddRange(listed.Select(static agent => agent.Name));
        }

        return names;
    }

    /// <summary>
    /// Answers whether the store keeps a path as written: the SQL file stores do; any other store is walked file by file.
    /// </summary>
    private static bool KeepsNames(IAgentFileTree tree) => tree is not GenericAgentFileTree;

    /// <summary>Gets the directory operations of the host's agent file store.</summary>
    /// <remarks>
    /// Resolved here rather than bound as a handler parameter: the generated request delegate would name the store's type,
    /// which the Microsoft Agent Framework marks as an evaluation API, in code this file's suppression does not reach.
    /// </remarks>
    private static IAgentFileTree FileMemoryTree(HttpContext httpContext)
        => AgentFileTreeResolver.Resolve(httpContext.RequestServices.GetRequiredService<AgentFileStore>());

    private static ProblemHttpResult InvalidFileMemoryAgent()
        => TypedResults.Problem(
            title: "Invalid agent name",
            detail: "The name must address one agent's directory: a single path segment with no '/', '\\' or control character, " +
                    "no leading or trailing space, and not '.', '..' or a reserved name.",
            statusCode: StatusCodes.Status400BadRequest);

    private static ProblemHttpResult UnreadableFileMemory(ILoggerFactory loggerFactory, string name, TraconException exception)
    {
        loggerFactory.CreateLogger("Tracon.AgentFileMemory")
            .LogError(exception, "The file memory of agent '{AgentName}' could not be read.", name);

        return TypedResults.Problem(
            title: "File memory could not be read",
            detail: "The server could not read the stored content, which happens when content protection cannot decrypt it. " +
                    "The server log names the cause. Erasing the file memory still works.",
            statusCode: StatusCodes.Status500InternalServerError);
    }

    /// <summary>Summarizes an erasure for the audit trail: the agent and how many files, never a name or a value.</summary>
    private static string DescribeFileMemoryErasure(string name, int files)
    {
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();
        writer.WriteString("agentName", name);
        writer.WriteNumber("files", files);
        writer.WriteEndObject();
        writer.Flush();

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
#pragma warning restore MAAI001
