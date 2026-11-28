namespace Tracon;

/// <summary>
/// Works out how long a job waits before its next attempt when the attempt that failed asked for no delay of its own.
/// </summary>
/// <remarks>
/// The wait grows with the attempts already made and has no jitter: the same job fails the same way on every worker, and a
/// test can name the time. A delay a handler asks for (<see cref="JobRetryException.RetryAfter"/>) never reaches this class.
/// </remarks>
internal static class JobRetryBackoff
{
    /// <summary>
    /// Gets the wait after a failed attempt: <see cref="TraconSchedulingOptions.RetryDelay"/> doubled for each attempt
    /// before it, at most <see cref="TraconSchedulingOptions.MaxRetryDelay"/>.
    /// </summary>
    /// <param name="failedAttempt">The number of the attempt that failed, counted from one.</param>
    /// <param name="options">The worker's settings.</param>
    /// <returns>
    /// The wait; <see langword="null"/> when <see cref="TraconSchedulingOptions.RetryDelay"/> is not set, which leaves the
    /// job leasable at once.
    /// </returns>
    /// <remarks>
    /// The doubling stops at the ceiling, so a large attempt number does not overflow: the ceiling is the setting, and never
    /// more than the longest delay a store takes (<see cref="LeaseTimeRange.Maximum"/>).
    /// </remarks>
    public static TimeSpan? DelayAfter(int failedAttempt, TraconSchedulingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // The validator refuses a value of zero or less at startup; a value that got here anyway is no wait.
        if (options.RetryDelay is not { } baseDelay || baseDelay <= TimeSpan.Zero)
        {
            return null;
        }

        var ceiling = options.MaxRetryDelay is { } configured && configured > TimeSpan.Zero && configured < LeaseTimeRange.Maximum
            ? configured
            : LeaseTimeRange.Maximum;

        var delay = baseDelay < ceiling ? baseDelay : ceiling;

        for (var attempt = 1; attempt < failedAttempt && delay < ceiling; attempt++)
        {
            // Halving the ceiling first keeps the doubling from overflowing the tick count.
            delay = delay.Ticks > ceiling.Ticks / 2 ? ceiling : TimeSpan.FromTicks(delay.Ticks * 2);
        }

        return delay;
    }
}
