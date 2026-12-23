using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Tracon;

internal static partial class RunEndpoints
{
    private static void MapRunInjectionEndpoints(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapPost("/api/runs/{runId:guid}/inject", InjectRunMessageAsync)
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconInjectRunMessage")
            .WithTags("Tracon", "Runs")
            .WithSummary("Queues a user message for delivery into a running agent run.")
            .Accepts<RunInjectionRequest>("application/json")
            .Produces<RunInjectionResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithDescription(
                "Stores a user message in the persistent injection queue so the executing instance claims it " +
                "before its next model call, whichever instance accepted the HTTP request. Requires the agent " +
                "definition to set 'allowMessageInjection' to true and the run to be Queued or Running. " +
                "Returns 409 with problem type 'run_not_running', 'injection_not_enabled', or 'injection_queue_full'.");

        builder.MapGet("/api/runs/{runId:guid}/injections", ListRunInjectionsAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListRunInjections")
            .WithTags("Tracon", "Runs")
            .WithSummary("Lists messages injected into a run together with their delivery status.")
            .Produces<IReadOnlyList<RunInjectionResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithDescription(
                "Returns every injection recorded for the run in acceptance order. Status is 'delivered' once " +
                "claimed by a model call, 'pending' while the run is Queued or Running, and 'expired' when the " +
                "run is no longer active and the message was never claimed.");
    }

    private static async Task<Results<Accepted<RunInjectionResponse>, ProblemHttpResult>> InjectRunMessageAsync(
        Guid runId,
        [FromBody] RunInjectionRequest request,
        [FromServices] IRunStore runs,
        [FromServices] IRunInjectionService injections,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return TypedResults.Problem(
                title: "Invalid injection text",
                detail: "The injected message text must not be empty or whitespace.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (request.Text.Length > RunInjection.MaxTextLength)
        {
            return TypedResults.Problem(
                title: "Invalid injection text",
                detail: $"The injected message text exceeds the maximum length of {RunInjection.MaxTextLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFound(runId);
        }

        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, run.AgentName, run.SessionId,
                    attributionContext, RunAccess.Inject, NotFound(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        RunInjectionResult result;

        try
        {
            result = await injections.InjectAsync(runId, request.Text, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconAgentSourceException exception)
        {
            // The run endpoint answers a failing agent source the same way. The text is Tracon's own.
            return TypedResults.Problem(
                title: "Agent source failed",
                detail: exception.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }

        return result.Outcome switch
        {
            RunInjectionOutcome.Accepted => TypedResults.Accepted(
                $"/api/runs/{runId}/injections",
                ToInjectionResponse(result.Injection!, run)),
            RunInjectionOutcome.NotFound => NotFound(runId),
            RunInjectionOutcome.NotRunning => TypedResults.Problem(
                type: TraconErrorTypes.RunNotRunning,
                title: "Run is not running",
                detail: $"Run '{runId}' is in status '{run.Status}' and cannot accept injected messages.",
                statusCode: StatusCodes.Status409Conflict),
            RunInjectionOutcome.NotEnabled => TypedResults.Problem(
                type: TraconErrorTypes.InjectionNotEnabled,
                title: "Message injection is not enabled",
                detail: $"Run '{runId}' does not allow message injection.",
                statusCode: StatusCodes.Status409Conflict),
            RunInjectionOutcome.QueueFull => TypedResults.Problem(
                type: TraconErrorTypes.InjectionQueueFull,
                title: "Injection queue is full",
                detail: $"Run '{runId}' already has {RunInjection.MaxPendingPerRun} pending injected messages.",
                statusCode: StatusCodes.Status409Conflict),
            _ => TypedResults.Problem(
                type: TraconErrorTypes.RunNotRunning,
                title: "Injection rejected",
                detail: $"Run '{runId}' rejected the injected message.",
                statusCode: StatusCodes.Status409Conflict),
        };
    }

    private static async Task<Results<Ok<IReadOnlyList<RunInjectionResponse>>, ProblemHttpResult>> ListRunInjectionsAsync(
        Guid runId,
        [FromServices] IRunStore runs,
        [FromServices] IRunInjectionStore injections,
        [FromServices] ITenantContext tenants,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return NotFound(runId);
        }

        if (await RunAuthorizationGate
                .CheckRunResourceAsync(
                    runAuthorizationHandler, tenants, runId, run.AgentName, run.SessionId,
                    attributionContext, RunAccess.Read, NotFound(runId), httpContext, cancellationToken)
                .ConfigureAwait(false) is { } authorizationProblem)
        {
            return authorizationProblem;
        }

        var rows = await injections.ListAsync(tenants.TenantId, runId, cancellationToken).ConfigureAwait(false);
        var response = rows.Select(row => ToInjectionResponse(row, run)).ToList();

        return TypedResults.Ok<IReadOnlyList<RunInjectionResponse>>(response);
    }

    private static RunInjectionResponse ToInjectionResponse(RunInjection row, RunRecord run)
    {
        var status = row.DeliveredAt is not null
            ? "delivered"
            : run.Status is RunStatus.Queued or RunStatus.Running
                ? "pending"
                : "expired";

        return new RunInjectionResponse
        {
            Id = row.Id,
            RunId = row.RunId,
            Status = status,
            CreatedAt = row.CreatedAt,
            DeliveredAt = row.DeliveredAt,
            UserId = row.UserId,
        };
    }
}

[Description("Request body for injecting a user message into a running agent run.")]
internal sealed record RunInjectionRequest
{
    [Description("The user message text to append on the next model call.")]
    public string Text { get; init; } = default!;
}

[Description("Summary of a message queued for delivery into a running agent run.")]
internal sealed record RunInjectionResponse
{
    [Description("Unique identifier of the injection.")]
    public required Guid Id { get; init; }

    [Description("Target run identifier.")]
    public required Guid RunId { get; init; }

    [Description("Delivery status: 'pending', 'delivered', or 'expired'.")]
    public required string Status { get; init; }

    [Description("Timestamp when the injection was accepted.")]
    public required DateTimeOffset CreatedAt { get; init; }

    [Description("Timestamp when a model call claimed the injection, or null while unclaimed.")]
    public DateTimeOffset? DeliveredAt { get; init; }

    [Description("Identifier of the user who submitted the injection, if known.")]
    public string? UserId { get; init; }
}
