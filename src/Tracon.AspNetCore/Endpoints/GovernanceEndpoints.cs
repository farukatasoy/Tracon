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

/// <summary>
/// Governance endpoints: tenants, MCP servers, and persistent tool approval rules.
/// </summary>
/// <remarks>
/// All endpoints are in the protected group. In particular, adding an MCP server
/// means accepting tool definitions from an external source; this endpoint is a security boundary.
/// </remarks>
internal static partial class GovernanceEndpoints
{
    /// <summary>Maps the governance endpoints.</summary>
    /// <param name="builder">The endpoint group.</param>
    /// <param name="roles">The resolved role policies.</param>
    /// <param name="crossTenantAccess">Whether a platform operator may target another tenant (read at map time).</param>
    public static void Map(IEndpointRouteBuilder builder, TraconRolePolicies roles, CrossTenantAccessMode crossTenantAccess)
    {
        MapTenants(builder, roles, crossTenantAccess);
        MapMcpServers(builder, roles);
        MapMcpPrompts(builder, roles);
        MapMcpResources(builder, roles);
        MapMcpSkills(builder, roles);
        MapMcpOAuthStart(builder, roles);
        MapApprovalRules(builder, roles);
    }

    /// <summary>
    /// Maps the OAuth callback endpoint. It must be mapped to a group SEPARATE
    /// from the other governance endpoints: the browser request redirected by the
    /// provider cannot carry our bearer token — the <c>state</c> parameter is the
    /// only valid proof of identity.
    /// </summary>
    /// <param name="builder">The endpoint group EXEMPT from bearer token checks, but subject to loopback+policy.</param>
    public static void MapMcpOAuthCallback(IEndpointRouteBuilder builder)
    {
        builder.MapGet("/api/mcp-servers/{name}/oauth/callback", async Task<ContentHttpResult> (
                string name,
                string? code,
                string? state,
                string? iss,
                string? error,
                [FromServices] IMcpOAuthCoordinator? coordinator,
                CancellationToken cancellationToken) =>
            {
                if (coordinator is null)
                {
                    return OAuthCallbackPage("MCP OAuth is not registered.", success: false);
                }

                // Whitespace is no state either: the coordinator's argument guard throws for it, which was a 500.
                if (string.IsNullOrWhiteSpace(state))
                {
                    return OAuthCallbackPage("Invalid request: the state value is missing.", success: false);
                }

                var result = await coordinator
                    .CompleteAsync(state, error is null ? code : null, iss, cancellationToken)
                    .ConfigureAwait(false);

                return result.Status == McpOAuthOperationStatus.Ok
                    ? OAuthCallbackPage(
                        $"Authorization for server '{result.ServerName}' is complete. You can close this tab.",
                        success: true)
                    : OAuthCallbackPage(DescribeOAuthFailure(result), success: false);
            })
            .WithName("TraconMcpOAuthCallback")
            .WithTags("Tracon", "Governance")
            .WithSummary("Processes the OAuth provider's callback request.")
            .WithDescription(
                "This endpoint is outside the access layers: the browser redirected by the " +
                "provider cannot carry our bearer token. Security relies on the single-use 'state' value. " +
                "The answer is a small HTML page the browser shows, not data a client reads.")
            .Produces<string>(StatusCodes.Status200OK, contentType: "text/html");
    }

    /// <summary>Maps the client ID metadata document an authorization server reads about Tracon as a client.</summary>
    /// <param name="builder">The anonymous endpoint group: no bearer token, loopback or authorization policy.</param>
    public static void MapMcpOAuthClientMetadata(IEndpointRouteBuilder builder)
    {
        builder.MapGet("/api/mcp-servers/{name}/oauth/client-metadata", Results<Ok<McpOAuthClientMetadataResponse>, ProblemHttpResult> (
                string name,
                [FromServices] IMcpOAuthCoordinator? coordinator) =>
            {
                // A function of the name and the configuration: no store is read, so the answer says nothing about
                // which servers or tenants exist.
                if (coordinator?.DescribeClient(name) is not { } client)
                {
                    return TypedResults.Problem(
                        title: "Client metadata not published",
                        detail: "No client ID metadata document is published at this address.",
                        statusCode: StatusCodes.Status404NotFound);
                }

                return TypedResults.Ok(new McpOAuthClientMetadataResponse
                {
                    ClientId = client.ClientId,
                    ClientName = client.ClientName,
                    RedirectUris = [client.RedirectUri],
                    GrantTypes = ["authorization_code", "refresh_token"],
                    ResponseTypes = ["code"],
                    TokenEndpointAuthMethod = "none",
                    TokenEndpointAuthMethodsSupported = ["none"],
                });
            })
            // The authorization server fetches the document with no credential of Tracon's or of the host's.
            .AllowAnonymous()
            .WithName("TraconMcpOAuthClientMetadata")
            .WithTags("Tracon", "Governance")
            .WithSummary("Returns the OAuth client ID metadata document of an MCP server.")
            .WithDescription(
                "Anonymous: the authorization server of an MCP server saved with 'oauthClientRegistration: " +
                "ClientMetadataDocument' reads it from the client id address. The answer depends only on the name in " +
                "the path and on 'Tracon:Mcp:OAuthCallbackBaseUri', which has to be HTTPS; it carries no secret and " +
                "says nothing about which servers exist. Mapped only while " +
                "'TraconEndpointOptions.MapMcpOAuthClientMetadata' is on.")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static string DescribeOAuthFailure(McpOAuthCompleteResult result)
        => result.Status switch
        {
            McpOAuthOperationStatus.InvalidState => result.Error ?? "The authorization session was not found or has expired. Try again.",
            McpOAuthOperationStatus.AuthorizationFailed => result.Error ?? "Authorization was rejected by the provider.",
            _ => "An unexpected error occurred.",
        };

    private static ContentHttpResult OAuthCallbackPage(string message, bool success)
        => TypedResults.Text(
            $$"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><title>MCP OAuth</title></head>
            <body style="font-family: system-ui, sans-serif; padding: 2rem; max-width: 40rem; margin: 0 auto;">
            <h1>{{(success ? "Authorization complete" : "Authorization failed")}}</h1>
            <p>{{System.Net.WebUtility.HtmlEncode(message)}}</p>
            <script>if (window.opener) { window.close(); }</script>
            </body>
            </html>
            """,
            "text/html; charset=utf-8");

    private static void MapTenants(IEndpointRouteBuilder builder, TraconRolePolicies roles, CrossTenantAccessMode crossTenantAccess)
    {
        builder.MapGet("/api/tenants/current", async Task<Ok<CurrentTenantResponse>> (
                HttpContext httpContext,
                ITenantContext tenants) =>
            {
                var tenantId = tenants.TenantId;
                var canSwitch = await CanSwitchTenantAsync(httpContext, crossTenantAccess).ConfigureAwait(false);

                return TypedResults.Ok(new CurrentTenantResponse
                {
                    TenantId = tenantId,
                    OwnTenantId = TargetTenantRequestContext.GetOwnTenant(httpContext) ?? tenantId,
                    CanSwitchTenant = canSwitch,

                    // A caller without platform authority does not learn the installation's setting.
                    CrossTenantAccess = canSwitch ? crossTenantAccess : CrossTenantAccessMode.Off,
                });
            })
            .RequireRole(roles.Reader)
            .WithName("TraconCurrentTenant")
            .WithTags("Tracon", "Governance")
            .WithSummary("Returns the current request's tenant.")
            .WithDescription(
                "The tenant is resolved from the request. In a single-tenant setup, it always " +
                "returns the default tenant. This endpoint is in the protected group; /api/meta does not carry tenant information. " +
                "'ownTenantId' is the caller's own tenant and differs from 'tenantId' only while the request targets another " +
                $"tenant with the {WireIdentity.Of(builder.ServiceProvider).EffectiveTargetTenantHeaderName} header. 'canSwitchTenant' says whether this caller may do so; " +
                "'crossTenantAccess' is the mode in effect for it (Off when it may not).");

        builder.MapGet("/api/tenants/directory", async Task<Results<Ok<IReadOnlyList<TenantDirectoryEntry>>, ProblemHttpResult>> (
                HttpContext httpContext,
                ITenantDirectory directory,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                // The list of tenants is the installation's customer list: with the feature off it is not handed out,
                // whatever authority the caller has.
                if (crossTenantAccess == CrossTenantAccessMode.Off || !TenantSeparation.IsSeparated(httpContext.RequestServices))
                {
                    return TypedResults.Problem(
                        title: "Cross-tenant access disabled",
                        detail: "The tenant directory is available only while cross-tenant access is on and tenants are separated.",
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var logger = loggerFactory.CreateLogger(typeof(GovernanceEndpoints).FullName!);
                IReadOnlyList<TenantDirectoryEntry> entries;

                try
                {
                    entries = await directory.ListAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
                {
                    // The directory is the host's code and its message can name anything (a connection string, a
                    // server address): it goes to the log under a reference, never into the answer.
                    var reference = Guid.NewGuid().ToString("N");
                    LogDirectoryFailed(logger, exception, reference);

                    return TypedResults.Problem(
                        title: "Tenant directory unavailable",
                        detail: $"The tenant directory could not be read. A tenant can still be targeted by its identifier. Reference: {reference}.",
                        statusCode: StatusCodes.Status500InternalServerError);
                }

                var listed = TenantDirectoryEntries.Canonicalize(entries ?? [], logger);
                var tenancyOptions = httpContext.RequestServices.GetService<IOptions<TraconTenancyOptions>>()?.Value;

                // A tenant the allow list keeps out cannot be targeted, so it is not offered.
                return TypedResults.Ok<IReadOnlyList<TenantDirectoryEntry>>(tenancyOptions is { AllowedTenants.Count: > 0 }
                    ? [.. listed.Where(entry => HttpTenantContext.IsAllowed(entry.TenantId, tenancyOptions))]
                    : listed);
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .RequirePlatformAuthority()
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .WithName("TraconTenantDirectory")
            .WithTags("Tracon", "Governance")
            .WithSummary("Lists the tenants a platform operator can target.")
            .WithDescription(
                "Reads ITenantDirectory: by default the registered tenants with their display names joined with the tenants the " +
                "retention source names. Identifiers are canonical, unique and sorted; with an allow list set only allowed tenants " +
                "are listed. Answers 403 while cross-tenant access is off, in a single-tenant installation, or to a caller " +
                "without platform authority. A failing directory answers 500 without its message.");

        builder.MapGet("/api/tenants", async Task<Ok<IReadOnlyList<TenantDescriptor>>> (
                ITenantStore tenants,
                CancellationToken cancellationToken)
                => TypedResults.Ok(await tenants.ListAsync(cancellationToken).ConfigureAwait(false)))
            // 🚨 Admin, not Reader. This endpoint is [TenantAgnostic]: it returns
            // EVERY tenant in the installation, and its own exemption text says it
            // "exists for the management surface (Admin policy)". It asked for
            // Reader, so the lowest role could read the customer list of a
            // multi-tenant installation. The sibling PUT and DELETE were already
            // Admin; only the listing had slipped.
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .RequirePlatformAuthority()
            .WithName("TraconListTenants")
            .WithTags("Tracon", "Governance")
            .WithSummary("Lists registered tenants.")
            .WithDescription(
                "A tenant record is NOT REQUIRED to run. The tenant_id in other tables is the same " +
                "text as this record's slug value, but it is not connected by a foreign key; " +
                "a tenant with no record does not produce an error at runtime. The records are also " +
                "the tenant list of remote MCP tool discovery, the built-in retention fan-out and the " +
                "quota usage metric. The list names every tenant of the installation, so it requires " +
                "platform authority (403 otherwise).");

        builder.MapPut("/api/tenants/{slug}", async Task<Results<Ok<TenantDescriptor>, ProblemHttpResult>> (
                string slug,
                HttpContext httpContext,
                ITenantStore tenants,
                CancellationToken cancellationToken) =>
            {
                if (!HttpTenantContext.IsValidTenantId(slug))
                {
                    return TypedResults.Problem(
                        title: "Tenant key invalid",
                        detail: "The key must be at most 64 characters and contain only letters, " +
                                "digits, dots, underscores, and hyphens.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var (request, bindError) = await RequestBodyBinding
                    .ReadAsync<TenantRequest>(httpContext, cancellationToken)
                    .ConfigureAwait(false);

                if (bindError is not null)
                {
                    return bindError;
                }

                var displayName = request!.DisplayName;

                var saved = await tenants.SaveAsync(
                    new TenantDescriptor
                    {
                        Id = Guid.Empty,
                        Slug = slug,
                        DisplayName = string.IsNullOrWhiteSpace(displayName) ? slug : displayName,
                    },
                    cancellationToken).ConfigureAwait(false);

                return TypedResults.Ok(saved);
            })
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .RequirePlatformAuthorityForOtherTenant("slug")
            .WithName("TraconSaveTenant")
            .WithTags("Tracon", "Governance")
            .WithSummary("Adds or updates a tenant record.")
            .WithDescription(
                "The record gives a tenant key its display name and puts the tenant on the list " +
                "that remote MCP tool discovery, the built-in retention fan-out and the quota usage " +
                "metric read. Creating one does not create the tenant, and deleting one does not " +
                "remove its data. The slug comes from the path and must be at most 64 characters of " +
                "letters, digits, dots, underscores, and hyphens (400 otherwise) — it is the " +
                "same text stored as 'tenant_id' on every other row, and it is folded to " +
                "lower case for the same reason, so 'Acme' and 'acme' name one record. " +
                "An empty display name falls back to the slug. A tenant other than the " +
                "caller's own requires platform authority (403 otherwise).")
            .Accepts<TenantRequest>("application/json");

        builder.MapDelete("/api/tenants/{slug}", async Task<Results<NoContent, ProblemHttpResult>> (
                string slug,
                ITenantStore tenants,
                CancellationToken cancellationToken)
                => await tenants.DeleteAsync(slug, cancellationToken).ConfigureAwait(false)
                    ? TypedResults.NoContent()
                    : TypedResults.Problem(
                        title: "Tenant not found",
                        detail: $"There is no tenant record with key '{slug}'.",
                        statusCode: StatusCodes.Status404NotFound))
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.PlatformAdmin)
            .RequirePlatformAuthorityForOtherTenant("slug")
            .WithName("TraconDeleteTenant")
            .WithTags("Tracon", "Governance")
            .WithSummary("Deletes a tenant record.")
            .WithDescription(
                "Only the record is deleted; the tenant's agents, sessions, and runs remain. Without " +
                "the record, remote MCP tool discovery no longer includes the tenant, the built-in " +
                "retention fan-out sweeps it only if it has a retention policy of its own, and the " +
                "quota usage metric stops reporting it. Discovery and the fan-out always include the " +
                "default tenant. Saving the record again restores this. A tenant other than the " +
                "caller's own requires platform authority (403 otherwise).");
    }

    private static void MapMcpServers(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/mcp-servers", async Task<Ok<IReadOnlyList<McpServerDefinition>>> (
                IMcpServerStore servers,
                ITenantContext tenants,
                CancellationToken cancellationToken)
                => TypedResults.Ok<IReadOnlyList<McpServerDefinition>>(
                    [.. (await servers.ListAsync(tenants.TenantId, cancellationToken).ConfigureAwait(false))
                        .Select(MaskHeaders)]))
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconListMcpServers")
            .WithTags("Tracon", "Governance")
            .WithSummary("Lists registered remote MCP servers.")
            .WithDescription(
                "No credential value is stored: 'headerConfigurationKeys' carries only the NAME of " +
                "the configuration key each value is read from, and is returned as stored. Plain 'headers' are stored " +
                "as sent and are returned with their NAMES only: every value is replaced with '***'.");

        builder.MapPut("/api/mcp-servers/{name}", async Task<Results<Ok<McpServerDefinition>, ProblemHttpResult>> (
                string name,
                HttpContext httpContext,
                IMcpServerStore servers,
                ITenantContext tenants,
                IOptionsMonitor<TraconEgressOptions> egressOptions,
                IOptionsMonitor<TraconMcpSecurityOptions> mcpSecurityOptions,
                IOptions<TraconOptions> coreOptions,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var (bound, bindError) = await RequestBodyBinding
                    .ReadAsync<McpServerRequest>(httpContext, cancellationToken)
                    .ConfigureAwait(false);

                if (bindError is not null)
                {
                    return bindError;
                }

                var request = bound!;

                if (McpServerWriteRules.Validate(
                        name,
                        request,
                        tenants.TenantId,
                        coreOptions.Value.DefaultTenantId,
                        egressOptions.CurrentValue,
                        mcpSecurityOptions.CurrentValue) is { } invalid)
                {
                    return invalid.ToProblem();
                }

                var previous = await servers.GetAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false);
                var (headers, headerKeys) = McpServerWriteRules.EffectiveHeaders(request, previous);

                if (McpServerWriteRules.ValidateHeaders(
                        request,
                        headers,
                        headerKeys,
                        tenants.TenantId,
                        coreOptions.Value.DefaultTenantId,
                        mcpSecurityOptions.CurrentValue) is { } invalidHeaders)
                {
                    return invalidHeaders.ToProblem();
                }

                var endpoint = new Uri(request.Endpoint, UriKind.Absolute);

                if (McpServerWriteRules.RejectApprovalWaiverWithoutSecurityAdmin(httpContext, name, previous, endpoint, request) is { } waiverDenied)
                {
                    return waiverDenied.ToProblem();
                }

                WarnWhenPreservedHeadersMove(
                    loggerFactory.CreateLogger("Tracon.GovernanceEndpoints"),
                    name,
                    previous,
                    endpoint,
                    request);

                var saved = await servers.SaveAsync(
                    McpServerWriteRules.ToDefinition(name, request, endpoint, tenants.TenantId, headers, headerKeys),
                    cancellationToken).ConfigureAwait(false);

                return TypedResults.Ok(MaskHeaders(saved));
            })
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .AddEndpointFilter(new RemovedFieldFilter("authorizationConfigurationKey", "headerConfigurationKeys[\"Authorization\"]"))
            .WithName("TraconSaveMcpServer")
            .WithTags("Tracon", "Governance")
            .WithSummary("Adds or updates a remote MCP server.")
            .Accepts<McpServerRequest>("application/json")
            .WithDescription(
                "SECURITY BOUNDARY. Adding an MCP server means accepting tool definitions " +
                "from an external source. Only http/https addresses are accepted; local process " +
                "(stdio) transport is not supported. A refused server answers with the stable 'code' " +
                "of the rule and 'messages'. Tools require approval by default; saving " +
                "'requiresApproval: false' for a new server, for a server that required approval, " +
                "or together with a new 'endpoint' also requires the 'SecurityAdmin' scope when " +
                "the call uses an API key (403 otherwise). A " +
                "configuration key name must be under the configured allowed prefix and inside " +
                "the tenant's own key space — '{prefix}{tenantId}:...'; a flat name directly " +
                "under the prefix belongs to the default tenant (400 otherwise). A credential " +
                "header (Authorization, X-Api-Key, Cookie, any name ending in '-key') is declared " +
                "in 'headerConfigurationKeys' as the NAME of the configuration key its value is " +
                "read from; the same header in plain 'headers' is rejected with 400, because " +
                "plain header values are stored as given. No response returns a plain header " +
                "value: the saved record comes back with every one replaced by '***', and a " +
                "header whose value is '***' is rejected with 400. A header name may appear only " +
                "once across both maps (case-insensitive, 400 otherwise), and 'Authorization' in " +
                "'headerConfigurationKeys' cannot be combined with OAuth. A body that carries the " +
                "removed field 'authorizationConfigurationKey' is rejected with 400 that names " +
                "'headerConfigurationKeys' as its replacement. 'headers' or 'headerConfigurationKeys' left out or null keeps the stored " +
                "map; '{}' removes it. 'oauthIssuer' left out or null keeps the stored address; '' removes it. Every other field is replaced. Changing 'endpoint' without " +
                "sending the maps keeps them, so the stored headers and the resolved credential " +
                "values go to the NEW address.");

        builder.MapDelete("/api/mcp-servers/{name}", async Task<Results<NoContent, ProblemHttpResult>> (
                string name,
                IMcpServerStore servers,
                ITenantContext tenants,
                CancellationToken cancellationToken)
                => await servers.DeleteAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false)
                    ? TypedResults.NoContent()
                    : TypedResults.Problem(
                        title: "MCP server not found",
                        detail: $"There is no server named '{name}'.",
                        statusCode: StatusCodes.Status404NotFound))
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconDeleteMcpServer")
            .WithTags("Tracon", "Governance")
            .WithSummary("Deletes a remote MCP server.")
            .WithDescription(
                "The registration is removed, so the tools it contributed stop being offered to " +
                "agents. Agent definitions that name those tools are not rewritten and will fail " +
                "validation on their next save — check which agents use the server before " +
                "removing it. No request is made to the remote server itself. An unknown name " +
                "returns 404.");

        builder.MapPost("/api/mcp-servers/refresh", async Task<Results<Ok<McpRefreshResponse>, ProblemHttpResult>> (
                [FromServices] IMcpToolRefresher? refresher,
                IAuditLog auditLog,
                IAuditActorResolver actorResolver,
                ITenantContext tenants,
                ILoggerFactory loggerFactory,
                [FromServices] TraconMetrics metrics,
                CancellationToken cancellationToken) =>
            {
                if (refresher is null)
                {
                    return TypedResults.Problem(
                        title: "MCP not registered",
                        detail: "MCP servers are not enabled on this server, so there are no tools to discover.",
                        statusCode: StatusCodes.Status501NotImplemented);
                }

                var outcome = await refresher.RefreshAsync(cancellationToken).ConfigureAwait(false);

                // A manual refresh is not a write to a registered server; that is why
                // the audit trail is written here, in the endpoint layer.
                await AuditRecorder.WriteAsync(
                    auditLog,
                    actorResolver,
                    loggerFactory.CreateLogger("Tracon.GovernanceEndpoints"),
                    metrics,
                    tenants.TenantId,
                    action: "mcp.refresh",
                    entity: "mcp:*",
                    before: null,
                    after: AuditPayload.Write(writer => writer.WriteNumber("toolCount", outcome.ToolCount)),
                    cancellationToken).ConfigureAwait(false);

                return TypedResults.Ok(new McpRefreshResponse { ToolCount = outcome.ToolCount });
            })
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsAdmin)
            .WithName("TraconRefreshMcpTools")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Governance")
            .WithSummary("Refreshes the tool list of remote MCP servers now.")
            .WithDescription(
                "The refresh normally happens in the background at fixed intervals. This endpoint " +
                "lets the tools of a newly added server appear without waiting for the next " +
                "scheduled refresh.");
    }

    private static void MapMcpPrompts(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/mcp-servers/{name}/prompts", async Task<Results<Ok<IReadOnlyList<McpPromptSummary>>, ProblemHttpResult>> (
                string name,
                [FromServices] IMcpPromptClient? prompts,
                ITenantContext tenants,
                CancellationToken cancellationToken) =>
            {
                if (prompts is null)
                {
                    return McpNotRegisteredProblem();
                }

                var result = await prompts.ListPromptsAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false);

                return result.Status switch
                {
                    McpOperationStatus.Ok => TypedResults.Ok(result.Prompts),
                    McpOperationStatus.ServerNotFound => McpServerNotFoundProblem(name),
                    McpOperationStatus.CapabilityUnsupported => McpCapabilityUnsupportedProblem(name, "prompts"),
                    _ => McpConnectionFailedProblem(name),
                };
            })
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconListMcpPrompts")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Governance")
            .WithSummary("Gets an MCP server's prompt list.")
            .WithDescription("If the server does not advertise the 'prompts' capability, the request is never sent.");

        builder.MapPost("/api/mcp-servers/{name}/prompts/{prompt}", async Task<Results<Ok<McpPromptContent>, ProblemHttpResult>> (
                string name,
                string prompt,
                HttpContext httpContext,
                [FromServices] IMcpPromptClient? prompts,
                ITenantContext tenants,
                CancellationToken cancellationToken) =>
            {
                if (prompts is null)
                {
                    return McpNotRegisteredProblem();
                }

                // The server names its prompts, and a name can hold a slash.
                prompt = SentRouteValue.Of(httpContext, prompt);

                var (request, bindError) = await RequestBodyBinding
                    .ReadOptionalAsync<McpPromptArgumentsRequest>(httpContext, cancellationToken)
                    .ConfigureAwait(false);

                if (bindError is not null)
                {
                    return bindError;
                }

                var (status, content) = await prompts
                    .GetPromptAsync(tenants.TenantId, name, prompt, request?.Arguments, cancellationToken)
                    .ConfigureAwait(false);

                return status switch
                {
                    McpOperationStatus.Ok => TypedResults.Ok(content!),
                    McpOperationStatus.ServerNotFound => McpServerNotFoundProblem(name),
                    McpOperationStatus.CapabilityUnsupported => McpCapabilityUnsupportedProblem(name, "prompts"),
                    McpOperationStatus.ItemNotFound => McpItemNotFoundProblem("Prompt", prompt),
                    _ => McpConnectionFailedProblem(name),
                };
            })
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconGetMcpPrompt")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Governance")
            .WithSummary("Resolves an MCP prompt's content with arguments.")
            .Accepts<McpPromptArgumentsRequest>(true, "application/json")
            .WithDescription(
                "The returned content is a SNAPSHOT: it must be copied into the agent's instructions; " +
                "it is not re-fetched at runtime. The 'hash' field is for tracking changes on the server.");
    }

    private static void MapMcpResources(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/mcp-servers/{name}/resources", async Task<Results<Ok<IReadOnlyList<McpResourceSummary>>, ProblemHttpResult>> (
                string name,
                [FromServices] IMcpResourceClient? resources,
                ITenantContext tenants,
                CancellationToken cancellationToken) =>
            {
                if (resources is null)
                {
                    return McpNotRegisteredProblem();
                }

                var result = await resources.ListResourcesAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false);

                return result.Status switch
                {
                    McpOperationStatus.Ok => TypedResults.Ok(result.Resources),
                    McpOperationStatus.ServerNotFound => McpServerNotFoundProblem(name),
                    McpOperationStatus.CapabilityUnsupported => McpCapabilityUnsupportedProblem(name, "resources"),
                    _ => McpConnectionFailedProblem(name),
                };
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconListMcpResources")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Governance")
            .WithSummary("Gets an MCP server's resource list.")
            .WithDescription("If the server does not advertise the 'resources' capability, the request is never sent.");

        builder.MapGet("/api/mcp-servers/{name}/resources/read", async Task<Results<Ok<McpResourceContent>, ProblemHttpResult>> (
                string name,
                string uri,
                [FromServices] IMcpResourceClient? resources,
                ITenantContext tenants,
                CancellationToken cancellationToken) =>
            {
                if (resources is null)
                {
                    return McpNotRegisteredProblem();
                }

                var (status, content) = await resources
                    .ReadResourceAsync(tenants.TenantId, name, uri, cancellationToken)
                    .ConfigureAwait(false);

                return status switch
                {
                    McpOperationStatus.Ok => TypedResults.Ok(content!),
                    McpOperationStatus.ServerNotFound => McpServerNotFoundProblem(name),
                    McpOperationStatus.CapabilityUnsupported => McpCapabilityUnsupportedProblem(name, "resources"),
                    McpOperationStatus.UriNotDeclared => McpUriNotDeclaredProblem(uri),
                    McpOperationStatus.ItemNotFound => McpItemNotFoundProblem("Resource", uri),
                    _ => McpConnectionFailedProblem(name),
                };
            })
            .RequireRole(roles.Operator)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconReadMcpResource")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Governance")
            .WithSummary("Reads an MCP resource.")
            .WithDescription(
                "Only URIs advertised by the server's ListResourcesAsync are accepted; " +
                "an arbitrary URI is rejected because it carries an SSRF risk.");
    }

    private static void MapMcpSkills(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/mcp-servers/{name}/skills", async Task<Results<Ok<IReadOnlyList<McpSkillSummary>>, ProblemHttpResult>> (
                string name,
                [FromServices] IMcpSkillClient? skills,
                ITenantContext tenants,
                CancellationToken cancellationToken) =>
            {
                if (skills is null)
                {
                    return McpNotRegisteredProblem();
                }

                var result = await skills.ListSkillsAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false);

                return result.Status switch
                {
                    McpOperationStatus.Ok => TypedResults.Ok(result.Skills),
                    McpOperationStatus.ServerNotFound => McpServerNotFoundProblem(name),
                    McpOperationStatus.CapabilityUnsupported => McpCapabilityUnsupportedProblem(name, "skills"),
                    _ => McpConnectionFailedProblem(name),
                };
            })
            .RequireRole(roles.Reader)
            .RequireApiKeyScope(ApiKeyScope.AgentsRead)
            .WithName("TraconListMcpSkills")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Governance")
            .WithSummary("Gets an MCP server's skill list.")
            .WithDescription(
                "The skills the server publishes through the MCP Skills extension, at most " +
                "Tracon:Mcp:MaxSkillsPerServer. An agent refers to one by server and name in 'mcpSkills'; " +
                "'contentSha256' is the value of its content pin. If the server does not declare the " +
                "extension, the request is never sent.");
    }

    private static void MapMcpOAuthStart(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapPost("/api/mcp-servers/{name}/oauth/start", async Task<Results<Ok<McpOAuthStartResponse>, ProblemHttpResult>> (
                string name,
                [FromServices] IMcpOAuthCoordinator? coordinator,
                IAuditLog auditLog,
                IAuditActorResolver actorResolver,
                ITenantContext tenants,
                ILoggerFactory loggerFactory,
                [FromServices] TraconMetrics metrics,
                CancellationToken cancellationToken) =>
            {
                if (coordinator is null)
                {
                    return McpNotRegisteredProblem();
                }

                var result = await coordinator.StartAsync(tenants.TenantId, name, cancellationToken).ConfigureAwait(false);

                if (result.AuthorizationServerChange is { } change)
                {
                    // Best-effort, as every refusal entry is. The request's cancellation does not drop it: the
                    // change was seen. The address is the field "issuer" because the audit's secret filter masks a
                    // field whose name holds "authorization".
                    await AuditRecorder.WriteAsync(
                        auditLog,
                        actorResolver,
                        loggerFactory.CreateLogger("Tracon.GovernanceEndpoints"),
                        metrics,
                        tenants.TenantId,
                        action: "mcp.oauth.authorization-server-changed",
                        entity: $"mcp:{name}",
                        before: AuditPayload.Write(writer => writer.WriteString(
                            "issuer",
                            McpAuthorizationServerChange.Describe(change.Previous))),
                        after: AuditPayload.Write(writer =>
                        {
                            writer.WriteString("issuer", McpAuthorizationServerChange.Describe(change.Current));
                            writer.WriteString("outcome", change.Followed ? "followed" : "stopped");
                        }),
                        CancellationToken.None).ConfigureAwait(false);
                }

                return result.Status switch
                {
                    McpOAuthOperationStatus.Ok => TypedResults.Ok(new McpOAuthStartResponse
                    {
                        AuthorizationUri = result.AuthorizationUri!.ToString(),
                        State = result.State!,
                    }),
                    McpOAuthOperationStatus.ServerNotFound => McpServerNotFoundProblem(name),
                    McpOAuthOperationStatus.NotConfigured => TypedResults.Problem(
                        title: "OAuth not configured",
                        detail: "OAuth is not enabled for this MCP server, its flow is not the authorization code flow, " +
                                "no OAuth callback address is configured, or the server has no client id to present " +
                                "(a client ID metadata document needs an HTTPS callback address).",
                        statusCode: StatusCodes.Status409Conflict),
                    McpOAuthOperationStatus.AlreadyAuthorized => TypedResults.Problem(
                        title: "Already authorized",
                        detail: $"Server '{name}' accepted the connection without asking for an authorization, so there is nothing " +
                                "to authorize: its stored token still works, or it needs none.",
                        statusCode: StatusCodes.Status409Conflict),
                    McpOAuthOperationStatus.AuthorizationServerChanged => TypedResults.Problem(
                        title: "Authorization server changed",
                        detail: result.Error,
                        statusCode: StatusCodes.Status409Conflict),
                    _ => McpConnectionFailedProblem(name),
                };
            })
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.SecurityAdmin)
            .WithName("TraconStartMcpOAuth")
            .ProducesProblem(StatusCodes.Status501NotImplemented)
            .WithTags("Tracon", "Governance")
            .WithSummary("Starts the OAuth authorization flow for an MCP server.")
            .WithDescription(
                "The administrator is redirected to the returned 'authorizationUri'. After approval, " +
                "the provider redirects back to the '/oauth/callback' endpoint; that endpoint uses the 'state' value for CSRF protection. " +
                "The first authorization that succeeds records the authorization server in 'oauthIssuer'. When the MCP " +
                "server names another one later, a registration without a client secret is authorized again at the new " +
                "one, which is then recorded; a registration with a client secret answers 409, and that request sends " +
                "nothing to the new server. Both outcomes are written to the audit trail as " +
                "'mcp.oauth.authorization-server-changed'. While 'oauthIssuer' is empty and no token is stored there is " +
                "nothing to compare, and the authorization goes to the server the MCP server names, client secret " +
                "included; save 'oauthIssuer' first to decide the server yourself. A server that accepts the connection " +
                "without asking for an authorization, because the stored token still works, answers 409.");
    }

    private static ProblemHttpResult McpNotRegisteredProblem()
        => TypedResults.Problem(
            title: "MCP not registered",
            detail: "MCP servers are not enabled on this server.",
            statusCode: StatusCodes.Status501NotImplemented);

    private static ProblemHttpResult McpServerNotFoundProblem(string name)
        => TypedResults.Problem(
            title: "MCP server not found",
            detail: $"There is no server named '{name}'.",
            statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult McpCapabilityUnsupportedProblem(string name, string capability)
        => TypedResults.Problem(
            title: "Server does not support this",
            detail: $"Server '{name}' does not advertise the '{capability}' capability.",
            statusCode: StatusCodes.Status409Conflict);

    private static ProblemHttpResult McpConnectionFailedProblem(string name)
        => TypedResults.Problem(
            title: "Could not connect to server",
            detail: $"Server '{name}' could not be reached, or the request failed.",
            statusCode: StatusCodes.Status502BadGateway);

    private static ProblemHttpResult McpUriNotDeclaredProblem(string uri)
        => TypedResults.Problem(
            title: "Resource not declared",
            detail: $"'{uri}' is not in this server's resource list.",
            statusCode: StatusCodes.Status400BadRequest);

    private static ProblemHttpResult McpItemNotFoundProblem(string kind, string name)
        => TypedResults.Problem(
            title: $"{kind} not found",
            detail: $"'{name}' does not exist on the server.",
            statusCode: StatusCodes.Status404NotFound);

    private static void MapApprovalRules(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapGet("/api/approvals/rules", async Task<Ok<IReadOnlyList<ToolApprovalRule>>> (
                IToolApprovalRuleStore rules,
                ITenantContext tenants,
                CancellationToken cancellationToken)
                => TypedResults.Ok(await rules.ListAsync(tenants.TenantId, cancellationToken).ConfigureAwait(false)))
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconListApprovalRules")
            .WithTags("Tracon", "Governance")
            .WithSummary("Lists persistent 'don't ask again' approval rules.")
            .WithDescription(
                "Each rule pre-approves a tool call so it never reaches the approval mailbox " +
                "again, which makes this list a standing grant worth reviewing. A rule with no " +
                "agent name applies to every agent in the tenant. When it carries an arguments " +
                "hash the rule matches only that exact call; without one it matches every call " +
                "to that tool. Rules do not expire — remove one to start asking again.");

        builder.MapPost("/api/approvals/rules", async Task<Results<Created<ToolApprovalRule>, ProblemHttpResult>> (
                HttpContext httpContext,
                IToolApprovalRuleStore rules,
                ITenantContext tenants,
                IToolRegistry tools,
                IAuditActorResolver actorResolver,
                CancellationToken cancellationToken) =>
            {
                var (bound, bindError) = await RequestBodyBinding
                    .ReadAsync<ToolApprovalRuleRequest>(httpContext, cancellationToken)
                    .ConfigureAwait(false);

                if (bindError is not null)
                {
                    return bindError;
                }

                var request = bound!;

                if (ValidateRule(request) is { } invalid)
                {
                    return invalid;
                }

                // The source the rule will be bound to. A tool of a server whose
                // tools are not discovered right now has no recordable source: a
                // rule written for it would bind to nothing and never approve the
                // tool once the server is back, so the request is refused instead.
                var sourceFingerprint = ToolSourceFingerprint.Of(tools, tenants.TenantId, request.ToolName);

                if (!ToolSourceFingerprint.IsRecordable(sourceFingerprint))
                {
                    return TypedResults.Problem(
                        title: "Tool source not discovered",
                        detail: $"'{request.ToolName}' belongs to an MCP server whose tools are not discovered right " +
                                "now. Refresh the server and write the rule once its tools are listed.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                var id = TraconId.NewId();

                var saved = await rules.AddAsync(
                    new ToolApprovalRule
                    {
                        Id = id,
                        TenantId = tenants.TenantId,
                        AgentName = request.AgentName,
                        ToolName = request.ToolName,
                        ArgumentConditions = request.ArgumentConditions,

                        // Stamped here, never taken from the request: the rule
                        // approves the tool of the source it was given for.
                        SourceFingerprint = sourceFingerprint,
                        CreatedBy = actorResolver.Resolve(),
                        CreatedAt = DateTimeOffset.UtcNow,
                    },
                    cancellationToken).ConfigureAwait(false);

                // AddAsync is an idempotent upsert (see IToolApprovalRuleStore.AddAsync):
                // a matching rule for the same scope already existed and its EXISTING id
                // (not the one just generated above) came back. The "remember this
                // decision" flow (ToolApprovalResolver) relies on that idempotence and
                // must stay silent; this admin-authored path surfaces it as a conflict
                // instead, so a second identical rule is never mistaken for a fresh one.
                if (saved.Id != id)
                {
                    return TypedResults.Problem(
                        title: "Rule already exists",
                        detail: "A rule for the same tool, agent, and conditions is already registered.",
                        statusCode: StatusCodes.Status409Conflict);
                }

                return TypedResults.Created($"/api/approvals/rules/{saved.Id}", saved);
            })
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.SecurityAdmin)
            .WithName("TraconCreateApprovalRule")
            .WithTags("Tracon", "Governance")
            .WithSummary("Creates a persistent, argument-conditioned approval rule.")
            .Accepts<ToolApprovalRuleRequest>("application/json")
            .WithDescription(
                "Writes a standing 'don't ask again' rule with an admin-authored comparison " +
                "(for example \"amount <= 100\"), evaluated on every call. There is no free-text " +
                "expression field: the operator is a closed set and conditions combine with AND " +
                "only. A code-defined policy (ITraconBuilder.AddToolApprovalPolicy) always " +
                "runs first and can override this rule in both directions. For a tool of an MCP " +
                "server the rule records the fingerprint of the server's current endpoint " +
                "('sourceFingerprint') and approves that tool only while the server keeps that " +
                "endpoint; a tool of a server whose tools are not discovered right now answers 409.");

        builder.MapDelete("/api/approvals/rules/{ruleId:guid}", async Task<Results<NoContent, ProblemHttpResult>> (
                Guid ruleId,
                IToolApprovalRuleStore rules,
                ITenantContext tenants,
                CancellationToken cancellationToken)
                => await rules.DeleteAsync(tenants.TenantId, ruleId, cancellationToken).ConfigureAwait(false)
                    ? TypedResults.NoContent()
                    : TypedResults.Problem(
                        title: "Rule not found",
                        detail: $"There is no approval rule with id '{ruleId}'.",
                        statusCode: StatusCodes.Status404NotFound))
            .RequireRole(roles.Admin)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconDeleteApprovalRule")
            .WithTags("Tracon", "Governance")
            .WithSummary("Revokes a persistent approval rule.")
            .WithDescription("After the rule is deleted, approval is asked again for that tool.");
    }

    private static ProblemHttpResult? ValidateRule(ToolApprovalRuleRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ToolName))
        {
            return TypedResults.Problem(
                title: "Tool name empty",
                detail: "'toolName' is required.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (request.ArgumentConditions.Count > ToolArgumentConditionLimits.MaxConditions)
        {
            return TypedResults.Problem(
                title: "Too many conditions",
                detail: $"A rule can carry at most {ToolArgumentConditionLimits.MaxConditions} conditions.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        foreach (var condition in request.ArgumentConditions)
        {
            if (ValidateCondition(condition) is { } invalid)
            {
                return invalid;
            }
        }

        return null;
    }

    private static ProblemHttpResult? ValidateCondition(ToolArgumentCondition condition)
    {
        if (string.IsNullOrWhiteSpace(condition.Path) || condition.Path.Length > ToolArgumentConditionLimits.MaxPathLength)
        {
            return TypedResults.Problem(
                title: "Invalid condition path",
                detail: $"'path' must be non-empty and at most {ToolArgumentConditionLimits.MaxPathLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (condition.Path.Split('.', StringSplitOptions.RemoveEmptyEntries).Length > ToolArgumentConditionLimits.MaxPathSegments)
        {
            return TypedResults.Problem(
                title: "Invalid condition path",
                detail: $"'path' can carry at most {ToolArgumentConditionLimits.MaxPathSegments} dotted segments.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        switch (condition.Operator)
        {
            case ToolArgumentOperator.Equals:
            case ToolArgumentOperator.NotEquals:
                if (condition.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                {
                    return InvalidValueProblem(condition.Operator, "text, number, or boolean");
                }

                break;

            case ToolArgumentOperator.GreaterThan:
            case ToolArgumentOperator.GreaterThanOrEqual:
            case ToolArgumentOperator.LessThan:
            case ToolArgumentOperator.LessThanOrEqual:
                if (condition.Value.ValueKind != JsonValueKind.Number)
                {
                    return InvalidValueProblem(condition.Operator, "a number");
                }

                break;

            case ToolArgumentOperator.In:
            case ToolArgumentOperator.NotIn:
                if (condition.Value.ValueKind != JsonValueKind.Array)
                {
                    return InvalidValueProblem(condition.Operator, "an array of text or numbers");
                }

                var count = 0;

                foreach (var element in condition.Value.EnumerateArray())
                {
                    if (++count > ToolArgumentConditionLimits.MaxListLength)
                    {
                        return TypedResults.Problem(
                            title: "List too long",
                            detail: $"An 'in'/'notIn' value can carry at most {ToolArgumentConditionLimits.MaxListLength} entries.",
                            statusCode: StatusCodes.Status400BadRequest);
                    }

                    if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                    {
                        return InvalidValueProblem(condition.Operator, "an array of text or numbers");
                    }
                }

                break;

            default:
                return TypedResults.Problem(
                    title: "Unknown operator",
                    detail: $"'{condition.Operator}' is not a recognized operator.",
                    statusCode: StatusCodes.Status400BadRequest);
        }

        return null;
    }

    private static ProblemHttpResult InvalidValueProblem(ToolArgumentOperator op, string expected)
        => TypedResults.Problem(
            title: "Invalid condition value",
            detail: $"Operator '{op}' expects {expected}.",
            statusCode: StatusCodes.Status400BadRequest);

    /// <summary>Returns a definition the way every response carries it: header names only.</summary>
    /// <param name="server">The stored definition.</param>
    /// <returns>A copy whose header values are all masked; the stored record is not changed.</returns>
    private static McpServerDefinition MaskHeaders(McpServerDefinition server)
        => server with { Headers = HeaderValueMask.Apply(server.Headers) };

    /// <summary>
    /// Logs when a save moves a server to another host while keeping its stored
    /// header maps without the request sending them.
    /// </summary>
    /// <remarks>
    /// A save can change the address alone: a map that nobody touched is not
    /// sent, so its headers and the resolved credential values go to the new
    /// host. The tenant key space rule keeps the key names inside the tenant, so
    /// this is not an escalation; the log makes it visible. Names only — a value
    /// is never logged.
    /// </remarks>
    private static void WarnWhenPreservedHeadersMove(
        ILogger logger,
        string name,
        McpServerDefinition? previous,
        Uri endpoint,
        McpServerRequest request)
    {
        var kept = McpServerWriteRules.HeaderNamesKeptAcrossHosts(previous, endpoint, request);

        if (previous is not null && kept.Count > 0 && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "MCP server '{ServerName}' moved from host '{PreviousHost}' to '{Host}' and kept its stored headers " +
                "({HeaderNames}); they are now sent to the new host.",
                name,
                previous.Endpoint.Host,
                endpoint.Host,
                string.Join(", ", kept));
        }
    }

    /// <summary>Says whether the caller may target another tenant through the management API.</summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="crossTenantAccess">The installation's mode.</param>
    /// <returns><see langword="true"/> when the mode is on, tenants are separated and the caller has platform authority.</returns>
    private static async ValueTask<bool> CanSwitchTenantAsync(HttpContext httpContext, CrossTenantAccessMode crossTenantAccess)
        => crossTenantAccess != CrossTenantAccessMode.Off
           && TenantSeparation.IsSeparated(httpContext.RequestServices)
           && await CrossTenantAuthority.CheckAsync(httpContext, targetTenantId: null).ConfigureAwait(false) is null;

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The tenant directory failed; reference {Reference}.")]
    private static partial void LogDirectoryFailed(ILogger logger, Exception exception, string reference);
}
