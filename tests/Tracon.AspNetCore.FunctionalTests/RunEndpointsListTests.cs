using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>GET /api/runs</c> takes several statuses and several label conditions, and still answers the single-value
/// forms it always did.
/// </summary>
/// <remarks>
/// The claim is about the HTTP boundary: a repeated query parameter reaches the store as one list, a value is never
/// split on a comma, and a limit that a store would refuse is a <c>400</c> and never a <c>500</c>.
/// </remarks>
public sealed class RunEndpointsListTests
{
    private static readonly DateTimeOffset Base = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_repeated_status_matches_a_run_with_any_of_them_and_a_single_status_still_works()
    {
        await using var host = await StartAsync();

        var queued = await StartRunAsync(host, RunStatus.Queued, minute: 1);
        var running = await StartRunAsync(host, RunStatus.Running, minute: 2);
        await StartRunAsync(host, RunStatus.Completed, minute: 3);
        var failed = await StartRunAsync(host, RunStatus.Failed, minute: 4);

        (await IdsAsync(host, "?status=Failed&status=Running")).ShouldBe([failed, running]);
        (await IdsAsync(host, "?status=Queued&status=Running&status=Failed")).ShouldBe([failed, running, queued]);
        (await IdsAsync(host, "?status=Failed")).ShouldBe([failed]);
        (await IdsAsync(host, "?status=Failed&status=Failed")).ShouldBe([failed]);
        (await IdsAsync(host, string.Empty)).Count.ShouldBe(4);
    }

    [Theory]
    [InlineData("?status=Failed&status=Nonsense", "Nonsense")]
    [InlineData("?status=failed", "failed")]
    [InlineData("?status=Failed&status=completed", "completed")]
    [InlineData("?status=99", "99")]
    [InlineData("?status=Failed&status=99", "99")]
    [InlineData("?status=Failed,Completed", "Failed,Completed")]
    [InlineData("?status=failed,Completed", "failed,Completed")]
    [InlineData("?status=Failed&status=Completed,Running", "Completed,Running")]
    [InlineData("?status=Failed%2CCompleted", "Failed,Completed")]
    [InlineData("?kind=Agent,Workflow", "Agent,Workflow")]
    public async Task A_status_that_is_not_a_status_is_a_bad_request_that_names_the_parameter_and_the_members(string query, string offender)
    {
        // Every one of the repeated values is checked, not only the first: a miscased or numeric value among valid ones
        // must not be answered with a page that silently leaves it out.
        await using var host = await StartAsync();

        using var response = await host.Client.GetAsync(new Uri("/tracon/api/runs" + query, UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, offender);
        response.Content.Headers.ContentType.ShouldNotBeNull().MediaType.ShouldBe("application/problem+json");

        var json = await TraconTestHost.ReadJsonAsync(response);

        json.GetProperty("title").GetString().ShouldBe("Invalid request parameter");
        var parameter = query.Contains("kind", StringComparison.Ordinal) ? "kind" : "status";

        (json.GetProperty("detail").GetString() ?? string.Empty).ShouldContain($"'{parameter}' must be one of");
    }

    [Fact]
    public async Task A_comma_is_never_a_separator_the_runs_of_a_listed_status_come_from_a_repeated_parameter()
    {
        // `Enum.TryParse` reads "Failed,Completed" as the two members OR-ed together, which is a third member (or none), so the
        // binder accepts it and the list answers with the wrong set. The right way to ask for two statuses is two parameters.
        await using var host = await StartAsync();

        var failed = await StartRunAsync(host, RunStatus.Failed, minute: 1);
        var completed = await StartRunAsync(host, RunStatus.Completed, minute: 2);
        await StartRunAsync(host, RunStatus.Canceled, minute: 3);

        using var commas = await host.Client.GetAsync(new Uri("/tracon/api/runs?status=Failed,Completed", UriKind.Relative));

        commas.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await IdsAsync(host, "?status=Failed&status=Completed")).ShouldBe([completed, failed]);
    }

    [Fact]
    public async Task The_same_label_key_again_adds_an_alternative_value_and_a_different_key_adds_a_condition()
    {
        await using var host = await StartAsync();

        var payments = await StartRunAsync(host, RunStatus.Running, minute: 1, ("team", "payments"), ("env", "prod"));
        var billing = await StartRunAsync(host, RunStatus.Running, minute: 2, ("team", "billing"), ("env", "prod"));
        await StartRunAsync(host, RunStatus.Running, minute: 3, ("team", "support"), ("env", "prod"));
        var paymentsDev = await StartRunAsync(host, RunStatus.Running, minute: 4, ("team", "payments"), ("env", "dev"));

        (await IdsAsync(host, "?label=team:payments&label=team:billing")).ShouldBe([paymentsDev, billing, payments]);
        (await IdsAsync(host, "?label=team:payments&label=team:billing&label=env:prod")).ShouldBe([billing, payments]);
        (await IdsAsync(host, "?label=team:payments&label=env:dev")).ShouldBe([paymentsDev]);
        (await IdsAsync(host, "?label=team:payments")).ShouldBe([paymentsDev, payments]);
        (await IdsAsync(host, "?label=team:nobody&label=team:payments&label=env:prod")).ShouldBe([payments]);
    }

    [Fact]
    public async Task A_bare_key_among_the_values_of_one_key_matches_any_value_of_it()
    {
        await using var host = await StartAsync();

        await StartRunAsync(host, RunStatus.Running, minute: 1, ("team", "payments"));
        await StartRunAsync(host, RunStatus.Running, minute: 2, ("team", "billing"));
        await StartRunAsync(host, RunStatus.Running, minute: 3, ("env", "prod"));

        (await IdsAsync(host, "?label=team&label=team:payments")).Count.ShouldBe(2);
        (await IdsAsync(host, "?label=team:payments&label=team")).Count.ShouldBe(2);
        (await IdsAsync(host, "?label=team")).Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_label_entry_without_a_key_names_no_label_and_is_ignored()
    {
        await using var host = await StartAsync();

        await StartRunAsync(host, RunStatus.Running, minute: 1, ("team", "payments"));
        await StartRunAsync(host, RunStatus.Running, minute: 2);

        (await IdsAsync(host, "?label=")).Count.ShouldBe(2);
        (await IdsAsync(host, "?label=:payments")).Count.ShouldBe(2);
        (await IdsAsync(host, "?label=&label=team:payments")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_value_is_split_on_the_first_colon_only_and_never_on_a_comma()
    {
        await using var host = await StartAsync();

        var withComma = await StartRunAsync(host, RunStatus.Running, minute: 1, ("note", "a,b"));
        await StartRunAsync(host, RunStatus.Running, minute: 2, ("note", "a"));
        await StartRunAsync(host, RunStatus.Running, minute: 3, ("note", "b"));
        var withColon = await StartRunAsync(host, RunStatus.Running, minute: 4, ("urn", "tracon:run:1"));

        (await IdsAsync(host, "?label=note:" + Uri.EscapeDataString("a,b"))).ShouldBe([withComma]);
        (await IdsAsync(host, "?label=urn:" + Uri.EscapeDataString("tracon:run:1"))).ShouldBe([withColon]);
    }

    [Fact]
    public async Task Statuses_and_labels_narrow_the_list_together()
    {
        // The question an application asks to rebuild its pipeline from the run table: which of these content items
        // are queued, running or failed.
        await using var host = await StartAsync();

        var c1 = await StartRunAsync(host, RunStatus.Queued, minute: 1, ("contentId", "c-1"));
        var c2 = await StartRunAsync(host, RunStatus.Running, minute: 2, ("contentId", "c-2"));
        await StartRunAsync(host, RunStatus.Completed, minute: 3, ("contentId", "c-3"));
        var c4 = await StartRunAsync(host, RunStatus.Failed, minute: 4, ("contentId", "c-4"));
        await StartRunAsync(host, RunStatus.Failed, minute: 5, ("contentId", "c-5"));

        var query = "?status=Queued&status=Running&status=Failed&label=contentId:c-1&label=contentId:c-2&label=contentId:c-3&label=contentId:c-4";

        (await IdsAsync(host, query)).ShouldBe([c4, c2, c1]);
    }

    [Fact]
    public async Task The_largest_label_condition_is_accepted()
    {
        await using var host = await StartAsync();

        var labels = Enumerable.Range(0, RunLabels.MaxCount).Select(static index => ($"k{index}", "v")).ToArray();
        var run = await StartRunAsync(host, RunStatus.Running, minute: 1, labels);

        var query = "?" + string.Join('&', labels.Select(static pair => $"label={pair.Item1}:{pair.Item2}"));

        (await IdsAsync(host, query)).ShouldBe([run]);

        var values = string.Join('&', Enumerable.Range(0, RunLabelFilter.MaxValues).Select(static index => $"label=team:v{index}"));

        (await IdsAsync(host, "?" + values)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_label_condition_over_a_limit_is_a_bad_request_that_names_the_limit()
    {
        await using var host = await StartAsync();

        var tooManyKeys = string.Join('&', Enumerable.Range(0, RunLabels.MaxCount + 1).Select(static index => $"label=k{index}:v"));
        var tooManyValues = string.Join('&', Enumerable.Range(0, RunLabelFilter.MaxValues + 1).Select(static index => $"label=team:v{index}"));
        var longKey = "label=" + new string('k', RunLabels.MaxKeyLength + 1) + ":v";
        var longValue = "label=team:" + new string('v', RunLabels.MaxValueLength + 1);

        foreach (var (query, mention) in new[]
        {
            (tooManyKeys, $"{RunLabels.MaxCount + 1} label filters"),
            (tooManyValues, $"{RunLabelFilter.MaxValues + 1} values"),
            (longKey, $"{RunLabels.MaxKeyLength + 1} characters"),
            (longValue, $"{RunLabels.MaxValueLength + 1} characters"),
        })
        {
            using var response = await host.Client.GetAsync(new Uri("/tracon/api/runs?" + query, UriKind.Relative));

            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, query[..Math.Min(40, query.Length)]);

            var body = await response.Content.ReadAsStringAsync();

            using var problem = JsonDocument.Parse(body);

            problem.RootElement.GetProperty("title").GetString().ShouldBe("Invalid label filter");
            problem.RootElement.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain(mention);
        }
    }

    [Fact]
    public async Task The_runs_of_another_tenant_never_appear_in_a_filtered_list()
    {
        await using var host = await StartAsync();

        var mine = await StartRunAsync(host, RunStatus.Running, minute: 1, ("team", "payments"));

        var store = host.Services.GetRequiredService<IRunStore>();

        await store.StartRunAsync(new RunStartInfo
        {
            RunId = TraconId.NewId(),
            AgentName = "kod-agent",
            StartedAt = Base.AddMinutes(2),
            TenantId = "another-tenant",
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        });

        (await IdsAsync(host, "?status=Running&label=team:payments&label=team:billing")).ShouldBe([mine]);
    }

    private static async Task<List<Guid>> IdsAsync(TraconTestHost host, string query)
    {
        var records = await host.Client.GetFromJsonAsync<List<RunRecord>>(new Uri("/tracon/api/runs" + query, UriKind.Relative));

        return [.. records!.Select(static record => record.Id)];
    }

    private static async Task<Guid> StartRunAsync(
        TraconTestHost host,
        RunStatus status,
        int minute,
        params (string Key, string Value)[] labels)
    {
        var store = host.Services.GetRequiredService<IRunStore>();
        var runId = TraconId.NewId();
        var startedAt = Base.AddMinutes(minute);

        await store.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = "kod-agent",
            StartedAt = startedAt,
            Status = status == RunStatus.Queued ? RunStatus.Queued : RunStatus.Running,
            Labels = labels.Length == 0 ? null : labels.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
        });

        if (status is RunStatus.Completed or RunStatus.Failed)
        {
            await store.CompleteRunAsync(new RunCompletion
            {
                RunId = runId,
                Status = status,
                CompletedAt = startedAt.AddSeconds(5),
                Error = status == RunStatus.Failed ? new RunError { Type = "Failure", Message = "failed" } : null,
            });
        }

        return runId;
    }

    private static Task<TraconTestHost> StartAsync()
        => TraconTestHost.StartAsync(static builder => builder.AddAgent(TestData.Definition()));
}
