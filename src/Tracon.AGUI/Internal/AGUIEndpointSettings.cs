using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The settings of one mapped AG-UI endpoint, copied from <see cref="TraconAGUIOptions"/> when it was mapped: a change made
/// to the options afterwards does not reach the running endpoint.
/// </summary>
internal sealed class AGUIEndpointSettings
{
    private AGUIEndpointSettings()
    {
    }

    /// <summary>Gets <see cref="TraconAGUIOptions.AcceptForwardedParameters"/>.</summary>
    public bool AcceptForwardedParameters { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.ResolveParameters"/>.</summary>
    public Func<AGUIParameterRequest, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>?>>? ResolveParameters { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.ResolveGreeting"/>.</summary>
    public Func<AGUIParameterRequest, CancellationToken, ValueTask<string?>>? ResolveGreeting { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.ResolveRunError"/>.</summary>
    public Func<AGUIRunErrorContext, CancellationToken, ValueTask<AGUIRunError?>>? ResolveRunError { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.AcceptState"/>.</summary>
    public bool AcceptState { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.MaxStateBytes"/>.</summary>
    public int MaxStateBytes { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.MaxContextBytes"/>.</summary>
    public int MaxContextBytes { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.StateSnapshotTools"/>.</summary>
    public IReadOnlySet<string> StateSnapshotTools { get; private init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Gets <see cref="TraconAGUIOptions.StateDeltaTools"/>.</summary>
    public IReadOnlySet<string> StateDeltaTools { get; private init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Gets <see cref="TraconAGUIOptions.SendMessagesSnapshot"/>.</summary>
    public bool SendMessagesSnapshot { get; private init; }

    /// <summary>Gets <see cref="TraconAGUIOptions.MaxSnapshotMessages"/>.</summary>
    public int MaxSnapshotMessages { get; private init; }

    /// <summary>Copies and checks the options.</summary>
    /// <param name="options">The options the host configured.</param>
    /// <param name="services">
    /// The application's services; the tool registry is read only when a state tool is named, to tell a client-side tool apart.
    /// </param>
    /// <returns>The settings.</returns>
    /// <exception cref="InvalidOperationException">A limit is out of range or a state tool cannot be one.</exception>
    public static AGUIEndpointSettings Create(TraconAGUIOptions options, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);

        if (options.MaxStateBytes < 1)
        {
            throw new InvalidOperationException($"{nameof(TraconAGUIOptions.MaxStateBytes)} must be at least 1.");
        }

        if (options.MaxContextBytes < 1)
        {
            throw new InvalidOperationException($"{nameof(TraconAGUIOptions.MaxContextBytes)} must be at least 1.");
        }

        if (options.MaxSnapshotMessages is < 1 or > 1000)
        {
            throw new InvalidOperationException($"{nameof(TraconAGUIOptions.MaxSnapshotMessages)} must be between 1 and 1000.");
        }

        var snapshotTools = new HashSet<string>(options.StateSnapshotTools, StringComparer.Ordinal);
        var deltaTools = new HashSet<string>(options.StateDeltaTools, StringComparer.Ordinal);

        if (snapshotTools.Concat(deltaTools).Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("A state tool name cannot be empty.");
        }

        if (snapshotTools.Overlaps(deltaTools))
        {
            throw new InvalidOperationException(
                $"A tool cannot be in both {nameof(TraconAGUIOptions.StateSnapshotTools)} and {nameof(TraconAGUIOptions.StateDeltaTools)}: " +
                $"{string.Join(", ", snapshotTools.Intersect(deltaTools, StringComparer.Ordinal).Order(StringComparer.Ordinal))}.");
        }

        var stateTools = snapshotTools.Concat(deltaTools).ToList();

        if (stateTools.Count > 0)
        {
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.AGUI");
            var registered = services.GetRequiredService<IToolRegistry>().List()
                .ToDictionary(static tool => tool.Name, static tool => tool.RunsOnClient, StringComparer.Ordinal);

            foreach (var name in stateTools)
            {
                if (!registered.TryGetValue(name, out var runsOnClient))
                {
                    logger.LogWarning("The AG-UI state tool '{ToolName}' is not registered in code; it sends no state event.", name);
                }
                else if (runsOnClient)
                {
                    throw new InvalidOperationException(
                        $"'{name}' is a client-side tool: its result comes from the front end, so it cannot update the front end's state.");
                }
            }
        }

        return new AGUIEndpointSettings
        {
            AcceptForwardedParameters = options.AcceptForwardedParameters,
            ResolveParameters = options.ResolveParameters,
            ResolveGreeting = options.ResolveGreeting,
            ResolveRunError = options.ResolveRunError,
            AcceptState = options.AcceptState,
            MaxStateBytes = options.MaxStateBytes,
            MaxContextBytes = options.MaxContextBytes,
            StateSnapshotTools = snapshotTools,
            StateDeltaTools = deltaTools,
            SendMessagesSnapshot = options.SendMessagesSnapshot,
            MaxSnapshotMessages = options.MaxSnapshotMessages,
        };
    }
}
