using System.Text.Json;

namespace Tracon;

/// <summary>
/// The schedule record defining when and how a job runs.
/// </summary>
/// <remarks>
/// If <c>Cron</c> is left empty, the schedule is triggered only
/// manually (<c>POST .../trigger</c>); no automatic next-run time is computed.
/// </remarks>
public sealed record JobSchedule
{
    /// <summary>The schedule identifier.</summary>
    public Guid Id { get; init; }

    /// <summary>The tenant the schedule belongs to.</summary>
    public required string TenantId { get; init; }

    /// <summary>The schedule name, unique within the tenant.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The key of the <see cref="IJobHandler"/> the jobs this schedule
    /// produces are dispatched to. See <see cref="JobHandlerKeys"/>.
    /// </summary>
    public required string HandlerKey { get; init; }

    /// <summary>
    /// The lane the jobs this schedule produces run in. See
    /// <see cref="JobLanes"/>. Both a cron-dispatched run and a manual
    /// <c>POST .../trigger</c> inherit this value.
    /// </summary>
    public string Lane { get; init; } = JobLanes.Default;

    /// <summary>The agent or workflow name to run.</summary>
    public required string TargetName { get; init; }

    /// <summary>
    /// The five-field cron expression (<c>minute hour day-of-month month
    /// day-of-week</c>). If <see langword="null"/>, the schedule is triggered only manually.
    /// </summary>
    /// <remarks>
    /// <see cref="CronExpression"/> says which syntax is supported and computes the times the expression matches.
    /// </remarks>
    public string? Cron { get; init; }

    /// <summary>The time zone the <c>Cron</c> expression is interpreted in.</summary>
    public string TimeZone { get; init; } = "UTC";

    /// <summary>The input set or parameters. Interpreted by the job's handler.</summary>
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

    /// <summary>Whether the schedule is enabled. If disabled, it is not triggered automatically.</summary>
    /// <remarks>A record that does not say is off, as the save request is: a schedule starts work, so a record that should run says so.</remarks>
    public bool Enabled { get; init; }

    /// <summary>The next automatic run time (UTC). <see langword="null"/> if there is no cron.</summary>
    /// <remarks>
    /// The worker picks a due schedule by this value and computes every later
    /// one itself. A schedule written straight to <see cref="IJobScheduleStore"/>
    /// with a cron expression must therefore carry its first run time here: saved
    /// with <see langword="null"/>, it never runs. A time at or before now runs it on
    /// the worker's next pass. The scheduling API sets it for you.
    /// </remarks>
    /// <example>
    /// <code>
    /// var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
    /// var now = TimeProvider.System.GetUtcNow();
    /// var cron = "30 0,6,12,18 * * *";
    ///
    /// // Pass this record to IJobScheduleStore.SaveAsync.
    /// var schedule = new JobSchedule
    /// {
    ///     TenantId = "default",
    ///     Name = "nightly-report",
    ///     HandlerKey = "contoso.nightly-report",
    ///     TargetName = "reports",
    ///     Cron = cron,
    ///     TimeZone = zone.Id,
    ///     Enabled = true,
    ///     NextRunAt = CronExpression.Parse(cron).GetNextOccurrence(now, zone),
    ///     CreatedAt = now,
    ///     UpdatedAt = now,
    /// };
    /// </code>
    /// </example>
    public DateTimeOffset? NextRunAt { get; init; }

    /// <summary>The last run time (UTC). <see langword="null"/> if it never ran.</summary>
    public DateTimeOffset? LastRunAt { get; init; }

    /// <summary>The audit actor that created the schedule.</summary>
    /// <remarks>
    /// The actor an audit entry names (a claim of the caller), not the user its runs are attributed to: that is
    /// <see cref="UserId"/>, and the two can differ in the same host.
    /// </remarks>
    public string? CreatedBy { get; init; }

    /// <summary>
    /// The user the runs this schedule starts are attributed to, or <see langword="null"/> for none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The scheduling API writes the <see cref="IRunAttributionContext"/> user of the caller that last SAVED the schedule,
    /// on every save: an edit, and a save that only pauses it, makes the editor the user its runs belong to. Host code that
    /// writes a schedule straight to <see cref="IJobScheduleStore"/> sets it here.
    /// </para>
    /// <para>
    /// It is never read from <see cref="Payload"/>. Each time the schedule fires, this value is written into the job over
    /// any <c>userId</c> the payload names; the labels the payload names are kept. The runs are recorded, charged against
    /// the quota and authorized as this user. A trigger by hand runs as the caller of the trigger instead.
    /// </para>
    /// <para>
    /// An opaque string, like <see cref="IRunAttributionContext.UserId"/>, of at most 200 characters.
    /// </para>
    /// </remarks>
    public string? UserId { get; init; }

    /// <summary>The creation time (UTC).</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The last-updated time (UTC).</summary>
    public required DateTimeOffset UpdatedAt { get; init; }
}
