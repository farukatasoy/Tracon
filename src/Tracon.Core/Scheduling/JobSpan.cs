using System.Diagnostics;

namespace Tracon;

/// <summary>
/// Writes what a job attempt's span says: who the attempt is when it starts, and how it ended.
/// </summary>
/// <remarks>
/// <para>
/// The worker opens the span itself (<see cref="TraconDiagnostics.JobActivityName"/>), in the body of the method that owns
/// the attempt: an <see cref="Activity"/> written to <see cref="Activity.Current"/> from an async helper does not flow back
/// to its caller, so a span a helper opened would be gone before the handler ran and the runs the handler starts would begin
/// their own trace. This class only reads and writes the span's tags, which belong to the object, not to the flow.
/// </para>
/// <para>
/// A span is a sink the host exports. It carries the exception's type and never its message: a handler's message is free
/// text, and the job's own error message is persisted from a fixed sentence for the same reason.
/// </para>
/// </remarks>
internal static class JobSpan
{
    /// <summary>The handler returned and the job is completed.</summary>
    internal const string Completed = "completed";

    /// <summary>The job failed for good.</summary>
    internal const string Failed = "failed";

    /// <summary>The attempt failed and the job went back to the queue for another one.</summary>
    internal const string Retry = "retry";

    /// <summary>The attempt reached its time limit.</summary>
    internal const string TimeLimit = "time_limit";

    /// <summary>The worker was stopping and the handler gave the attempt back: the value of the error type the handler threw.</summary>
    internal const string Interrupted = TraconErrorTypes.Interrupted;

    /// <summary>The job was cancelled.</summary>
    internal const string Cancelled = "cancelled";

    /// <summary>The job is another worker's now.</summary>
    internal const string LeaseLost = "lease_lost";

    /// <summary>The handler finished but the store did not take the outcome, so the job is left to its lease.</summary>
    internal const string Unwritten = "unwritten";

    /// <summary>The name of the event OpenTelemetry's conventions give an exception on a span.</summary>
    private const string ExceptionEventName = "exception";

    /// <summary>The attribute of that event that names the exception's type.</summary>
    private const string ExceptionTypeTag = "exception.type";

    /// <summary>Writes the tags that say which attempt of which job the span stands for.</summary>
    /// <param name="span">The attempt's span; <see langword="null"/> when nobody listens.</param>
    /// <param name="job">The leased job.</param>
    /// <param name="handlerKey">The key to publish: the job's own when a handler is registered for it, a constant when none is.</param>
    internal static void Describe(Activity? span, JobRecord job, string handlerKey)
    {
        if (span is not { IsAllDataRequested: true })
        {
            return;
        }

        span.SetTag(TraconDiagnostics.Tags.JobId, job.Id.ToString());
        span.SetTag(TraconDiagnostics.Tags.JobHandlerKey, handlerKey);
        span.SetTag(TraconDiagnostics.Tags.Lane, job.Lane);
        span.SetTag(TraconDiagnostics.Tags.TenantId, job.TenantId);
        span.SetTag(TraconDiagnostics.Tags.JobAttempt, job.Attempt);
    }

    /// <summary>Writes how the attempt ended. The first outcome written stands; a later one is ignored.</summary>
    /// <param name="span">The attempt's span; <see langword="null"/> when nobody listens.</param>
    /// <param name="outcome">One of the values this class names.</param>
    /// <param name="failure">What the handler threw, for an attempt that failed; only its type is written.</param>
    /// <param name="errorCode">The stable code of a failure decided without an exception, written as the span's status description.</param>
    internal static void End(Activity? span, string outcome, Exception? failure = null, string? errorCode = null)
    {
        if (span is not { IsAllDataRequested: true } || span.GetTagItem(TraconDiagnostics.Tags.JobOutcome) is not null)
        {
            return;
        }

        span.SetTag(TraconDiagnostics.Tags.JobOutcome, outcome);

        if (outcome is not (Failed or Retry or TimeLimit))
        {
            return;
        }

        var type = failure?.GetType().FullName;

        span.SetStatus(ActivityStatusCode.Error, errorCode ?? type);

        if (type is not null)
        {
            span.AddEvent(new ActivityEvent(ExceptionEventName, tags: new ActivityTagsCollection { { ExceptionTypeTag, type } }));
        }
    }

    /// <summary>Marks an attempt that ended without any outcome written, so its span never ends blank.</summary>
    /// <param name="span">The attempt's span; <see langword="null"/> when nobody listens.</param>
    internal static void Seal(Activity? span) => End(span, Unwritten);
}
