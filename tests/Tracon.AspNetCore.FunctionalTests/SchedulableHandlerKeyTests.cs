using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Which handler keys the HTTP schedule endpoint accepts.
/// </summary>
/// <remarks>
/// 🚨 A SECURITY boundary, not a validation nicety. A handler key is a dispatch
/// identity, so an unrestricted endpoint would turn every registered handler —
/// including the internal ones a consumer registered for its own background
/// work — into an externally callable surface. These tests exist so that
/// weakening <c>IsSchedulableOverHttp</c> to <c>return true</c> cannot stay
/// green.
/// </remarks>
public sealed class SchedulableHandlerKeyTests
{
    private static readonly Uri HandlerKeys = new("/tracon/api/schedules/handler-keys", UriKind.Relative);
    private static readonly Uri Schedule = new("/tracon/api/schedules/probe", UriKind.Relative);

    [Fact]
    public async Task An_unlisted_key_is_rejected_and_no_schedule_is_created()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>
                builder.AddJobHandler<ProbeHandler>("contoso.probe"));

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request("contoso.probe"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .ShouldContain(nameof(TraconSchedulingOptions.HttpSchedulableHandlerKeys));

        using var read = await host.Client.GetAsync(Schedule);
        read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_built_in_key_is_accepted_by_default()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request(JobHandlerKeys.AgentBatch));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TraconTestHost.ReadJsonAsync(response)).GetProperty("handlerKey").GetString()
            .ShouldBe(JobHandlerKeys.AgentBatch);
    }

    [Fact]
    public async Task An_empty_key_is_rejected()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request(""));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_allow_listed_consumer_key_is_accepted()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>

            {
                builder.AddJobHandler<ProbeHandler>("contoso.probe");
                builder.UseScheduling(static options =>
                options.HttpSchedulableHandlerKeys.Add("contoso.probe"));
            });

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request("contoso.probe"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_non_empty_list_REPLACES_the_built_in_default()
    {
        // The documented trade-off: an allow-list has to be able to NARROW the
        // surface, so naming only a consumer key turns the built-in keys off.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder =>

            {
                builder.AddJobHandler<ProbeHandler>("contoso.probe");
                builder.UseScheduling(static options =>
                options.HttpSchedulableHandlerKeys.Add("contoso.probe"));
            });

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request(JobHandlerKeys.AgentBatch));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_key_list_endpoint_reports_exactly_what_the_save_endpoint_accepts()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(HandlerKeys);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var keys = (await TraconTestHost.ReadJsonAsync(response))
            .EnumerateArray().Select(static key => key.GetString()).ToArray();

        // The four keys that carry one run are never schedulable, and the retention fan-out is host-only and opt-in,
        // so the default list leaves them out.
        keys.ShouldBe(
            [.. JobHandlerKeys.BuiltIn.Where(static key =>
                !SingleRunKeys.Contains(key, StringComparer.Ordinal)
                && !string.Equals(key, JobHandlerKeys.RetentionFanOut, StringComparison.Ordinal))],
            ignoreOrder: true);
        keys.ShouldNotContain(static key => SingleRunKeys.Contains(key, StringComparer.Ordinal));
        keys.ShouldNotContain(static key => string.Equals(key, JobHandlerKeys.RetentionFanOut, StringComparison.Ordinal));
        keys.ShouldContain(static key => string.Equals(key, JobHandlerKeys.Eval, StringComparison.Ordinal));
    }

    /// <summary>
    /// A queued agent run, a resumed approval and a continued run each carry ONE run that was checked when it was
    /// queued; the last two replay the identity of the run their payload names. A schedule would run that one run again
    /// past every gate, under another user's quota and tool authorization.
    /// </summary>
    [Theory]
    [InlineData(JobHandlerKeys.AgentRun, JobHandlerKeys.AgentBatch)]
    [InlineData(JobHandlerKeys.ApprovalResume, "continues one run")]
    [InlineData(JobHandlerKeys.RunContinuation, "continues one run")]
    public async Task A_key_that_carries_one_run_is_refused_by_default(string handlerKey, string guidance)
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request(handlerKey));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain(guidance);

        using var read = await host.Client.GetAsync(Schedule);
        read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_list_built_from_every_built_in_key_starts_and_still_refuses_the_single_run_keys()
    {
        // The documented way to keep the built-in keys beside a consumer key spreads JobHandlerKeys.BuiltIn, which
        // names the four keys: the host starts, the endpoint refuses them, and the key list leaves them out.
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static tracon => tracon.UseScheduling(static options =>
            {
                foreach (var key in JobHandlerKeys.BuiltIn)
                {
                    options.HttpSchedulableHandlerKeys.Add(key);
                }
            }));

        foreach (var key in SingleRunKeys)
        {
            using var response = await host.Client.PutAsJsonAsync(Schedule, Request(key));
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, key);
        }

        using var keys = await host.Client.GetAsync(HandlerKeys);

        (await TraconTestHost.ReadJsonAsync(keys)).EnumerateArray().Select(static key => key.GetString())
            .ShouldNotContain(static key => SingleRunKeys.Contains(key, StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_eval_schedule_stays_schedulable()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(
            Schedule,
            Request(JobHandlerKeys.Eval) with { Payload = JsonDocument.Parse("""{"suiteName":"nightly"}""").RootElement });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>
    /// A queued workflow run's payload names the run and the operation; the caller is
    /// checked only when the HTTP layer queues one. A schedule would replay a
    /// hand-written payload past attribution, authorization, ownership and quota.
    /// </summary>
    [Fact]
    public async Task The_queued_workflow_run_key_is_refused_by_default()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request(JobHandlerKeys.WorkflowRun));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .ShouldContain(JobHandlerKeys.Workflow);

        using var read = await host.Client.GetAsync(Schedule);
        read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_queued_workflow_run_key_is_refused_even_when_an_allow_list_names_it()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static tracon => tracon.UseScheduling(static options =>
                options.HttpSchedulableHandlerKeys.Add(JobHandlerKeys.WorkflowRun)));

        using var response = await host.Client.PutAsJsonAsync(Schedule, Request(JobHandlerKeys.WorkflowRun));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var keys = await host.Client.GetAsync(HandlerKeys);

        (await TraconTestHost.ReadJsonAsync(keys)).EnumerateArray().Select(static key => key.GetString())
            .ShouldNotContain(static key => string.Equals(key, JobHandlerKeys.WorkflowRun, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_key_list_endpoint_follows_the_configured_allow_list()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static tracon => tracon.UseScheduling(static options =>
                options.HttpSchedulableHandlerKeys.Add("contoso.probe")));

        using var response = await host.Client.GetAsync(HandlerKeys);

        (await TraconTestHost.ReadJsonAsync(response))
            .EnumerateArray().Select(static key => key.GetString()).ShouldBe(["contoso.probe"]);
    }

    [Fact]
    public async Task The_key_list_endpoint_requires_Admin()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireAssertion(static _ => false)));

        using var response = await host.Client.GetAsync(HandlerKeys);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_duplicate_handler_key_stops_the_host_from_starting()
    {
        // The DI boundary of the handler-key rule: a configuration mistake breaks StartAsync,
        // not the worker's first tick (which only logs and swallows).
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => TraconTestHost.StartAsync(
                configureTracon: static builder =>
                {
                    builder.AddJobHandler<ProbeHandler>("contoso.probe");
                    builder.AddJobHandler<SecondProbeHandler>("contoso.probe");
                }));

        exception.Message.ShouldContain("contoso.probe");
    }

    private static readonly string[] SingleRunKeys =
    [
        JobHandlerKeys.WorkflowRun,
        JobHandlerKeys.AgentRun,
        JobHandlerKeys.ApprovalResume,
        JobHandlerKeys.RunContinuation,
    ];

    private static JobScheduleSaveRequest Request(string handlerKey) => new()
    {
        HandlerKey = handlerKey,
        TargetName = "probe-target",
        TimeZone = "UTC",
        Payload = JsonDocument.Parse("[]").RootElement,
        Enabled = true,
    };

    private sealed class ProbeHandler : IJobHandler
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default) => default;
    }

    private sealed class SecondProbeHandler : IJobHandler
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default) => default;
    }
}
