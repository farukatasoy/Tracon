using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;

namespace Tracon;

/// <summary>An implementation of <see cref="IMcpSkillClient"/>.</summary>
/// <remarks>
/// Each call creates a separate short-lived connection, as <see cref="McpResourceClient"/> does, and reads the
/// list with the same page limit and digest reporting as the run's skill source.
/// </remarks>
internal sealed class McpSkillClient : IMcpSkillClient
{
    private readonly IMcpServerStore _servers;
    private readonly IConfiguration _configuration;
    private readonly IOptions<TraconMcpOptions> _options;
    private readonly McpOAuthTokenCacheRegistry _tokenCaches;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EgressSocketGuard? _egressGuard;
    private readonly McpKeySpace _keySpace;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<McpSkillClient> _logger;

    public McpSkillClient(
        IMcpServerStore servers,
        IConfiguration configuration,
        IOptions<TraconMcpOptions> options,
        McpOAuthTokenCacheRegistry tokenCaches,
        ILoggerFactory loggerFactory,
        IOptions<TraconOptions> coreOptions,
        EgressSocketGuard? egressGuard = null,
        IOptions<TraconMcpSecurityOptions>? securityOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(servers);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tokenCaches);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(coreOptions);

        _servers = servers;
        _configuration = configuration;
        _options = options;
        _tokenCaches = tokenCaches;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<McpSkillClient>();
        _egressGuard = egressGuard;
        _keySpace = McpKeySpace.From(securityOptions, coreOptions);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<McpSkillListResult> ListSkillsAsync(
        string tenantId,
        string serverName,
        CancellationToken cancellationToken = default)
    {
        var (status, client) = await McpShortLivedConnection.ConnectAsync(
            tenantId,
            serverName,
            _servers,
            _configuration,
            _options.Value,
            _tokenCaches,
            _loggerFactory,
            _logger,
            _egressGuard,
            _keySpace,
            cancellationToken).ConfigureAwait(false);

        if (status != McpOperationStatus.Ok || client is null)
        {
            return new McpSkillListResult { Status = status };
        }

        try
        {
            var server = new McpSkillServer(serverName, new McpSkillProtocol(client), () => _options.Value, _timeProvider, _logger);

            if (!server.SupportsSkills)
            {
                return new McpSkillListResult { Status = McpOperationStatus.CapabilityUnsupported };
            }

            var skills = await server.ListAsync(cancellationToken).ConfigureAwait(false);

            return new McpSkillListResult
            {
                Status = McpOperationStatus.Ok,
                Skills = [.. skills.Select(Project)],
            };
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex, "Could not read the skill list from MCP server '{ServerName}'.", serverName);

            return new McpSkillListResult { Status = McpOperationStatus.ConnectionFailed };
        }
        finally
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static McpSkillSummary Project(McpSkillManifest skill)
        => new()
        {
            Name = skill.Name ?? string.Empty,
            Description = skill.Description ?? string.Empty,
            Uri = skill.Uri,
            ContentSha256 = McpRemoteSkill.HexDigest(skill.SkillFile?.Digest)?.ToLowerInvariant(),
        };
}
