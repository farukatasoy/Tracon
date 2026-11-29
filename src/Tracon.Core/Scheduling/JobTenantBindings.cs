namespace Tracon;

/// <summary>
/// What the job worker needs to know about tenants, in one place: the ceilings a tenant may hold in the queue and the
/// scope the host opens for a tenant's job.
/// </summary>
/// <remarks>
/// The worker's constructor is already wide, and both parts are optional registrations the container answers with
/// <see langword="null"/> when nobody made one. Taking them together keeps the constructor from growing a parameter for
/// each tenant concern.
/// </remarks>
/// <param name="CapSource">Names the per-tenant ceilings; <see langword="null"/> leases in plain age order.</param>
/// <param name="HostScope">Opens the host's own tenant scope around a job; <see langword="null"/> opens none.</param>
internal sealed record JobTenantBindings(IJobTenantCapSource? CapSource, IHostTenantScope? HostScope)
{
    /// <summary>
    /// Builds the bindings, joining the ceilings of the workflow engine's source and the ones in the scheduling settings.
    /// </summary>
    /// <param name="capSource">The source another package registered (the workflow engine's); <see langword="null"/> when none is.</param>
    /// <param name="hostScope">The host's tenant scope; <see langword="null"/> when the host registered none.</param>
    /// <param name="options">The scheduling settings, which may name ceilings of their own.</param>
    /// <returns>The bindings the worker is built with.</returns>
    /// <exception cref="InvalidOperationException">
    /// A handler key is named by two ceilings: by an entry of the settings and by the workflow engine's ceiling, or by two
    /// entries of the settings.
    /// </exception>
    /// <remarks>
    /// <para>
    /// A lease request carries a list of ceilings, each over a set of handler keys, and a job belongs to at most one of
    /// them. The workflow engine's ceiling and the ones in the settings are joined into that list here. Two that name
    /// the same key have no single number to hold the job to, so a host that does it is told at startup and not left
    /// with one of them silently dropped.
    /// </para>
    /// <para>
    /// The settings' ceilings are NOT a registered <see cref="IJobTenantCapSource"/>. A container keeps the first
    /// registration of a service, and the core's registrations run before the workflow package's: a core source in the
    /// container would hide the engine's.
    /// </para>
    /// </remarks>
    public static JobTenantBindings Create(IJobTenantCapSource? capSource, IHostTenantScope? hostScope, TraconSchedulingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.TenantCaps.Count == 0)
        {
            return new JobTenantBindings(capSource, hostScope);
        }

        var fromSettings = new List<JobTenantCap>(options.TenantCaps.Count);

        foreach (var cap in options.TenantCaps)
        {
            fromSettings.Add(cap with { HandlerKeys = [.. cap.HandlerKeys] });
        }

        var engine = capSource?.Current ?? [];

        // The engine's ceilings come first: the settings' entries are named by their position in the list the host wrote.
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cap in engine)
        {
            foreach (var handlerKey in cap.HandlerKeys)
            {
                owners.TryAdd(handlerKey, "the workflow engine's ceiling (Tracon:Workflows:MaxConcurrentRunsPerTenant)");
            }
        }

        for (var index = 0; index < fromSettings.Count; index++)
        {
            var entry = $"{nameof(TraconSchedulingOptions)}.{nameof(TraconSchedulingOptions.TenantCaps)}[{index}] " +
                $"(Tracon:Scheduling:{nameof(TraconSchedulingOptions.TenantCaps)}:{index})";

            foreach (var handlerKey in fromSettings[index].HandlerKeys)
            {
                if (owners.TryGetValue(handlerKey, out var other) && !string.Equals(other, entry, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The per-tenant lease ceiling of the handler key '{handlerKey}' is set twice: by {other} and by {entry}. " +
                        "A job belongs to at most one ceiling, so the key sets must not overlap. Name the key in one of them.");
                }

                owners[handlerKey] = entry;
            }
        }

        return new JobTenantBindings(new JoinedTenantCapSource([.. engine, .. fromSettings]), hostScope);
    }

    /// <summary>The ceilings of the engine and of the settings, joined once when the host starts.</summary>
    private sealed class JoinedTenantCapSource(IReadOnlyList<JobTenantCap> caps) : IJobTenantCapSource
    {
        /// <inheritdoc />
        public IReadOnlyList<JobTenantCap> Current => caps;
    }
}
