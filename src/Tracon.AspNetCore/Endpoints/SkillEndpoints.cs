using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Markdown-based skill management endpoints.</summary>
internal static class SkillEndpoints
{
    /// <summary>Maps the skill endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    public static void Map(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/skills", ListAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconListSkills")
            .WithTags("Tracon", "Skills")
            .WithSummary("Lists the skills the tenant can name.")
            .WithDescription(
                "The list is the catalog a run resolves: skills registered in code, the calling " +
                "tenant's stored skills, and the skills under the configured skill roots on disk. " +
                "Each name appears once, with the definition that wins it, and 'origin' says where " +
                "that came from (Code, Database or Disk). Code wins over a stored skill with the " +
                "same name, which is left out because it never runs; a stored skill wins over a " +
                "disk skill, enabled or not, for its own tenant only. Another tenant's stored " +
                "skills are never returned. A disk entry has an empty 'tenantId', no identifier, " +
                "version or timestamps, and its hashes are not pinned by any script grant; its files " +
                "are read as GET /api/skills/{name} describes. The " +
                "list is ordered by name (ordinal). Each entry is complete — instructions, " +
                "resources, and scripts come with it, so a client does not need a second call per " +
                "skill. The response is not paged.");

        builder.MapGet("/api/skills/{name}", GetAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconGetSkill")
            .WithTags("Tracon", "Skills")
            .WithSummary("Returns a single skill and its resources.")
            .WithDescription(
                "The response carries the skill's instructions together with every resource and " +
                "script attached to it, including their content. The name resolves the way the " +
                "runtime resolves it: code first, then the tenant's store, then the skill roots on " +
                "disk, and 'origin' says which one was returned (Code, Database or Disk) - so the " +
                "content shown is the content that runs. Each script carries 'contentHash' and the " +
                "skill carries 'scriptSetHash'; a script grant pins one of them for a Code or " +
                "Database skill, and pins nothing for a Disk skill, whose files ship with the " +
                "deployment. A disk skill's instructions are the text the model is shown for it. A file of a " +
                "disk skill the script runner would refuse - missing, empty, not a regular file, over the " +
                "content limit, or unreadable - is returned with empty 'content' and the reason in " +
                "'description', so one bad file does not fail the read or the list. " +
                "A disabled skill is returned too. Names are compared exactly, case included; an " +
                "unknown name returns 404. The list (GET /api/skills) resolves every name the same way.");

        builder.MapPut("/api/skills/{name}", SaveAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconSaveSkill")
            .WithTags("Tracon", "Skills")
            .WithSummary("Creates or updates a skill.")
            .WithDescription(
                "The call replaces the whole skill: resources and scripts that the body omits are " +
                "removed. A first save answers 201, a later one 200. The path name and the body " +
                "name must be identical (400 otherwise). Name, description, and compatibility " +
                "follow the skill frontmatter rules, and instructions, resources, and scripts are " +
                "each bounded by the configured size limits. A script may be SAVED even when " +
                "script execution is turned off — saving and running are separate permissions — " +
                "but an extension with no registered interpreter is rejected, because such a " +
                "script could never run and would leave dead data behind. A name registered in " +
                "code answers 409: a skill defined in code wins name conflicts, so a stored skill " +
                "with that name would never run. A refused skill answers with the stable 'code' of the " +
                "rule, the 'path' of the field when one is known, and 'messages'. Changing a stored " +
                "script's content stops it from running until its script grant is given again for the " +
                "new content.")
            .Accepts<AgentSkillRequest>("application/json");

        builder.MapDelete("/api/skills/{name}", DeleteAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconDeleteSkill")
            .WithTags("Tracon", "Skills")
            .WithSummary("Deletes a skill and its cascading resources.")
            .WithDescription(
                "Resources and scripts are removed with the skill. Agent definitions that still " +
                "name the skill are NOT rewritten, and they stop resolving: compiling such an " +
                "agent fails with 'the skill was not found' until the reference is removed or the " +
                "skill is recreated. Check the agents that use a skill before deleting it. An " +
                "unknown name returns 404. For a name registered in code only a stored skill with " +
                "that name is removed (one saved before the name was taken in code, which never " +
                "ran); the code skill keeps running, and a name with no stored skill answers 409. " +
                "For a name found on disk under a skill root the same holds: a stored skill with " +
                "that name is removed and the disk skill is offered again, and a name with no " +
                "stored skill answers 409, because the file is removed from the skill root, not here.");
    }

    private static async Task<Ok<IReadOnlyList<AgentSkillDefinition>>> ListAsync(
        AgentSkillCatalog catalog,
        CancellationToken cancellationToken)
        => TypedResults.Ok(await catalog.ListAsync(cancellationToken).ConfigureAwait(false));

    private static async Task<Results<Ok<AgentSkillDefinition>, ProblemHttpResult>> GetAsync(
        string name,
        AgentSkillCatalog catalog,
        CancellationToken cancellationToken)
    {
        // Resolved through the catalog, not the store: a reviewer who reads a hash
        // here to grant a script must read the content that will run, and a code
        // skill shadows a stored one with the same name. A name the list shows from
        // disk must not answer 404 here.
        var skill = await catalog.FindForReadAsync(name, cancellationToken).ConfigureAwait(false);
        return skill is { } ? TypedResults.Ok(skill) : NotFound(name);
    }

    private static async Task<Results<Ok<AgentSkillDefinition>, Created<AgentSkillDefinition>, ProblemHttpResult>> SaveAsync(
        string name,
        IAgentSkillStore store,
        AgentSkillCatalog catalog,
        ITenantContext tenantContext,
        IOptions<TraconOptions> options,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<AgentSkillRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (!string.Equals(name, request.Name, StringComparison.Ordinal))
        {
            return TypedResults.Problem(
                title: "Name mismatch",
                detail: $"The path name is '{name}', the body name is '{request.Name}'.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // The same rule as a code-defined agent: code wins the name, so a stored
        // copy would never run, and the console editor - which reads the resolved
        // skill - would otherwise write the code content over it.
        if (AgentSkillWriteRules.CodeDefinedName(catalog, name) is { } codeDefined)
        {
            return codeDefined.ToProblem();
        }

        if (AgentSkillWriteRules.Validate(request, options.Value.Skills) is { } invalid)
        {
            return invalid.ToProblem();
        }

        if (AgentSkillWriteRules.ValidateScripts(request, options.Value.Skills.Scripts) is { } invalidScript)
        {
            return invalidScript.ToProblem();
        }

        var exists = await store.GetAsync(tenantContext.TenantId, name, cancellationToken).ConfigureAwait(false) is not null;
        var saved = await store.SaveAsync(request.ToDefinition(tenantContext.TenantId), cancellationToken).ConfigureAwait(false);
        return exists
            ? TypedResults.Ok(saved)
            : TypedResults.Created($"{httpContext.Request.Path}", saved);
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        string name,
        IAgentSkillStore store,
        AgentSkillCatalog catalog,
        ITenantContext tenantContext,
        CancellationToken cancellationToken)
    {
        if (await store.DeleteAsync(tenantContext.TenantId, name, cancellationToken).ConfigureAwait(false))
        {
            return TypedResults.NoContent();
        }

        if (catalog.IsDefinedInCode(name))
        {
            return TypedResults.Problem(
                title: "Code-defined skill cannot be modified",
                detail: $"'{name}' is a skill defined in code and has no stored copy to delete; remove it " +
                        "from the application code.",
                statusCode: StatusCodes.Status409Conflict);
        }

        // A name the list shows must not answer "there is no skill".
        return await catalog.IsOnDiskAsync(name, cancellationToken).ConfigureAwait(false)
            ? TypedResults.Problem(
                title: "Disk skill cannot be deleted",
                detail: $"'{name}' is a skill on disk under a skill root and has no stored copy to delete; " +
                        "remove it from the skill root.",
                statusCode: StatusCodes.Status409Conflict)
            : NotFound(name);
    }

    private static ProblemHttpResult NotFound(string name)
        => TypedResults.Problem(
            title: "Skill not found",
            detail: $"There is no skill named '{name}'.",
            statusCode: StatusCodes.Status404NotFound);
}
