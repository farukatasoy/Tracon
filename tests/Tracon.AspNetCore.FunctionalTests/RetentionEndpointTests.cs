using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>Tests for the data retention endpoints.</summary>
public sealed class RetentionEndpointTests
{
    private const string Wildcard = "*";

    private static readonly Uri Policies = new("/tracon/api/retention", UriKind.Relative);
    private static readonly Uri RunEventsPolicy = new("/tracon/api/retention/run_events", UriKind.Relative);
    private static readonly Uri Preview = new("/tracon/api/retention/preview", UriKind.Relative);
    private static readonly Uri Run = new("/tracon/api/retention/run", UriKind.Relative);
    private static readonly Uri History = new("/tracon/api/retention/history", UriKind.Relative);

    [Fact]
    public async Task Policy_is_created_listed_and_deleted()
    {
        await using var host = await TraconTestHost.StartAsync();

        using (var created = await host.Client.PutAsJsonAsync(RunEventsPolicy, Request(maxAgeDays: 30)))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK);

            var body = await TraconTestHost.ReadJsonAsync(created);
            body.GetProperty("target").GetString().ShouldBe("run_events");
            body.GetProperty("maxAgeDays").GetInt32().ShouldBe(30);
        }

        using (var listed = await host.Client.GetAsync(Policies))
        {
            listed.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await TraconTestHost.ReadJsonAsync(listed)).GetArrayLength().ShouldBe(1);
        }

        using (var deleted = await host.Client.DeleteAsync(RunEventsPolicy))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        using var afterDelete = await host.Client.GetAsync(RunEventsPolicy);
        afterDelete.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Same_target_saved_a_second_time_overwrites()
    {
        await using var host = await TraconTestHost.StartAsync();

        await host.Client.PutAsJsonAsync(RunEventsPolicy, Request(maxAgeDays: 30));
        await host.Client.PutAsJsonAsync(RunEventsPolicy, Request(maxAgeDays: 7));

        using var listed = await host.Client.GetAsync(Policies);
        var body = await TraconTestHost.ReadJsonAsync(listed);

        body.GetArrayLength().ShouldBe(1);
        body[0].GetProperty("maxAgeDays").GetInt32().ShouldBe(7);
    }

    [Fact]
    public async Task Unknown_target_returns_400()
    {
        await using var host = await TraconTestHost.StartAsync();

        var unknown = new Uri("/tracon/api/retention/not_a_real_table", UriKind.Relative);

        using var get = await host.Client.GetAsync(unknown);
        get.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var put = await host.Client.PutAsJsonAsync(unknown, Request(maxAgeDays: 30));
        put.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var delete = await host.Client.DeleteAsync(unknown);
        delete.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using var preview = await host.Client.GetAsync(
            new Uri("/tracon/api/retention/preview?target=not_a_real_table", UriKind.Relative));
        preview.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task MaxAgeDays_below_zero_is_rejected()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(RunEventsPolicy, Request(maxAgeDays: 0));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// 🚨 The gap closed: a policy with MaxAgeDays EMPTY and only
    /// MaxRows filled used to show as "disabled" in the preview.
    /// </summary>
    [Fact]
    public async Task Policy_with_only_maxRows_filled_shows_as_enabled_in_preview()
    {
        await using var host = await TraconTestHost.StartAsync();

        using (var created = await host.Client.PutAsJsonAsync(
            RunEventsPolicy,
            new RetentionPolicySaveRequest { MaxRows = 100, Enabled = true }))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK);

            var body = await TraconTestHost.ReadJsonAsync(created);
            body.GetProperty("maxRows").GetInt64().ShouldBe(100);
        }

        using var response = await host.Client.GetAsync(
            new Uri("/tracon/api/retention/preview?target=run_events", UriKind.Relative));

        var preview = await TraconTestHost.ReadJsonAsync(response);
        preview[0].GetProperty("enabled").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task MaxRows_below_zero_is_rejected()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(
            RunEventsPolicy,
            new RetentionPolicySaveRequest { MaxRows = 0, Enabled = true });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// The workflow session target erases copies kept outside the database and deletes no row: archiving it or keeping it
    /// under a row count would silently do nothing, so the save is refused.
    /// </summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, 100L)]
    public async Task The_workflow_session_target_refuses_archive_and_max_rows(bool archive, long? maxRows)
    {
        await using var host = await TraconTestHost.StartAsync();
        var policy = new Uri($"/tracon/api/retention/{RetentionTargets.WorkflowSessionContent}", UriKind.Relative);

        using (var refused = await host.Client.PutAsJsonAsync(
            policy,
            new RetentionPolicySaveRequest { MaxAgeDays = 30, MaxRows = maxRows, Archive = archive, Enabled = true }))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        }

        using (var listed = await host.Client.GetAsync(Policies))
        {
            (await listed.Content.ReadAsStringAsync()).ShouldNotContain(RetentionTargets.WorkflowSessionContent, Case.Sensitive);
        }

        // An age alone is the target's policy.
        using var saved = await host.Client.PutAsJsonAsync(policy, Request(maxAgeDays: 30));
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Preview_shows_disabled_when_no_policy_exists()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(
            new Uri("/tracon/api/retention/preview?target=run_events", UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await TraconTestHost.ReadJsonAsync(response);
        body[0].GetProperty("target").GetString().ShouldBe("run_events");
        body[0].GetProperty("enabled").GetBoolean().ShouldBeFalse();
        body[0].GetProperty("matchingRows").GetInt64().ShouldBe(0);
    }

    [Fact]
    public async Task Preview_without_arguments_returns_all_targets()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(Preview);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await TraconTestHost.ReadJsonAsync(response);
        body.GetArrayLength().ShouldBe(RetentionTargets.All.Count);
    }

    [Fact]
    public async Task Run_now_enqueues_a_job()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PostAsync(
            new Uri("/tracon/api/retention/run?target=run_events", UriKind.Relative),
            content: null);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await TraconTestHost.ReadJsonAsync(response);
        body.GetProperty("target").GetString().ShouldBe("run_events");
        var jobId = body.GetProperty("jobId").GetGuid();

        var jobStore = host.Services.GetRequiredService<IJobStore>();
        var job = await jobStore.GetAsync("default", jobId);

        job.ShouldNotBeNull();
        job.HandlerKey.ShouldBe(JobHandlerKeys.Retention);
        job.TargetName.ShouldBe("run_events");
    }

    /// <summary>
    /// Nothing schedules the cleanup by itself; the documented way to make it recur is a schedule for the retention
    /// handler. The recipe on the site is the request this test sends: a schedule saved with the wildcard target
    /// queues the same sweep as the run endpoint.
    /// </summary>
    [Fact]
    public async Task A_recurring_schedule_for_the_retention_handler_queues_the_sweep()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var saved = await host.Client.PutAsJsonAsync(
            "/tracon/api/schedules/nightly-retention",
            new JobScheduleSaveRequest
            {
                HandlerKey = JobHandlerKeys.Retention,
                TargetName = "*",
                Cron = "0 3 * * *",
                Enabled = true,
            });

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        using var triggered = await host.Client.PostAsJsonAsync("/tracon/api/schedules/nightly-retention/trigger", new { });

        triggered.EnsureSuccessStatusCode();

        var jobId = (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid();
        var job = await host.Services.GetRequiredService<IJobStore>().GetAsync("default", jobId);

        job.ShouldNotBeNull().HandlerKey.ShouldBe(JobHandlerKeys.Retention);
        job.TargetName.ShouldBe("*");
    }

    [Fact]
    public async Task Empty_history_returns_empty_list()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(History);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TraconTestHost.ReadJsonAsync(response)).GetArrayLength().ShouldBe(0);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task A_custom_context_that_returns_the_wildcard_cannot_reach_the_default_policy(string method)
    {
        // "*" names the default policy of every tenant. It is the retention stores' own value, not a tenant, so a
        // context that returns it must fail where any other value outside the alphabet fails, not write or remove
        // the default that every tenant falls back on.
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => services.AddSingleton<ITenantContext>(new WildcardTenantContext()));

        var store = host.Services.GetRequiredService<IRetentionPolicyStore>();

        await store.SavePolicyAsync(
            new RetentionPolicy
            {
                Id = Guid.NewGuid(),
                TenantId = Wildcard,
                Target = "run_events",
                MaxAgeDays = 90,
                Enabled = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

        try
        {
            using var response = string.Equals(method, "PUT", StringComparison.Ordinal)
                ? await host.Client.PutAsJsonAsync(RunEventsPolicy, Request(maxAgeDays: 1))
                : await host.Client.DeleteAsync(RunEventsPolicy);

            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        }
        catch (ArgumentException failure)
        {
            failure.ParamName.ShouldBe("tenantId");
        }

        var kept = await store.GetPolicyAsync(Wildcard, "run_events");

        kept.ShouldNotBeNull();
        kept.MaxAgeDays.ShouldBe(90);
    }

    private sealed class WildcardTenantContext : ITenantContext
    {
        public string TenantId => Wildcard;
    }

    private static RetentionPolicySaveRequest Request(int? maxAgeDays)
        => new() { MaxAgeDays = maxAgeDays, Enabled = true };
}
