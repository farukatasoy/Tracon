using System.Text.Json;

namespace Tracon;

/// <summary>The summary of a queued job. The header of its items (<see cref="JobItemRecord"/>).</summary>
public sealed record JobRecord
{
    /// <summary>The job identifier.</summary>
    public required Guid Id { get; init; }

    /// <summary>The tenant the job belongs to.</summary>
    public required string TenantId { get; init; }

    /// <summary>
    /// The identifier of the schedule that produced this job.
    /// <see langword="null"/> for manually created (one-off) jobs.
    /// </summary>
    public Guid? ScheduleId { get; init; }

    /// <summary>
    /// The key of the <see cref="IJobHandler"/> that executes this job. See
    /// <see cref="JobHandlerKeys"/>.
    /// </summary>
    /// <remarks>
    /// Both the job's classification and its dispatch identity; there is no
    /// second field. The worker matches it against the registered keys
    /// ordinally, so a job whose key nobody registered fails with
    /// <see cref="JobErrorCodes.UnknownHandlerKey"/> instead of running the
    /// wrong handler.
    /// </remarks>
    public required string HandlerKey { get; init; }

    /// <summary>
    /// The lane this job runs in. See <see cref="JobLanes"/>. A worker only
    /// leases jobs from the lanes it subscribes to
    /// (<c>TraconSchedulingOptions.Lanes</c>).
    /// </summary>
    public string Lane { get; init; } = JobLanes.Default;

    /// <summary>The agent or workflow name to run.</summary>
    public required string TargetName { get; init; }

    /// <summary>The job's current status.</summary>
    public required JobStatus Status { get; init; }

    /// <summary>The input set or parameters.</summary>
    /// <remarks>
    /// An unset payload is stored as the empty JSON array, never as
    /// <see cref="JsonValueKind.Undefined"/> or JSON <c>null</c>: an undefined
    /// value cannot be written as JSON, and SQL Server rejects a <c>null</c>
    /// literal in a JSON column. Every reader treats the empty array as "no payload".
    /// </remarks>
    public JsonElement Payload
    {
        get;
        init => field = FreeFormJson.OrEmpty(value);
    } = FreeFormJson.Empty;

    /// <summary>The total number of items.</summary>
    public int TotalItems { get; init; }

    /// <summary>The number of items that completed successfully.</summary>
    public int DoneItems { get; init; }

    /// <summary>The number of items that failed.</summary>
    public int FailedItems { get; init; }

    /// <summary>
    /// The number of lease attempts. Increments each time a worker leases the job, and goes down by one only when a
    /// stopping host's handler gives its attempt back (<c>ReleaseInterruptedAsync</c>).
    /// </summary>
    public int Attempt { get; init; }

    /// <summary>
    /// The maximum number of attempts specific to this job. If
    /// <see langword="null"/>, <c>TraconSchedulingOptions.MaxAttempts</c> applies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Webhook delivery uses a ladder different from the global
    /// setting; this field prevents a single global number from being forced
    /// onto every kind of job.
    /// </para>
    /// <para>
    /// A handler reads the limit that applies from <see cref="JobContext.MaxAttempts"/>, which is this value or the
    /// setting's, whichever the worker used.
    /// </para>
    /// </remarks>
    public int? MaxAttempts { get; init; }

    /// <summary>
    /// The longest time one attempt of this job may run. If <see langword="null"/>,
    /// <c>TraconSchedulingOptions.MaxDurationByHandlerKey</c> applies to the job's
    /// handler key, and a key the map does not list has no limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When the time is up, the worker cancels the token it gave the handler. A
    /// handler that stops then fails the attempt with
    /// <see cref="JobErrorCodes.MaxDurationExceeded"/>; the job is leased again while
    /// attempts are left, and the next attempt gets the full time again. A handler
    /// that ignores its token is waited for, and keeps its worker slot until it
    /// returns. One that returns normally after the time is up completes the job.
    /// </para>
    /// <para>
    /// Kept in the store beside <see cref="MaxAttempts"/>. A store that does not keep
    /// it loses it: the job then runs under the map's value, or without a limit. A
    /// stored value a timer cannot arm (outside 1 ms to about 49.7 days) is logged and
    /// skipped the same way.
    /// </para>
    /// </remarks>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>The identifier of the worker currently leasing the job. <see langword="null"/> if not leased.</summary>
    public string? LeaseOwner { get; init; }

    /// <summary>The time the current lease expires (UTC). The job may be re-leased once it expires.</summary>
    /// <remarks>
    /// A lease is a span of time. PostgreSQL and SQL Server write the end from the database server's clock; the in-memory
    /// store and SQLite write it from a reading of the application's clock that a step of the wall clock does not move, so
    /// the value is the wall clock's reading when the store was first used plus the time that has passed since, which can
    /// differ from the wall clock after the wall clock has been stepped.
    /// </remarks>
    public DateTimeOffset? LeaseUntil { get; init; }

    /// <summary>The earliest time the job is eligible to run (UTC).</summary>
    /// <remarks>
    /// The time is written with the clock of the node that queues the job, and is not rewritten. PostgreSQL and SQL Server
    /// decide whether the job is ready by the database server's clock, so a job queued by a node whose clock is ahead of
    /// the database's becomes ready that much later, and one queued by a node whose clock is behind becomes ready at once.
    /// The in-memory store and SQLite decide with the clock they were given.
    /// </remarks>
    public required DateTimeOffset ScheduledFor { get; init; }

    /// <summary>The time the first lease happened (UTC).</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>The completion time (UTC). <see langword="null"/> while the job is in progress.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>The failure message. Populated only for <see cref="JobStatus.Failed"/>.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>The creation time (UTC).</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}
