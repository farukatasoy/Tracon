using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The <c>errorClass</c> and <c>startedBefore</c> filters of <c>GET /api/runs</c>.
/// </summary>
public sealed class RunListFilterTests
{
    [Theory]
    [InlineData("Nope")]
    [InlineData("99")]
    public async Task An_error_class_that_names_no_member_is_refused_with_the_member_names(string value)
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync(
            new Uri($"/tracon/api/runs?errorClass={value}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var problem = await TraconTestHost.ReadJsonAsync(response);
        var detail = problem.GetProperty("detail").GetString().ShouldNotBeNull();
        detail.ShouldContain("errorClass");
        detail.ShouldContain(nameof(RunErrorClass.ProviderError));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_start_window_that_does_not_end_after_it_starts_is_refused(int hoursAfterTheStart)
    {
        await using var host = await TraconTestHost.StartAsync();

        var startedAfter = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

        using var response = await host.Client.GetAsync(
            RunList(("startedAfter", Time(startedAfter)), ("startedBefore", Time(startedAfter.AddHours(hoursAfterTheStart)))),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var problem = await TraconTestHost.ReadJsonAsync(response);
        problem.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("startedBefore");
    }

    [Fact]
    public async Task The_start_upper_bound_leaves_out_the_run_that_started_on_it()
    {
        await using var host = await TraconTestHost.StartAsync();
        var runs = host.Services.GetRequiredService<IRunStore>();
        var bound = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var before = TraconId.NewId();

        await runs.StartRunAsync(Start(before, bound.AddMinutes(-1)), TestContext.Current.CancellationToken);
        await runs.StartRunAsync(Start(TraconId.NewId(), bound), TestContext.Current.CancellationToken);

        var listed = await ReadRunsAsync(host, ("startedBefore", Time(bound)));

        listed.EnumerateArray().Select(static run => run.GetProperty("id").GetGuid()).ShouldBe([before]);
    }

    [Fact]
    public async Task The_statistics_count_of_an_error_class_matches_the_list_the_console_opens()
    {
        await using var host = await TraconTestHost.StartAsync();
        var runs = host.Services.GetRequiredService<IRunStore>();
        var now = DateTimeOffset.UtcNow;
        var since = now.AddHours(-1);
        var root = TraconId.NewId();

        await FailAsync(runs, Start(root, now.AddMinutes(-10)), RunErrorClass.ProviderError);
        await FailAsync(
            runs,
            Start(TraconId.NewId(), now.AddMinutes(-9)) with { ParentRunId = root, RootRunId = root, Depth = 1 },
            RunErrorClass.ProviderError);
        await FailAsync(runs, Start(TraconId.NewId(), since.AddMinutes(-5)), RunErrorClass.ProviderError);
        await FailAsync(runs, Start(TraconId.NewId(), now.AddMinutes(-8)), RunErrorClass.RateLimited);

        var statistics = await host.Client.GetAsync(
            new Uri($"/tracon/api/stats?startedAfter={Uri.EscapeDataString(Time(since))}", UriKind.Relative),
            TestContext.Current.CancellationToken);
        var classes = (await TraconTestHost.ReadJsonAsync(statistics)).GetProperty("byErrorClass");

        var counted = classes.EnumerateArray()
            .Single(static entry => string.Equals(
                entry.GetProperty("class").GetString(), nameof(RunErrorClass.ProviderError), StringComparison.Ordinal))
            .GetProperty("totalRuns")
            .GetInt64();

        // The query string the dashboard's error row links to.
        var listed = await ReadRunsAsync(
            host,
            ("status", nameof(RunStatus.Failed)),
            ("errorClass", nameof(RunErrorClass.ProviderError)),
            ("startedAfter", Time(since)),
            ("includeChildren", "true"),
            ("take", "200"));

        counted.ShouldBe(2);
        listed.GetArrayLength().ShouldBe((int)counted);
    }

    private static RunStartInfo Start(Guid runId, DateTimeOffset startedAt)
        => new() { RunId = runId, AgentName = "filtered", StartedAt = startedAt };

    private static async Task FailAsync(IRunStore runs, RunStartInfo start, RunErrorClass errorClass)
    {
        await runs.StartRunAsync(start, TestContext.Current.CancellationToken);
        await runs.CompleteRunAsync(
            new RunCompletion
            {
                RunId = start.RunId,
                Status = RunStatus.Failed,
                CompletedAt = start.StartedAt.AddSeconds(1),
                Error = new RunError { Type = "upstream_error", Message = "boom", Class = errorClass },
            },
            TestContext.Current.CancellationToken);
    }

    private static string Time(DateTimeOffset value) => value.ToString("O");

    private static Uri RunList(params (string Name, string Value)[] query)
        => new(
            "/tracon/api/runs?" + string.Join('&', query.Select(static pair => $"{pair.Name}={Uri.EscapeDataString(pair.Value)}")),
            UriKind.Relative);

    private static async Task<JsonElement> ReadRunsAsync(TraconTestHost host, params (string Name, string Value)[] query)
    {
        using var response = await host.Client.GetAsync(RunList(query), TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await TraconTestHost.ReadJsonAsync(response);
    }
}
