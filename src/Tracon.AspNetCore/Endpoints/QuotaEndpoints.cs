using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Quota definition and usage endpoints.</summary>
/// <remarks>
/// All dependencies are marked <strong>explicitly</strong> with
/// <c>[FromServices]</c>: in a minimal API, if a type that may not be
/// registered is left unmarked in an endpoint signature, a "Body was inferred"
/// error breaks ALL endpoints.
/// </remarks>
internal static class QuotaEndpoints
{
    /// <summary>Maps the quota endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    public static void Map(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/quotas", ListAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformRead)
            .WithName("TraconListQuotas")
            .WithTags("Tracon", "Governance")
            .WithSummary("Lists a tenant's quota rules.")
            .WithDescription(
                "Rules are definitions, not counters — read the counters from the usage " +
                "endpoint. A rule with no agent name applies to the whole tenant, and a " +
                "tenant-wide rule and an agent-specific rule can both be in force at once. " +
                "A rule with 'enabled: false' is kept but not enforced. An agent with no " +
                "matching rule is unlimited.");

        builder.MapPut("/api/quotas", SaveAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .WithName("TraconSaveQuota")
            .WithTags("Tracon", "Governance")
            .WithSummary("Creates or updates a quota rule.")
            .Accepts<QuotaSaveRequest>("application/json")
            .WithDescription(
                "The scope (tenant + agent + period) is unique: writing a second " +
                "rule for the same scope overwrites the existing rule. Each limit can also be left " +
                "empty; only the ones that are set are enforced.");

        builder.MapDelete("/api/quotas/{id:guid}", DeleteAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .WithName("TraconDeleteQuota")
            .WithTags("Tracon", "Governance")
            .WithSummary("Deletes a quota rule.")
            .WithDescription(
                "Removing the last rule that covers an agent makes it unlimited, which is why " +
                "the removal is written to the audit trail with the rule's previous values. " +
                "Usage counters already recorded are not deleted; they simply stop being " +
                "enforced. To keep the limits but stop enforcing them, save the rule with " +
                "'enabled: false' instead. An unknown id returns 404.");

        builder.MapGet("/api/quotas/usage", GetUsageAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.PlatformRead)
            .WithName("TraconGetQuotaUsage")
            .WithTags("Tracon", "Governance")
            .WithSummary("Returns the current period's quota usage.")
            .WithDescription(
                "An empty 'agentName' value shows the tenant-wide counter. Counters are approximate: " +
                "the check happens before a run starts, and consumption is written after it finishes.");

        // The same rules, for a tenant named in the route: a quota is the limit the platform puts on a tenant, and the
        // operator of the installation manages it from outside the tenant, like the tenant's providers and tool policy.
        // The tenant comes from the route, so these work in every cross-tenant mode, read-only included.
        builder.MapGet("/api/tenants/{tenantId}/quotas", ListForTenantAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformRead)
            .RequirePlatformAuthorityForOtherTenant("tenantId")
            .WithName("TraconListTenantQuotas")
            .WithTags("Tracon", "Governance")
            .WithSummary("Lists the quota rules of the tenant in the route.")
            .WithDescription(
                "The same answer as GET /api/quotas, for the tenant the route names. A tenant other than the " +
                "caller's own requires platform authority (403 otherwise). The 'tenantId' route value is folded to " +
                "lower case.");

        builder.MapPut("/api/tenants/{tenantId}/quotas", SaveForTenantAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .RequirePlatformAuthorityForOtherTenant("tenantId")
            .WithName("TraconSaveTenantQuota")
            .WithTags("Tracon", "Governance")
            .WithSummary("Creates or updates a quota rule of the tenant in the route.")
            .Accepts<QuotaSaveRequest>("application/json")
            .WithDescription(
                "The same rule and the same validation as PUT /api/quotas, written to the tenant the route names. " +
                "The audit entry is written to that tenant's trail and names the caller. A tenant other than the " +
                "caller's own requires platform authority (403 otherwise); the call does not depend on the " +
                "cross-tenant access mode, because the tenant is in the route, not in the target tenant header.");

        builder.MapDelete("/api/tenants/{tenantId}/quotas/{id:guid}", DeleteForTenantAsync)
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .RequirePlatformAuthorityForOtherTenant("tenantId")
            .WithName("TraconDeleteTenantQuota")
            .WithTags("Tracon", "Governance")
            .WithSummary("Deletes a quota rule of the tenant in the route.")
            .WithDescription(
                "The same as DELETE /api/quotas/{id}, in the tenant the route names. A rule of another tenant is " +
                "not found (404). A tenant other than the caller's own requires platform authority (403 otherwise).");

        builder.MapGet("/api/tenants/{tenantId}/quotas/usage", GetUsageForTenantAsync)
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.PlatformRead)
            .RequirePlatformAuthorityForOtherTenant("tenantId")
            .WithName("TraconGetTenantQuotaUsage")
            .WithTags("Tracon", "Governance")
            .WithSummary("Returns the current period's quota usage of the tenant in the route.")
            .WithDescription(
                "The same answer as GET /api/quotas/usage, for the tenant the route names. A tenant other than the " +
                "caller's own requires platform authority (403 otherwise).");
    }

    /// <summary>
    /// The first cost limit no store can hold: the money columns are <c>numeric(20,10)</c> and <c>decimal(20,10)</c>,
    /// ten digits before the point. A number at or above it is a numeric overflow in the store, which the host would
    /// report as an unavailable store.
    /// </summary>
    private const decimal MaxCostExclusiveBound = 10_000_000_000m;

    private static Task<Ok<IReadOnlyList<QuotaDefinition>>> ListAsync(
        [FromServices] IQuotaStore store,
        [FromServices] ITenantContext tenants,
        CancellationToken cancellationToken)
        => ListCoreAsync(tenants.TenantId, store, cancellationToken);

    private static Task<Ok<IReadOnlyList<QuotaDefinition>>> ListForTenantAsync(
        string tenantId,
        [FromServices] IQuotaStore store,
        CancellationToken cancellationToken)
        => ListCoreAsync(HttpTenantContext.NormalizeRouteTenantId(tenantId), store, cancellationToken);

    private static async Task<Ok<IReadOnlyList<QuotaDefinition>>> ListCoreAsync(
        string tenantId,
        IQuotaStore store,
        CancellationToken cancellationToken)
    {
        var quotas = await store.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(quotas);
    }

    private static Task<Results<Ok<QuotaDefinition>, ProblemHttpResult>> SaveAsync(
        HttpContext httpContext,
        [FromServices] IQuotaStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TimeProvider? timeProvider,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
        => SaveCoreAsync(
            tenants.TenantId,
            httpContext,
            new QuotaWriteServices(store, auditLog, actorResolver, loggerFactory, metrics),
            timeProvider,
            cancellationToken);

    private static Task<Results<Ok<QuotaDefinition>, ProblemHttpResult>> SaveForTenantAsync(
        string tenantId,
        HttpContext httpContext,
        [FromServices] IQuotaStore store,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TimeProvider? timeProvider,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
        => SaveCoreAsync(
            HttpTenantContext.NormalizeRouteTenantId(tenantId),
            httpContext,
            new QuotaWriteServices(store, auditLog, actorResolver, loggerFactory, metrics),
            timeProvider,
            cancellationToken);

    private static async Task<Results<Ok<QuotaDefinition>, ProblemHttpResult>> SaveCoreAsync(
        string tenantId,
        HttpContext httpContext,
        QuotaWriteServices write,
        TimeProvider? timeProvider,
        CancellationToken cancellationToken)
    {
        var store = write.Store;
        var (bound, bindError) = await RequestBodyBinding
            .ReadAsync<QuotaSaveRequest>(httpContext, cancellationToken)
            .ConfigureAwait(false);

        if (bindError is not null)
        {
            return bindError;
        }

        var request = bound!;

        if (request.MaxRuns is null && request.MaxTokens is null && request.MaxCost is null)
        {
            return Invalid("At least one limit ('maxRuns', 'maxTokens', or 'maxCost') must be given.");
        }

        if (request.MaxRuns is < 0 || request.MaxTokens is < 0 || request.MaxCost is < 0)
        {
            return Invalid("Limit values cannot be negative.");
        }

        if (request.MaxCost >= MaxCostExclusiveBound)
        {
            return Invalid($"'maxCost' must be below {MaxCostExclusiveBound:N0}.");
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var agentName = string.IsNullOrWhiteSpace(request.AgentName) ? null : request.AgentName;

        var existing = await store.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);

        var previous = existing.FirstOrDefault(candidate =>
            string.Equals(candidate.AgentName ?? string.Empty, agentName ?? string.Empty, StringComparison.Ordinal)
            && candidate.Period == request.Period);

        var saved = await store.SaveAsync(
            new QuotaDefinition
            {
                Id = previous?.Id ?? TraconId.NewId(),
                TenantId = tenantId,
                AgentName = agentName,
                Period = request.Period,
                MaxRuns = request.MaxRuns,
                MaxTokens = request.MaxTokens,
                MaxCost = request.MaxCost,
                Enabled = request.Enabled,
                CreatedAt = previous?.CreatedAt ?? now,
                UpdatedAt = now,
            },
            cancellationToken).ConfigureAwait(false);

        await AuditRecorder.WriteAsync(
            write.AuditLog,
            write.ActorResolver,
            write.LoggerFactory.CreateLogger("Tracon.QuotaEndpoints"),
            write.Metrics,
            tenantId,
            action: previous is null ? "quota.create" : "quota.update",
            entity: $"quota:{saved.Id}",
            before: previous is null ? null : Describe(previous),
            after: Describe(saved),
            cancellationToken).ConfigureAwait(false);

        return TypedResults.Ok(saved);
    }

    private static Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id,
        [FromServices] IQuotaStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
        => DeleteCoreAsync(
            tenants.TenantId,
            id,
            new QuotaWriteServices(store, auditLog, actorResolver, loggerFactory, metrics),
            cancellationToken);

    private static Task<Results<NoContent, ProblemHttpResult>> DeleteForTenantAsync(
        string tenantId,
        Guid id,
        [FromServices] IQuotaStore store,
        [FromServices] IAuditLog auditLog,
        [FromServices] IAuditActorResolver actorResolver,
        [FromServices] ILoggerFactory loggerFactory,
        [FromServices] TraconMetrics metrics,
        CancellationToken cancellationToken)
        => DeleteCoreAsync(
            HttpTenantContext.NormalizeRouteTenantId(tenantId),
            id,
            new QuotaWriteServices(store, auditLog, actorResolver, loggerFactory, metrics),
            cancellationToken);

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteCoreAsync(
        string tenantId,
        Guid id,
        QuotaWriteServices write,
        CancellationToken cancellationToken)
    {
        var store = write.Store;
        var existing = await store.GetAsync(tenantId, id, cancellationToken).ConfigureAwait(false);

        if (existing is null)
        {
            return TypedResults.Problem(
                title: "Quota not found",
                detail: $"There is no quota rule with id '{id}'.",
                statusCode: StatusCodes.Status404NotFound);
        }

        await store.DeleteAsync(tenantId, id, cancellationToken).ConfigureAwait(false);

        await AuditRecorder.WriteAsync(
            write.AuditLog,
            write.ActorResolver,
            write.LoggerFactory.CreateLogger("Tracon.QuotaEndpoints"),
            write.Metrics,
            tenantId,
            action: "quota.delete",
            entity: $"quota:{id}",
            before: Describe(existing),
            after: null,
            cancellationToken).ConfigureAwait(false);

        return TypedResults.NoContent();
    }

    private static Task<Ok<QuotaUsageResponse>> GetUsageAsync(
        [FromQuery] string? agentName,
        [FromQuery] QuotaPeriod? period,
        [FromServices] IQuotaStore store,
        [FromServices] ITenantContext tenants,
        [FromServices] IOptionsMonitor<TraconQuotaOptions> quotaOptions,
        [FromServices] TimeProvider? timeProvider,
        CancellationToken cancellationToken)
        => GetUsageCoreAsync(tenants.TenantId, agentName, period, store, quotaOptions, timeProvider, cancellationToken);

    private static Task<Ok<QuotaUsageResponse>> GetUsageForTenantAsync(
        string tenantId,
        [FromQuery] string? agentName,
        [FromQuery] QuotaPeriod? period,
        [FromServices] IQuotaStore store,
        [FromServices] IOptionsMonitor<TraconQuotaOptions> quotaOptions,
        [FromServices] TimeProvider? timeProvider,
        CancellationToken cancellationToken)
        => GetUsageCoreAsync(
            HttpTenantContext.NormalizeRouteTenantId(tenantId),
            agentName,
            period,
            store,
            quotaOptions,
            timeProvider,
            cancellationToken);

    private static async Task<Ok<QuotaUsageResponse>> GetUsageCoreAsync(
        string tenantId,
        string? agentName,
        QuotaPeriod? period,
        IQuotaStore store,
        IOptionsMonitor<TraconQuotaOptions> quotaOptions,
        TimeProvider? timeProvider,
        CancellationToken cancellationToken)
    {
        var options = quotaOptions.CurrentValue;
        var timeZone = options.ResolveTimeZone();
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();

        var definitions = await store.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);

        var usage = await store.GetUsageAsync(
            new QuotaUsageQuery
            {
                TenantId = tenantId,
                AgentName = agentName,
                Period = period,
                PeriodStarts = QuotaPeriodCalculator.GetAllPeriodStarts(now, timeZone),
            },
            cancellationToken).ConfigureAwait(false);

        // Only the counters of the CURRENT period are returned: past periods
        // are noise for the "usage bar" and would produce a wrong percentage in
        // the UI. The store already filters; this second pass keeps the
        // answer right behind a custom store written before the filter existed.
        var current = usage
            .Where(record => record.PeriodStart == QuotaPeriodCalculator.GetPeriodStart(now, record.Period, timeZone))
            .ToList();

        return TypedResults.Ok(new QuotaUsageResponse
        {
            TenantId = tenantId,
            TimeZone = options.TimeZone,
            Usage = current,
            Definitions = definitions,
            DailyResetsAt = QuotaPeriodCalculator.GetPeriodEnd(now, QuotaPeriod.Daily, timeZone),
            MonthlyResetsAt = QuotaPeriodCalculator.GetPeriodEnd(now, QuotaPeriod.Monthly, timeZone),
        });
    }

    /// <summary>Summarizes a rule as JSON for the audit trail.</summary>
    /// <remarks>
    /// A rule carries no secret, so there is no field for the secret filter to
    /// redact; the entry still passes through <see cref="AuditRecorder"/> and
    /// the filter is always applied.
    /// </remarks>
    private static string Describe(QuotaDefinition definition)
    {
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();

        if (definition.AgentName is { } agentName)
        {
            writer.WriteString("agentName", agentName);
        }
        else
        {
            writer.WriteNull("agentName");
        }

        writer.WriteString("period", definition.Period.ToString());
        WriteNullableNumber(writer, "maxRuns", definition.MaxRuns);
        WriteNullableNumber(writer, "maxTokens", definition.MaxTokens);
        WriteNullableDecimal(writer, "maxCost", definition.MaxCost);
        writer.WriteBoolean("enabled", definition.Enabled);
        writer.WriteEndObject();
        writer.Flush();

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteNullableDecimal(Utf8JsonWriter writer, string name, decimal? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static ProblemHttpResult Invalid(string detail)
        => TypedResults.Problem(
            title: "Quota invalid",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest);

    /// <summary>The services a quota write needs, whichever route names its tenant.</summary>
    private sealed record QuotaWriteServices(
        IQuotaStore Store,
        IAuditLog AuditLog,
        IAuditActorResolver ActorResolver,
        ILoggerFactory LoggerFactory,
        TraconMetrics Metrics);
}

[Description("Request body for saving a quota rule.")]
internal sealed record QuotaSaveRequest
{
    [Description(
        "Gets the agent the rule is bound to. If left empty, the rule applies to all\n" +
        "of the tenant's runs.")]
    public string? AgentName { get; init; }

    [Description("Gets the counter's reset interval.")]
    public QuotaPeriod Period { get; init; } = QuotaPeriod.Daily;

    [Description("Gets the maximum number of runs per period.")]
    public long? MaxRuns { get; init; }

    [Description("Gets the maximum number of tokens per period.")]
    public long? MaxTokens { get; init; }

    [Description("Gets the maximum monetary amount per period.")]
    public decimal? MaxCost { get; init; }

    [Description("Gets whether the rule is enabled.")]
    [DefaultValue(true)]
    public bool Enabled { get; init; } = true;
}

[Description("Response for the quota usage endpoint.")]
internal sealed record QuotaUsageResponse
{
    [Description("Gets the tenant identifier.")]
    public required string TenantId { get; init; }

    [Description("Gets the time zone the period boundaries are computed in.")]
    public required string TimeZone { get; init; }

    [Description("Gets the current period's counters.")]
    public required IReadOnlyList<QuotaUsageRecord> Usage { get; init; }

    [Description("Gets the defined quota rules. The UI computes the percentage from these.")]
    public required IReadOnlyList<QuotaDefinition> Definitions { get; init; }

    [Description("Gets the moment (UTC) the daily counters reset.")]
    public required DateTimeOffset DailyResetsAt { get; init; }

    [Description("Gets the moment (UTC) the monthly counters reset.")]
    public required DateTimeOffset MonthlyResetsAt { get; init; }
}
