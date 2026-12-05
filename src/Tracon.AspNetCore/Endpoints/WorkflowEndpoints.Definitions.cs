using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// WorkflowEndpoints: CRUD, versioning, and rollback handlers.
internal static partial class WorkflowEndpoints
{
    private static async Task<Results<Ok<IReadOnlyList<WorkflowDescriptor>>, ProblemHttpResult>> ListAsync(
        [FromServices] IWorkflowDefinitionStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IWorkflowRunner? runner,
        CancellationToken cancellationToken)
    {
        // If the engine is registered, the catalog is read from it: only it
        // can also see workflows defined in code. If not registered,
        // database definitions are still listed - definition management is
        // independent of the engine.
        if (runner is not null)
        {
            return TypedResults.Ok(await runner.ListAsync(cancellationToken).ConfigureAwait(false));
        }

        var stored = await store.ListAsync(tenants.TenantId, cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok<IReadOnlyList<WorkflowDescriptor>>(
            [.. stored.Select(Describe)]);
    }

    private static Ok<IReadOnlyList<WorkflowFunctionResponse>> ListFunctionsAsync(
        [FromServices] IWorkflowFunctionCatalog? functions)
        // No function is ever registered, or UseWorkflows() was never called:
        // an empty list, not a 501 - listing functions does not need the
        // execution engine, the same reasoning ListAsync applies to workflows.
        => TypedResults.Ok<IReadOnlyList<WorkflowFunctionResponse>>(
            [.. (functions?.List() ?? []).Select(WorkflowFunctionResponse.From)]);

    private static async Task<Results<Ok<WorkflowDefinition>, ProblemHttpResult>> GetAsync(
        string name,
        [FromServices] IWorkflowDefinitionStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IWorkflowRunner? runner,
        CancellationToken cancellationToken)
    {
        var definition = await store.GetAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false);

        if (definition is not null)
        {
            return TypedResults.Ok(definition);
        }

        // 🚨 A CODE-defined workflow (AddWorkflow(...)) is never written to
        // IWorkflowDefinitionStore — it is a free-standing Workflow graph and
        // NEVER has an editable WorkflowDefinition (see
        // CodeWorkflowRegistration). It is confusing for this endpoint to say
        // "not found" while the workflow appears in the list and can be run;
        // at least the REASON is distinguished.
        if (runner is not null && await runner.GetAsync(name, cancellationToken).ConfigureAwait(false) is not null)
        {
            return TypedResults.Problem(
                title: "No editable definition",
                detail: $"'{name}' is a workflow defined in code (AddWorkflow). It is listed and " +
                        "can be run, but does not carry an editable WorkflowDefinition in the database.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return NotFound(name);
    }

    private static async Task<Results<Ok<WorkflowGraph>, ProblemHttpResult>> GetGraphAsync(
        string name,
        [FromServices] IWorkflowRunner? runner,
        CancellationToken cancellationToken)
    {
        // The graph is extracted from the COMPILED workflow; a graph drawn
        // from the definition would not show nodes added by built-in
        // patterns, and run events would not match any node. Requires the
        // execution engine.
        if (runner is null)
        {
            return NotRegistered();
        }

        WorkflowGraph? graph;

        try
        {
            graph = await runner.GetGraphAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException exception)
        {
            // An invalid definition or an agent missing from the catalog:
            // this is an error the user can fix, not a server error.
            return TypedResults.Problem(
                title: "Workflow graph could not be extracted",
                detail: exception.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }

        return graph is null ? NotFound(name) : TypedResults.Ok(graph);
    }

    private static async Task<Results<Ok<WorkflowDefinition>, ProblemHttpResult>> SaveAsync(
        string name,
        HttpContext httpContext,
        [FromServices] IWorkflowDefinitionStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IWorkflowFunctionCatalog? functions,
        [FromServices] IWorkflowRunLimits? runLimits,
        [FromServices] IAgentCatalog agents,
        [FromServices] IAgentDefinitionStore agentDefinitions,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<WorkflowSaveRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        var definition = request.ToDefinition(name);

        if (await WorkflowDefinitionWriteRules.ValidateDefinitionAsync(
                definition, functions, runLimits, agents, agentDefinitions, because: null, cancellationToken)
            .ConfigureAwait(false) is { } problem)
        {
            return problem.ToProblem();
        }

        var saved = await store.SaveAsync(tenants.TenantId, definition, cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(saved);
    }

    private static async Task<Results<Ok<IReadOnlyList<WorkflowDefinition>>, ProblemHttpResult>> ListVersionsAsync(
        string name,
        [FromServices] IWorkflowDefinitionStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IWorkflowRunner? runner,
        CancellationToken cancellationToken)
    {
        if (await store.GetAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false) is null)
        {
            return await NoVersionHistoryAsync(name, runner, cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(
            await store.ListVersionsAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<Results<Ok<WorkflowVersionDiffResponse>, ProblemHttpResult>> GetVersionDiffAsync(
        string name,
        int a,
        int b,
        [FromServices] IWorkflowDefinitionStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IWorkflowRunner? runner,
        CancellationToken cancellationToken)
    {
        // Checked BEFORE the two version reads: without it, a workflow defined in code
        // answers "has no version 1", which states that the workflow is versioned here
        // and only that number is missing. Both halves of that are wrong.
        if (await store.GetAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false) is null)
        {
            return await NoVersionHistoryAsync(name, runner, cancellationToken).ConfigureAwait(false);
        }

        var left = await store.GetVersionAsync(tenants.TenantId, name, a, cancellationToken).ConfigureAwait(false);
        var right = await store.GetVersionAsync(tenants.TenantId, name, b, cancellationToken).ConfigureAwait(false);

        if (left is null || right is null)
        {
            return TypedResults.Problem(
                title: "Version not found",
                detail: $"Workflow '{name}' has no version {(left is null ? a : b)}.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return TypedResults.Ok(new WorkflowVersionDiffResponse { Left = left, Right = right });
    }

    private static async Task<Results<Ok<WorkflowDefinition>, ProblemHttpResult>> RollbackAsync(
        string name,
        HttpContext httpContext,
        [FromServices] IWorkflowDefinitionStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IWorkflowFunctionCatalog? functions,
        [FromServices] IWorkflowRunLimits? runLimits,
        [FromServices] IAgentCatalog agents,
        [FromServices] IAgentDefinitionStore agentDefinitions,
        [FromServices] IWorkflowRunner? runner,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<WorkflowRollbackRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (await store.GetAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false) is null)
        {
            // A workflow defined in code is changed by changing the application, so it has no
            // versions to roll back to: 409, the answer an agent defined in code gets for the same
            // request. Anything else has no stored definition and is a 404.
            return runner is not null && await runner.GetAsync(name, cancellationToken).ConfigureAwait(false) is not null
                ? TypedResults.Problem(
                    title: "Code-defined workflow cannot be modified",
                    detail: $"'{name}' is a workflow defined in code (AddWorkflow). It is not stored by Tracon, so it " +
                            "has no versions to roll back to; update the application code to change it.",
                    statusCode: StatusCodes.Status409Conflict)
                : NotFound(name);
        }

        var target = await store.GetVersionAsync(tenants.TenantId, name, request.Version, cancellationToken)
            .ConfigureAwait(false);

        if (target is null)
        {
            return TypedResults.Problem(
                title: "Version not found",
                detail: $"Workflow '{name}' has no version {request.Version}.",
                statusCode: StatusCodes.Status404NotFound);
        }

        // The stored content is judged the way a save is judged. It was valid when it was
        // saved, but a function it names may have been unregistered since, and a rollback that
        // wrote it back would produce a "current" definition no run can compile.
        if (await WorkflowDefinitionWriteRules.ValidateDefinitionAsync(
                target,
                functions,
                runLimits,
                agents,
                agentDefinitions,
                because: $"Version {request.Version} of workflow '{name}' cannot be restored as it is.",
                cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem.ToProblem();
        }

        // No catch: the version was read above, and a version is never removed, so the store has
        // nothing left to report as "not found". A TraconException from here is a store fault (a
        // payload it cannot read) and must not be dressed as a 404.
        return TypedResults.Ok(
            await store.RollbackAsync(tenants.TenantId, name, request.Version, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The answer for a version-history read when the store holds no current definition under
    /// <paramref name="name"/>.
    /// </summary>
    /// <remarks>
    /// "The store has no definition" and "there is no such workflow" are not the same
    /// statement. A workflow defined in code is never written to the store, so the plain
    /// "no such workflow" answer would contradict <c>GET /api/workflows</c>, which lists it. The
    /// status stays <c>404</c> - the version-history resource really does not exist - but the
    /// reason is what the caller acts on.
    /// </remarks>
    private static async ValueTask<ProblemHttpResult> NoVersionHistoryAsync(
        string name,
        IWorkflowRunner? runner,
        CancellationToken cancellationToken)
        => runner is not null && await runner.GetAsync(name, cancellationToken).ConfigureAwait(false) is not null
            ? TypedResults.Problem(
                title: "Workflow has no version history",
                detail: $"'{name}' is a workflow defined in code (AddWorkflow). A code definition is not stored by " +
                        "Tracon, so it has no version history; its history is the application's source history.",
                statusCode: StatusCodes.Status404NotFound)
            : NotFound(name);

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        string name,
        [FromServices] IWorkflowDefinitionStore store,
        [FromServices] ITenantContext tenants,
        CancellationToken cancellationToken)
        => await store.DeleteAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false)
            ? TypedResults.NoContent()
            : NotFound(name);

}
