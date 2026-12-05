using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// A write that answers with a value is tried again like any outcome write, and the answer is the one of the try that
/// succeeded: an eval run close that failed on the wire and then found the run closed answers <see langword="false"/>.
/// </summary>
public sealed class JobOutcomeWriteRetryTests
{
    [Fact]
    public async Task The_answer_is_the_one_of_the_try_that_succeeded()
    {
        var clock = new ManualClock();
        var retry = new JobOutcomeWriteRetry(Guid.NewGuid(), options: null, clock, logger: null);
        var tries = 0;

        var write = retry.RunAsync(
            () =>
            {
                tries++;

                return tries == 1
                    ? throw new TimeoutException("the store did not answer")
                    : new ValueTask<bool>(false);
            },
            "record eval run 1's outcome",
            CancellationToken.None).AsTask();

        await WaitUntil.TrueAsync(() => clock.RunningTimers > 0, "the pause before the second try");
        clock.Advance(JobOutcomeWriteRetry.FirstDelay);

        (await write).ShouldBeFalse();
        tries.ShouldBe(2);
    }

    [Fact]
    public async Task A_write_that_keeps_failing_past_the_window_throws_its_last_error()
    {
        var clock = new ManualClock();
        var retry = new JobOutcomeWriteRetry(Guid.NewGuid(), new TraconSchedulingOptions { LeaseDuration = TimeSpan.FromMilliseconds(600) }, clock, logger: null);
        var tries = 0;

        var write = retry.RunAsync<bool>(
            () => throw new TimeoutException($"try {++tries}"),
            "record eval run 1's outcome",
            CancellationToken.None).AsTask();

        // The window is a third of the lease: 200 ms, the first pause.
        await WaitUntil.TrueAsync(() => clock.RunningTimers > 0, "the pause before the second try");
        clock.Advance(JobOutcomeWriteRetry.FirstDelay);

        var thrown = await Should.ThrowAsync<TimeoutException>(write);

        thrown.Message.ShouldBe("try 2");
    }
}
