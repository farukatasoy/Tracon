namespace Tracon;

/// <summary>
/// What a worker asks of <see cref="IJobStore.LeaseAsync"/>: who it is, how long the lease
/// lasts, which lanes it serves and, optionally, a per-tenant ceiling.
/// </summary>
/// <remarks>
/// A record, so a new option is a new property with a default and not a new parameter on
/// the interface method that every <see cref="IJobStore"/> implementation overrides.
/// </remarks>
public sealed record JobLeaseRequest
{
    /// <summary>Gets the leasing worker's identifier.</summary>
    /// <remarks>
    /// The caller chooses the name. Two names are two workers when they differ in any character, letter case included
    /// (<c>Worker-A</c> and <c>worker-a</c>): a write that needs the lease changes the job only for the exact name the
    /// lease was given to, on every store. A SQL Server database ignores trailing blanks in any comparison, so
    /// <c>worker</c> and <c>worker </c> are one worker there and two elsewhere; give each worker a name that neither starts
    /// nor ends with a blank.
    /// </remarks>
    public required string Owner { get; init; }

    /// <summary>Gets the lease's validity duration.</summary>
    /// <remarks>
    /// From one millisecond to <c>2147483647000</c> milliseconds (a little over 68 years); <see cref="IJobStore.LeaseAsync"/>
    /// refuses any other value with <see cref="ArgumentOutOfRangeException"/>.
    /// </remarks>
    public required TimeSpan LeaseDuration { get; init; }

    /// <summary>
    /// Gets the lanes the lease is restricted to (see <see cref="JobLanes"/>).
    /// <see langword="null"/> or empty applies no filter: a job from any lane may be leased.
    /// </summary>
    public IReadOnlyList<string>? Lanes { get; init; }

    /// <summary>
    /// Gets the per-tenant ceilings, or <see langword="null"/> or an empty list (the default) for none: the oldest ready
    /// job is leased whichever tenant it belongs to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each ceiling is counted on its own: a tenant at the ceiling of one set of handler keys is skipped for those keys and
    /// only for them, and it is still served for every other key. Two ceilings answer two separate questions (workflow
    /// runs and media jobs, say), which is why they do not share one number.
    /// </para>
    /// <para>
    /// <strong>The key sets must not overlap.</strong> A job belongs to at most one ceiling, so a handler key that two
    /// ceilings name has no single number to be held to; <see cref="IJobStore.LeaseAsync"/> refuses such a request with
    /// <see cref="ArgumentException"/>, as it refuses a ceiling with no key or with room for no job.
    /// </para>
    /// </remarks>
    public IReadOnlyList<JobTenantCap>? TenantCaps { get; init; }
}

/// <summary>
/// A ceiling on how many jobs of a set of handler keys one tenant may hold leased at the
/// same time.
/// </summary>
/// <remarks>
/// <para>
/// A lease request carries a list of ceilings (<see cref="JobLeaseRequest.TenantCaps"/>) whose key sets do not overlap;
/// each is counted separately from the others.
/// </para>
/// <para>
/// The store counts the tenant's jobs whose handler key is in <see cref="HandlerKeys"/> and
/// whose lease is alive (<see cref="JobStatus.Leased"/> or <see cref="JobStatus.Running"/>
/// with a lease that has not expired), across every worker that shares the store. A tenant
/// at the ceiling has its jobs of those keys skipped, and the oldest job that is still
/// eligible is leased instead. A job of another handler key, or of another tenant, is never
/// affected.
/// </para>
/// <para>
/// <strong>The ceiling is soft.</strong> Two workers that lease at the same moment can both
/// read a count below the ceiling, so the tenant can exceed it by up to the number of
/// workers leasing at once. It is a fairness limit that keeps one tenant from holding the
/// whole queue, not a quota.
/// </para>
/// </remarks>
public sealed record JobTenantCap
{
    /// <summary>
    /// Gets the handler keys the ceiling applies to (see <see cref="JobHandlerKeys"/>). Not empty, and no key is blank.
    /// A key written twice counts once, whatever the letter case of the repeat; the same key in two ceilings of one request,
    /// in any letter case, is refused.
    /// </summary>
    public required IReadOnlyList<string> HandlerKeys { get; init; }

    /// <summary>Gets the most jobs of <see cref="HandlerKeys"/> one tenant may hold leased. At least one.</summary>
    public required int MaxLeasedPerTenant { get; init; }
}
