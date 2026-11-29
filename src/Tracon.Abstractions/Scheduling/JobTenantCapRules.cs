namespace Tracon;

/// <summary>
/// The rules every <see cref="IJobStore"/> applies to the ceilings of a lease request, in one place so the four stores
/// refuse the same requests with the same words.
/// </summary>
/// <remarks>
/// Compiled into the in-memory store (<c>Tracon.Core</c>) and, through the shared SQL sources, into the three SQL providers.
/// </remarks>
internal static class JobTenantCapRules
{
    /// <summary>One handler key with the ceiling it belongs to, as the SQL statements read it.</summary>
    /// <param name="HandlerKey">The handler key.</param>
    /// <param name="Group">The position of the ceiling in the request; every key of one ceiling carries the same value.</param>
    /// <param name="Max">The most live leases one tenant may hold on the keys of the ceiling.</param>
    internal readonly record struct KeyCeiling(string HandlerKey, int Group, int Max);

    /// <summary>
    /// Checks the ceilings of a lease request and flattens them into one row for each handler key.
    /// </summary>
    /// <param name="caps">The request's ceilings; <see langword="null"/> or empty for none.</param>
    /// <param name="parameterName">The parameter the exception names.</param>
    /// <returns>The keys with their ceilings; empty when the request has no ceiling.</returns>
    /// <exception cref="ArgumentException">
    /// A ceiling is <see langword="null"/>, names no handler key, names a blank one, allows fewer than one leased job per
    /// tenant, or shares a handler key with another ceiling.
    /// </exception>
    /// <remarks>
    /// <para>
    /// A job belongs to at most one ceiling. The key sets are compared without regard to letter case: a SQL database
    /// compares keys by its collation, which may ignore case, so two spellings of one key in two ceilings would be
    /// disjoint in memory and the same key in the database. A valid handler key is lower case
    /// (<see cref="JobHandlerKeys.IsValidKey"/>), so no valid key is affected.
    /// </para>
    /// <para>
    /// A key a ceiling names twice is kept once, in the first spelling and whatever the letter case of the repeat: the SQL
    /// statements join the held jobs to this list, a case-insensitive database finds a job under both spellings, and a
    /// repeated key would count each held job twice (and give its table two rows of one key).
    /// </para>
    /// </remarks>
    public static IReadOnlyList<KeyCeiling> Flatten(IReadOnlyList<JobTenantCap>? caps, string parameterName)
    {
        if (caps is null or { Count: 0 })
        {
            return [];
        }

        var owners = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<KeyCeiling>();

        for (var group = 0; group < caps.Count; group++)
        {
            var cap = caps[group] ?? throw new ArgumentException(
                $"The tenant cap at position {group} is null.",
                parameterName);

            if (cap.HandlerKeys is not { Count: > 0 } || cap.MaxLeasedPerTenant < 1)
            {
                throw new ArgumentException(
                    "A tenant cap names at least one handler key and allows at least one leased job per tenant.",
                    parameterName);
            }

            foreach (var handlerKey in cap.HandlerKeys)
            {
                if (string.IsNullOrWhiteSpace(handlerKey))
                {
                    throw new ArgumentException("A tenant cap names a handler key that is empty.", parameterName);
                }

                if (owners.TryGetValue(handlerKey, out var owner))
                {
                    if (owner != group)
                    {
                        throw new ArgumentException(
                            $"The handler key '{handlerKey}' is named by the tenant caps at position {owner} and {group}. " +
                            "A job belongs to at most one tenant cap, so the key sets must not overlap.",
                            parameterName);
                    }

                    continue;
                }

                owners.Add(handlerKey, group);
                rows.Add(new KeyCeiling(handlerKey, group, cap.MaxLeasedPerTenant));
            }
        }

        return rows;
    }
}
