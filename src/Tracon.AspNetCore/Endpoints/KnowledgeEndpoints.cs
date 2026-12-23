using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Knowledge base management: collection and source listing, document upload, deletion, and semantic search.
/// </summary>
/// <remarks>
/// Document management is an <strong>administrative</strong> operation, not the agent's own job.
/// While <see cref="KnowledgeIngestionService.IsSupported"/>
/// is <see langword="false"/>, every endpoint returns <c>501</c>; it does NOT silently return an empty result.
/// An upload and a delete write an audit entry that names the collection and the source, never the text.
/// </remarks>
internal static class KnowledgeEndpoints
{
    /// <summary>Maps the knowledge base endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    public static void Map(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/knowledge", ListCollectionsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.KnowledgeRead)
            .WithName("TraconListKnowledgeCollections")
            .WithTags("Tracon", "Knowledge")
            .WithSummary("Lists the collections and how many sources each one holds.")
            .WithDescription(
                "Only the calling tenant's collections are listed, ordered by name. A collection is listed while it " +
                "holds a source: the first upload creates it, and deleting its last source removes it. Without a " +
                "vector search store and an embedding generator the response is 501.")
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        builder.MapPost("/api/knowledge/{collection}/documents", UploadAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.KnowledgeAdmin)
            .WithName("TraconUploadKnowledgeDocument")
            .WithTags("Tracon", "Knowledge")
            .WithSummary("Uploads a document to the knowledge base.")
            .Accepts<UploadDocumentRequest>("application/json")
            .WithDescription(
                "The body carries either 'text' (the server chunks and embeds it) or 'chunks' " +
                "(pre-chunked). A vector search store (UsePostgreSql() with EnableKnowledge, UseVectorDataKnowledgeStore(), " +
                "or your own IVectorSearchStore) and an IEmbeddingGenerator must be registered. " +
                "Text that is embedded passes the tenant's provider checks first: a tenant whose egress policy " +
                "does not name the embedding provider (Tracon:Knowledge:EmbeddingProvider), or that has its own " +
                "credential for it, gets 403 and nothing is embedded.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        builder.MapGet("/api/knowledge/{collection}/documents", ListAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.KnowledgeRead)
            .WithName("TraconListKnowledgeDocuments")
            .WithTags("Tracon", "Knowledge")
            .WithSummary("Lists the sources in a collection.")
            .WithDescription(
                "The response is a flat list of source identifiers, not the chunks or their " +
                "text: a source is the unit a document was uploaded and is deleted as. An " +
                "unknown collection is not an error — it simply has no sources and returns an " +
                "empty list. Without a vector search store and an embedding generator the response " +
                "is 501.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        builder.MapDelete("/api/knowledge/{collection}/documents/{sourceId}", DeleteAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.KnowledgeAdmin)
            .WithName("TraconDeleteKnowledgeDocument")
            .WithTags("Tracon", "Knowledge")
            .WithSummary("Deletes all chunks of a source.")
            .WithDescription(
                "Every chunk and embedding produced from the source is removed; re-uploading " +
                "the document is the only way back, and it costs a fresh round of embedding " +
                "calls. The call is idempotent: an unknown source id still answers 204, because " +
                "the requested end state — no such source — already holds. A source id that holds '/' " +
                "is sent percent-encoded, as every typed client sends it. Without a vector search " +
                "store and an embedding generator the response is 501.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status501NotImplemented);

        builder.MapPost("/api/knowledge/{collection}/search", SearchAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.KnowledgeRead)
            .WithName("TraconSearchKnowledge")
            .WithTags("Tracon", "Knowledge")
            .WithSummary("Searches a collection (for diagnostics and calibration).")
            .WithDescription(
                "This runs the same retrieval an agent performs, so it is how a retrieval " +
                "problem is separated from a prompt problem: if the right chunk does not come " +
                "back here, the agent was never going to see it. The query is embedded, which " +
                "costs one embedding call per request. Each hit carries its distance — smaller " +
                "is closer — along with the chunk text and its metadata, so a relevance " +
                "threshold can be calibrated from real values. 'mode' picks vector or hybrid " +
                "ranking for this request (the host's Tracon:Knowledge:SearchMode when absent); " +
                "a hybrid hit also carries a score, and hits are then ordered by it. A store " +
                "without keyword search answers a hybrid request with 501. The query passes the " +
                "tenant's provider checks before it is embedded, as an upload does (403). Without a " +
                "vector search store and an embedding generator the response is 501.")
            .Accepts<SearchKnowledgeRequest>("application/json")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status501NotImplemented);
    }

    private static async Task<Results<Ok<IReadOnlyList<KnowledgeCollectionSummary>>, ProblemHttpResult>> ListCollectionsAsync(
        KnowledgeIngestionService service,
        CancellationToken cancellationToken)
    {
        if (!service.IsSupported)
        {
            return NotSupported();
        }

        var collections = await service.ListCollectionsAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(collections);
    }

    private static async Task<Results<Ok<UploadDocumentResponse>, ProblemHttpResult>> UploadAsync(
        string collection,
        HttpContext httpContext,
        KnowledgeIngestionService service,
        [FromServices] ITenantContext tenants,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
    {
        if (!service.IsSupported)
        {
            return NotSupported();
        }

        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<UploadDocumentRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        try
        {
            var chunks = request.Chunks?
                .Select(static chunk => new VectorChunk
                {
                    Index = chunk.Index,
                    Content = chunk.Content,
                    Embedding = chunk.Embedding ?? [],
                    Metadata = chunk.Metadata,
                })
                .ToArray();

            var count = await service
                .IngestAsync(collection, request.SourceId, request.Text, chunks, cancellationToken)
                .ConfigureAwait(false);

            await WriteAuditAsync(
                "knowledge.upload", collection, request.SourceId,
                tenants, auditLog, actorResolver, loggerFactory, metrics, cancellationToken).ConfigureAwait(false);

            return TypedResults.Ok(new UploadDocumentResponse(request.SourceId, count));
        }
        catch (ArgumentException ex)
        {
            return Invalid(CleanMessage(ex));
        }
        catch (TraconTenantProviderRefusedException ex)
        {
            return Refused(ex);
        }
    }

    private static async Task<Results<Ok<IReadOnlyList<string>>, ProblemHttpResult>> ListAsync(
        string collection,
        KnowledgeIngestionService service,
        CancellationToken cancellationToken)
    {
        if (!service.IsSupported)
        {
            return NotSupported();
        }

        try
        {
            var sources = await service.ListSourcesAsync(collection, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(sources);
        }
        catch (ArgumentException ex)
        {
            return Invalid(CleanMessage(ex));
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        string collection,
        string sourceId,
        HttpContext httpContext,
        KnowledgeIngestionService service,
        [FromServices] ITenantContext tenants,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
    {
        if (!service.IsSupported)
        {
            return NotSupported();
        }

        var source = SentSourceId(httpContext, sourceId);
        int deleted;

        try
        {
            deleted = await service.DeleteSourceAsync(collection, source, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return Invalid(CleanMessage(ex));
        }

        // A delete of an unknown source changes nothing, so it leaves no record.
        if (deleted > 0)
        {
            await WriteAuditAsync(
                "knowledge.delete", collection, source,
                tenants, auditLog, actorResolver, loggerFactory, metrics, cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.NoContent();
    }

    /// <summary>
    /// The source identifier the caller encoded. The server decodes every escape of a path except <c>%2F</c>, so the
    /// route value of a source named like a path or a URL never matches it.
    /// </summary>
    /// <remarks>
    /// The last segment of the request target is decoded whole, so a literal <c>%2F</c> (sent as <c>%252F</c>) stays
    /// one. A target that does not agree with the route value (a rewrite changed the path) leaves the route value.
    /// </remarks>
    private static string SentSourceId(HttpContext httpContext, string routeValue)
    {
        if (!routeValue.Contains("%2F", StringComparison.OrdinalIgnoreCase)
            || httpContext.Features.Get<IHttpRequestFeature>()?.RawTarget is not { } target)
        {
            return routeValue;
        }

        var query = target.IndexOf('?', StringComparison.Ordinal);
        var path = (query < 0 ? target : target[..query]).TrimEnd('/');
        var decoded = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);

        return string.Equals(decoded.Replace("/", "%2F", StringComparison.Ordinal), routeValue, StringComparison.OrdinalIgnoreCase)
            ? decoded
            : routeValue;
    }

    private static ValueTask WriteAuditAsync(
        string action,
        string collection,
        string sourceId,
        ITenantContext tenants,
        IAuditLog auditLog,
        IAuditActorResolver actorResolver,
        ILoggerFactory loggerFactory,
        TraconMetrics metrics,
        CancellationToken cancellationToken)
        => AuditRecorder.WriteAsync(
            auditLog,
            actorResolver,
            loggerFactory.CreateLogger("Tracon.KnowledgeEndpoints"),
            metrics,
            tenants.TenantId,
            action,
            entity: $"knowledge:{collection}/{sourceId}",
            before: null,
            after: null,
            cancellationToken);

    private static async Task<Results<Ok<IReadOnlyList<SearchKnowledgeHit>>, ProblemHttpResult>> SearchAsync(
        string collection,
        HttpContext httpContext,
        KnowledgeIngestionService service,
        CancellationToken cancellationToken)
    {
        if (!service.IsSupported)
        {
            return NotSupported();
        }

        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<SearchKnowledgeRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (service.RefusesMode(request.Mode))
        {
            return TypedResults.Problem(
                title: "Keyword search not supported",
                detail: KnowledgeSearchRefusal.Message,
                statusCode: StatusCodes.Status501NotImplemented);
        }

        try
        {
            var hits = await service
                .SearchAsync(collection, request.Query, request.Top, request.Mode, cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<SearchKnowledgeHit> results = hits
                .Select(static hit => new SearchKnowledgeHit
                {
                    SourceId = hit.SourceId,
                    ChunkIndex = hit.ChunkIndex,
                    Content = hit.Content,
                    Distance = hit.Distance,
                    Score = hit.Score,
                    Metadata = hit.Metadata,
                })
                .ToArray();

            return TypedResults.Ok(results);
        }
        catch (ArgumentException ex)
        {
            return Invalid(CleanMessage(ex));
        }
        catch (TraconTenantProviderRefusedException ex)
        {
            return Refused(ex);
        }
    }

    /// <summary>
    /// The tenant's own rule, not a provider failure: <c>403</c>, as for images and
    /// speech. The message names the tenant and the provider only.
    /// </summary>
    private static ProblemHttpResult Refused(TraconTenantProviderRefusedException exception)
        => TypedResults.Problem(
            title: "Embedding provider not available for this tenant",
            detail: exception.Message,
            statusCode: StatusCodes.Status403Forbidden);

    private static ProblemHttpResult Invalid(string detail)
        => TypedResults.Problem(title: "Invalid request", detail: detail, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>
    /// Strips the <c>" (Parameter 'x')"</c> suffix that <see cref="ArgumentException.Message"/>
    /// automatically appends when <see cref="ArgumentException.ParamName"/> is set — so the
    /// internal .NET parameter name does not leak into the external API contract.
    /// </summary>
    private static string CleanMessage(ArgumentException ex)
    {
        if (ex.ParamName is not { Length: > 0 } paramName)
        {
            return ex.Message;
        }

        var suffix = $" (Parameter '{paramName}')";

        return ex.Message.EndsWith(suffix, StringComparison.Ordinal)
            ? ex.Message[..^suffix.Length]
            : ex.Message;
    }

    private static ProblemHttpResult NotSupported()
        => TypedResults.Problem(
            title: "Knowledge base not supported",
            detail: "The knowledge base is not enabled on this server: it needs both a vector search store and an " +
                    "embedding generator.",
            statusCode: StatusCodes.Status501NotImplemented);
}
