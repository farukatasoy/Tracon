using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Wraps every agent resolved from the catalog so Microsoft Agent Framework's <see cref="OpenTelemetryAgent"/> writes its
/// telemetry.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Order"/> is 10. It is outside <see cref="RunRecordingAgentDecorator"/>
/// at 0 and inside tool approval at 20. The generated <c>invoke_agent</c> span is
/// therefore a child of <c>tracon.run</c>, and the waterfall view shows the right hierarchy.
/// </para>
/// <para>
/// The catalog decorates the agent again on every resolve, which is every run. The telemetry agent is therefore not built
/// here: building one makes a meter that lives as long as the process, and a run is not a reason to make a meter.
/// <see cref="TelemetryLanePool"/> lends the lanes, and <see cref="PooledOpenTelemetryAgent"/> takes one for the length of
/// each call.
/// </para>
/// <para>
/// The lanes pass <c>autoWireChatClient: false</c>. The model-call pipeline already has a telemetry ring that writes
/// the <c>chat</c> span of every model call: <c>ModelProviderRegistry</c> puts it there, through
/// <c>ChatTelemetryLanes.Wrap</c>, as the innermost ring of the pipeline. No provider package builds one. Automatic
/// wiring would wrap the same client twice and produce a second <c>chat</c> span for each model call.
/// </para>
/// <para>
/// The span this agent writes is the framework's, and it is made from the telemetry client of a model call: it starts as
/// <c>chat {model}</c> with no tag, and the framework renames it (<see cref="System.Diagnostics.Activity.DisplayName"/>) to
/// <c>invoke_agent {name}</c> and writes the <c>gen_ai.operation.name</c> and <c>gen_ai.agent.*</c> tags while the call
/// runs. <see cref="System.Diagnostics.Activity.OperationName"/> cannot change, so a reader that takes the name from it, or
/// copies a span when it starts, sees a second <c>chat</c> span and no agent span. A reader that takes the name and the tags
/// when the span stops (an OpenTelemetry exporter does) sees the agent span.
/// </para>
/// </remarks>
internal sealed class OpenTelemetryAgentDecorator : IAgentDecorator, IDisposable
{
    private readonly IOptions<TraconOptions> _options;
    private readonly ILogger<OpenTelemetryAgentDecorator>? _logger;
    private TelemetryLanePool? _pool;

    /// <summary>Initializes a new telemetry decorator.</summary>
    /// <param name="options">The Tracon options.</param>
    /// <param name="logger">Where a telemetry lane that could not be built is reported.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public OpenTelemetryAgentDecorator(IOptions<TraconOptions> options, ILogger<OpenTelemetryAgentDecorator>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public int Order => 10;

    /// <summary>Gets the number of telemetry lanes the decorator holds, which is zero before the first decorated call and after the decorator is disposed.</summary>
    internal int LaneCount => Volatile.Read(ref _pool)?.LaneCount ?? 0;

    /// <summary>Gets the number of identities that carry a model or an endpoint and were given lanes of their own, which is zero before the first decorated call.</summary>
    internal int AdmittedIdentities => Volatile.Read(ref _pool)?.AdmittedIdentities ?? 0;

    /// <inheritdoc />
    public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(agent);

        var settings = _options.Value.Observability;

        if (!settings.Enabled)
        {
            return agent;
        }

        var pool = Volatile.Read(ref _pool) ?? CreatePool(settings.RecordSensitiveData, settings.MaxTelemetryLaneCardinality);

        return new PooledOpenTelemetryAgent(agent, pool);
    }

    /// <inheritdoc />
    public void Dispose() => _pool?.Dispose();

    private TelemetryLanePool CreatePool(bool recordSensitiveData, int maxIdentities)
    {
        var created = new TelemetryLanePool(
            TraconDiagnostics.ActivitySourceName,
            recordSensitiveData,
            _logger,
            maxIdentities: maxIdentities);
        var existing = Interlocked.CompareExchange(ref _pool, created, null);

        if (existing is null)
        {
            return created;
        }

        // A pool makes no meter until a lane is lent, so the loser of the race has nothing to give back.
        created.Dispose();

        return existing;
    }
}
