using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>Tests for the quota endpoints and <c>429</c> behavior.</summary>
public sealed class QuotaEndpointTests
{
    private static readonly Uri Quotas = new("/tracon/api/quotas", UriKind.Relative);
    private static readonly Uri Usage = new("/tracon/api/quotas/usage", UriKind.Relative);

    [Fact]
    public async Task Quota_is_created_listed_and_deleted()
    {
        await using var host = await TraconTestHost.StartAsync();

        Guid id;

        using (var created = await host.Client.PutAsJsonAsync(Quotas, Request(maxRuns: 100)))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK);

            var body = await TraconTestHost.ReadJsonAsync(created);
            body.GetProperty("maxRuns").GetInt64().ShouldBe(100);
            body.GetProperty("period").GetString().ShouldBe("Daily");
            id = body.GetProperty("id").GetGuid();
        }

        using (var listed = await host.Client.GetAsync(Quotas))
        {
            listed.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await TraconTestHost.ReadJsonAsync(listed)).GetArrayLength().ShouldBe(1);
        }

        using (var deleted = await host.Client.DeleteAsync(
                   new Uri($"/tracon/api/quotas/{id}", UriKind.Relative)))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        using (var listed = await host.Client.GetAsync(Quotas))
        {
            (await TraconTestHost.ReadJsonAsync(listed)).GetArrayLength().ShouldBe(0);
        }
    }

    [Fact]
    public async Task Same_scope_saved_a_second_time_overwrites()
    {
        await using var host = await TraconTestHost.StartAsync();

        using (var first = await host.Client.PutAsJsonAsync(Quotas, Request(maxRuns: 10)))
        {
            first.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var second = await host.Client.PutAsJsonAsync(Quotas, Request(maxRuns: 20)))
        {
            second.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var listed = await host.Client.GetAsync(Quotas);
        var body = await TraconTestHost.ReadJsonAsync(listed);

        body.GetArrayLength().ShouldBe(1);
        body[0].GetProperty("maxRuns").GetInt64().ShouldBe(20);
    }

    [Fact]
    public async Task Unlimited_quota_is_rejected()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(
            Quotas,
            new QuotaSaveRequest { Period = QuotaPeriod.Daily, Enabled = true });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var problem = await TraconTestHost.ReadJsonAsync(response);
        problem.GetProperty("detail").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Negative_limit_is_rejected()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PutAsJsonAsync(Quotas, Request(maxRuns: -1));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("10000000000")]
    [InlineData("9223372036854775808")]
    public async Task A_cost_limit_beyond_what_every_store_column_holds_is_a_400_not_a_store_failure(string maxCost)
    {
        // The cost columns keep ten digits before the point (numeric(20,10) on PostgreSQL, decimal(20,10) on SQL
        // Server). A larger number is a bad request; sent to the store it was a numeric overflow that the host reported
        // as "the persistence store is unavailable" (503). The in-memory store accepts any decimal, which is why the
        // endpoint has to be the one that says no.
        await using var host = await TraconTestHost.StartAsync();

        using var content = new StringContent(
            $$"""{"agentName":"ozetleyici","period":"Daily","maxCost":{{maxCost}},"enabled":true}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using var response = await host.Client.PutAsync(Quotas, content);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        ((await TraconTestHost.ReadJsonAsync(response)).GetProperty("detail").GetString() ?? string.Empty).ShouldContain("maxCost");
    }

    [Fact]
    public async Task The_largest_cost_limit_the_columns_hold_is_still_accepted()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var content = new StringContent(
            """{"agentName":"ozetleyici","period":"Daily","maxCost":9999999999.9999999999,"enabled":true}""",
            System.Text.Encoding.UTF8,
            "application/json");
        using var response = await host.Client.PutAsync(Quotas, content);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Usage_endpoint_returns_period_reset_times()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(Usage);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await TraconTestHost.ReadJsonAsync(response);
        body.GetProperty("timeZone").GetString().ShouldBe("UTC");
        body.GetProperty("dailyResetsAt").ValueKind.ShouldNotBe(JsonValueKind.Null);
        body.GetProperty("monthlyResetsAt").ValueKind.ShouldNotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Run_returns_429_and_ProblemDetails_when_quota_is_exceeded()
    {
        await using var host = await TraconTestHost.StartAsync();

        // A near-zero quota: even the first run must be rejected.
        // We fill the counter by hand to reach the quota — writing the
        // consumption directly instead of making a real run keeps the test
        // fast and independent of the provider.
        using (var created = await host.Client.PutAsJsonAsync(Quotas, Request(maxRuns: 1)))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var enforcer = host.Services.GetRequiredService<QuotaEnforcer>();

        await enforcer.RecordAsync(new QuotaConsumption
        {
            TenantId = "default",
            AgentName = "ozetleyici",
            Runs = 1,
            OccurredAt = DateTimeOffset.UtcNow,
        }, hasOpenStream: true);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/ozetleyici/run", UriKind.Relative),
            new { message = "merhaba" });

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        // Retry-After tells the client when to retry.
        response.Headers.RetryAfter.ShouldNotBeNull();

        var problem = await TraconTestHost.ReadJsonAsync(response);
        problem.GetProperty("title").GetString().ShouldBe("Quota exceeded");
        problem.GetProperty("quotaMetric").GetString().ShouldBe("Runs");
        problem.GetProperty("quotaPeriod").GetString().ShouldBe("Daily");
        problem.GetProperty("quotaLimit").GetDecimal().ShouldBe(1);
        problem.GetProperty("quotaUsed").GetDecimal().ShouldBe(1);
        problem.GetProperty("quotaResetsAt").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    /// <summary>
    /// The wait a rejected run is told is measured on the clock the host registered, the same one that worked out when the
    /// quota resets. Measured on the system clock instead, a host with its own clock would be told the difference of two
    /// clocks.
    /// </summary>
    [Fact]
    public async Task Retry_After_is_the_wait_to_the_reset_on_the_registered_clock()
    {
        // Thirty seconds before the daily period ends.
        var clock = new ManualClock(new DateTimeOffset(2030, 5, 1, 23, 59, 30, TimeSpan.Zero));

        await using var host = await TraconTestHost.StartAsync(
            configureServices: services => services.AddSingleton<TimeProvider>(clock));

        using (var created = await host.Client.PutAsJsonAsync(Quotas, Request(maxRuns: 1)))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await host.Services.GetRequiredService<QuotaEnforcer>().RecordAsync(new QuotaConsumption
        {
            TenantId = "default",
            AgentName = "ozetleyici",
            Runs = 1,
            OccurredAt = clock.GetUtcNow(),
        }, hasOpenStream: true);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/ozetleyici/run", UriKind.Relative),
            new { message = "merhaba" });

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter.ShouldNotBeNull().Delta.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Run_is_not_rejected_when_under_quota()
    {
        await using var host = await TraconTestHost.StartAsync();

        using (var created = await host.Client.PutAsJsonAsync(Quotas, Request(maxRuns: 100)))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/ozetleyici/run", UriKind.Relative),
            new { message = "merhaba" });

        response.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task No_run_is_rejected_when_no_rule_exists()
    {
        // There is NO default quota: an upgrading setup must not see an
        // unexpected 429.
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/ozetleyici/run", UriKind.Relative),
            new { message = "merhaba" });

        response.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
    }

    private static QuotaSaveRequest Request(long? maxRuns = null)
        => new()
        {
            AgentName = "ozetleyici",
            Period = QuotaPeriod.Daily,
            MaxRuns = maxRuns,
            Enabled = true,
        };
}
