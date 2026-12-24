using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// AgentEndpoints: definition CRUD, validation, versioning, and rollback.
internal static partial class AgentEndpoints
{
    private static async Task<IResult> EstimateAsync(
        string name,
        IAgentCatalog catalog,
        ContextWindowEstimator estimator,
        IOptionsMonitor<TraconOptions> optionsMonitor,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var (request, bindError) = await RequestBodyBinding
            .ReadAsync<AgentRunRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        // Same gate, same error shape as POST /api/agents/{name}/run - see
        // AgentParameterGate.
        if ((await AgentParameterGate
                .CheckAsync(optionsMonitor, httpContext.RequestServices, name, version: null, request!.Parameters, cancellationToken)
                .ConfigureAwait(false)).Problem is { } parameterProblem)
        {
            return parameterProblem;
        }

        if (await FindDescriptorAsync(catalog, name, cancellationToken).ConfigureAwait(false) is not { } descriptor)
        {
            return NotFound(name);
        }

        if (descriptor.Model is not { } binding)
        {
            return Results.Problem(
                title: "Agent has no model binding",
                detail: $"'{name}' has no resolvable model binding (a code agent built from a factory that declares " +
                         "no model, for example); its context window cannot be estimated. Declare the agent's model " +
                         "where the agent is registered.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        return TypedResults.Ok(estimator.Estimate(binding, request!.Message));
    }

    private static async Task<Results<Ok<AgentVersionDiffResponse>, ProblemHttpResult>> GetVersionDiffAsync(
        string name,
        int a,
        int b,
        IAgentCatalog catalog,
        IAgentDefinitionStore definitions,
        CancellationToken cancellationToken)
    {
        // Checked BEFORE the two version reads: without it, an agent whose
        // definition lives outside the store answers "has no version 1", which
        // states that the agent is versioned here and only that number is
        // missing. Both halves of that are wrong.
        if (await definitions.GetAsync(name, cancellationToken).ConfigureAwait(false) is null)
        {
            return await NoVersionHistoryAsync(catalog, name, cancellationToken).ConfigureAwait(false);
        }

        var left = await definitions.GetVersionAsync(name, a, cancellationToken).ConfigureAwait(false);
        var right = await definitions.GetVersionAsync(name, b, cancellationToken).ConfigureAwait(false);

        if (left is null || right is null)
        {
            return TypedResults.Problem(
                title: "Version not found",
                detail: $"Agent '{name}' has no version {(left is null ? a : b)}.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return TypedResults.Ok(new AgentVersionDiffResponse { Left = left, Right = right });
    }

    private static async Task<Results<Ok<AgentDetailResponse>, ProblemHttpResult>> GetAgentAsync(
        string name,
        IAgentCatalog catalog,
        IAgentDefinitionStore definitions,
        IEnumerable<CodeAgentRegistration> codeRegistrations,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var descriptor = await FindDescriptorAsync(catalog, name, cancellationToken).ConfigureAwait(false);

        if (descriptor is null)
        {
            return NotFound(name);
        }

        var definition = await definitions.GetAsync(name, cancellationToken).ConfigureAwait(false);
        string? factoryInstructions = null;

        // 🚨 IAgentDefinitionStore only ever sees the DATABASE; a code agent's
        // definition lives in the CodeAgentRegistration singleton the consumer
        // registered and is never written there. Without this fallback,
        // 'definition' comes back null for EVERY code agent, hiding a
        // declarative one's instructions even though they are sitting right
        // here in memory.
        if (definition is null && descriptor.Origin == AgentDefinitionOrigin.Code)
        {
            var registration = codeRegistrations.FirstOrDefault(
                candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));

            if (registration?.Definition is { } codeDefinition)
            {
                definition = codeDefinition;
            }
            else if (registration is not null)
            {
                // Best-effort only: the caller fully controls how a factory agent
                // is built (CodeAgentRegistration.FromFactory), so invoking it here
                // to peek at 'Instructions' must not turn a read-only detail view
                // into a 500 when the factory throws.
                //
                // The same helper as the catalog calls, so a factory that declares its model
                // is recognized here too. This view never calls the model: it builds the client
                // without the tenant's key and egress check, for the factory to hold and nothing more.
                try
                {
                    var models = httpContext.RequestServices.GetRequiredService<IModelProviderRegistry>();
                    var built = await registration
                        .BuildFactoryAgentAsync(
                            httpContext.RequestServices,
                            (binding, _) => new ValueTask<IChatClient>(models.CreateChatClient(binding)),
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (built.Agent is Microsoft.Agents.AI.ChatClientAgent chatClientAgent)
                    {
                        factoryInstructions = chatClientAgent.Instructions;
                    }
                }
                catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
                {
                    httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Tracon.AgentEndpoints")
                        .LogWarning(exception, "Reading instructions from factory agent '{AgentName}' failed.", name);
                }
            }
        }

        return TypedResults.Ok(new AgentDetailResponse
        {
            Descriptor = descriptor,
            Definition = definition,
            FactoryInstructions = factoryInstructions,
            IsEditable = descriptor.Origin == AgentDefinitionOrigin.Database,
        });
    }

    private static async Task<Results<Created<AgentDefinition>, ProblemHttpResult>> CreateAgentAsync(
        IAgentCatalog catalog,
        IAgentDefinitionStore definitions,
        AgentDefinitionValidator validator,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await BindAgentDefinitionRequestAsync(httpContext, cancellationToken).ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (AgentDefinitionWriteRules.Validate(request) is { } invalid)
        {
            return invalid.ToProblem();
        }

        if (await AgentDefinitionWriteRules.ValidateCallGraphAsync(catalog, definitions, validator.Lookup, request, cancellationToken).ConfigureAwait(false) is { } cycle)
        {
            return cycle.ToProblem();
        }

        var entityCheck = await AgentDefinitionWriteRules
            .ValidateEntitiesAsync(validator, request, overlay: null, cancellationToken)
            .ConfigureAwait(false);

        if (entityCheck.Finding is { } entities)
        {
            return entities.ToProblem();
        }

        if (await FindDescriptorAsync(catalog, request.Name, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return AgentDefinitionWriteRules.NameInUse(existing, request.Name).ToProblem();
        }

        var saved = await definitions
            .SaveAsync(request.ToDefinition(), cancellationToken).ConfigureAwait(false);

        return TypedResults.Created($"{httpContext.Request.Path}/{Uri.EscapeDataString(saved.Name)}", saved);
    }

    /// <summary>
    /// Compiles a definition without saving it and without calling any model.
    /// </summary>
    /// <remarks>
    /// A validation failure is not an HTTP error: if the request is well-formed, the
    /// response is always <c>200</c>, and the result is carried in the <see
    /// cref="AgentValidationReport.Valid"/> field. Only when the body cannot be parsed
    /// (this endpoint's own name/model field check) is <c>400</c> returned — this is
    /// the only genuine request error a CI that wants to distinguish a network error
    /// from a validation error would
    /// </remarks>
    private static async Task<Results<Ok<AgentValidationReport>, ProblemHttpResult>> ValidateAgentAsync(
        HttpContext httpContext,
        AgentDefinitionValidator validator,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await BindAgentDefinitionRequestAsync(httpContext, cancellationToken).ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (AgentDefinitionWriteRules.Validate(request) is { } invalid)
        {
            return invalid.ToProblem();
        }

        var report = await validator
            .ValidateAsync(request.ToDefinition(), cancellationToken)
            .ConfigureAwait(false);

        return TypedResults.Ok(report);
    }

    private static async Task<Results<Ok<AgentDefinition>, ProblemHttpResult>> UpdateAgentAsync(
        string name,
        HttpContext httpContext,
        IAgentCatalog catalog,
        IAgentDefinitionStore definitions,
        AgentDefinitionValidator validator,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await BindAgentDefinitionRequestAsync(httpContext, cancellationToken).ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (!string.Equals(name, request.Name, StringComparison.Ordinal))
        {
            return TypedResults.Problem(
                title: "Name mismatch",
                detail: $"The path name is '{name}', the body name is '{request.Name}'. An agent's name " +
                        "cannot be changed; create a new definition for a new name.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (AgentDefinitionWriteRules.Validate(request) is { } invalid)
        {
            return invalid.ToProblem();
        }

        if (await AgentDefinitionWriteRules.GuardCodeAgentAsync(catalog, name, cancellationToken).ConfigureAwait(false) is { } conflict)
        {
            return conflict.ToProblem();
        }

        if (await AgentDefinitionWriteRules.ValidateCallGraphAsync(catalog, definitions, validator.Lookup, request, cancellationToken).ConfigureAwait(false) is { } cycle)
        {
            return cycle.ToProblem();
        }

        var entityCheck = await AgentDefinitionWriteRules
            .ValidateEntitiesAsync(validator, request, overlay: null, cancellationToken)
            .ConfigureAwait(false);

        if (entityCheck.Finding is { } entities)
        {
            return entities.ToProblem();
        }

        if (await definitions.GetAsync(name, cancellationToken).ConfigureAwait(false) is null)
        {
            return NotFound(name);
        }

        var saved = await definitions
            .SaveAsync(request.ToDefinition(), cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(saved);
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAgentAsync(
        string name,
        IAgentCatalog catalog,
        IAgentDefinitionStore definitions,
        CancellationToken cancellationToken)
    {
        if (await AgentDefinitionWriteRules.GuardCodeAgentAsync(catalog, name, cancellationToken).ConfigureAwait(false) is { } conflict)
        {
            return conflict.ToProblem();
        }

        return await definitions.DeleteAsync(name, cancellationToken).ConfigureAwait(false)
            ? TypedResults.NoContent()
            : NotFound(name);
    }

    private static async Task<Results<Ok<IReadOnlyList<AgentDefinition>>, ProblemHttpResult>> ListVersionsAsync(
        string name,
        IAgentCatalog catalog,
        IAgentDefinitionStore definitions,
        CancellationToken cancellationToken)
    {
        if (await definitions.GetAsync(name, cancellationToken).ConfigureAwait(false) is null)
        {
            return await NoVersionHistoryAsync(catalog, name, cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(
            await definitions.ListVersionsAsync(name, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<Results<Ok<AgentDefinition>, ProblemHttpResult>> RollbackAsync(
        string name,
        HttpContext httpContext,
        IAgentCatalog catalog,
        IAgentDefinitionStore definitions,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<AgentRollbackRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (await AgentDefinitionWriteRules.GuardCodeAgentAsync(catalog, name, cancellationToken).ConfigureAwait(false) is { } conflict)
        {
            return conflict.ToProblem();
        }

        try
        {
            return TypedResults.Ok(
                await definitions.RollbackAsync(name, request.Version, cancellationToken).ConfigureAwait(false));
        }
        catch (TraconException ex)
        {
            return TypedResults.Problem(
                title: "Rollback failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status404NotFound);
        }
    }

}
