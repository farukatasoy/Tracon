using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A job that an HTTP trigger queues carries no attempt limit of its own, and the consumer's handler still reads the limit the
/// worker applies from <see cref="JobContext.MaxAttempts"/>.
/// </summary>
/// <remarks>
/// The worker in the unit tests is built by hand. Here the host builds it, the endpoint writes the job and the handler is
/// resolved from the container, so the number a handler reads is the one a deployment would give it.
/// </remarks>
public sealed class JobContextLimitEndpointTests
{
    private const string HandlerKey = "contoso.limit-probe";

    [Fact]
    public async Task A_job_triggered_over_HTTP_reaches_the_handler_with_the_limit_of_the_setting()
    {
        var probe = new LimitProbe();

        // The host's clock is the test's own: its timers, the worker's poll among them, fire when the test advances it.
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero));
        var poll = TimeSpan.FromSeconds(1);

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.AddJobHandler<LimitProbeHandler>(HandlerKey);
                builder.UseScheduling(options =>
                {
                    options.PollInterval = poll;
                    options.MaxAttempts = 5;
                    options.HttpSchedulableHandlerKeys.Add(HandlerKey);
                });
            },
            configureServices: services =>
            {
                services.AddSingleton(probe);
                services.AddSingleton<TimeProvider>(clock);
            });

        using var saved = await host.Client.PutAsync(
            new Uri("/tracon/api/schedules/limit-probe", UriKind.Relative),
            JsonContent.Create(new { handlerKey = HandlerKey, targetName = "report", enabled = true }));

        saved.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var triggered = await host.Client.PostAsJsonAsync(new Uri("/tracon/api/schedules/limit-probe/trigger", UriKind.Relative), new { });

        triggered.StatusCode.ShouldBe(HttpStatusCode.OK);

        // One poll at a time until the worker has leased the job and run its handler.
        await WaitUntil.TrueAsync(
            () =>
            {
                clock.Advance(poll);

                return !probe.Seen.IsEmpty;
            },
            "the handler to run the triggered job");

        var seen = probe.Seen.Single();

        seen.JobLimit.ShouldBeNull("a triggered job carries no limit of its own");
        seen.ContextLimit.ShouldBe(5);
    }

    private sealed record Call(int? JobLimit, int ContextLimit);

    private sealed class LimitProbe
    {
        public ConcurrentQueue<Call> Seen { get; } = new();
    }

    private sealed class LimitProbeHandler(LimitProbe probe) : IJobHandler
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            probe.Seen.Enqueue(new Call(context.Job.MaxAttempts, context.MaxAttempts));

            return ValueTask.CompletedTask;
        }
    }
}
