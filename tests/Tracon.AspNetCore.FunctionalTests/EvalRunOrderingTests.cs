using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The eval run row an eval run request returns is written before its job, so every way the job ends closes it.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint used to queue the job first and write the row second. A worker that leased the job in between found no
/// row: a job it failed before its handler (the host's tenant scope could not be opened) had nothing to close, and the row
/// written after it stayed <c>Pending</c>, so a client that polls the run until it ends waited for ever. A row write that
/// failed left a job whose every attempt failed for want of its row.
/// </para>
/// </remarks>
public sealed class EvalRunOrderingTests
{
    private const string AgentName = "ordered-agent";
    private const string SuiteName = "ordered-suite";

    [Fact]
    public async Task A_run_whose_job_fails_before_its_row_is_written_does_not_stay_pending()
    {
        await using var host = await StartAsync(services =>
        {
            services.AddSingleton<IHostTenantScope, ThrowingScope>();

            // The row write is held back until the job it names has ended, when that job is already queued: it reproduces
            // a worker that leases the job and fails it between the two writes. A row written before its job is not held.
            services.AddSingleton<IEvalStore>(provider => new HookedEvalStore(
                new InMemoryEvalStore(),
                async (run, cancellationToken) =>
                {
                    var jobs = provider.GetRequiredService<IJobStore>();

                    if (await jobs.GetAsync(run.TenantId, run.JobId!.Value, cancellationToken) is null)
                    {
                        return;
                    }

                    await WaitUntil.ValueAsync(
                        () => jobs.GetAsync(run.TenantId, run.JobId.Value, cancellationToken).AsTask(),
                        static job => job?.Status is JobStatus.Failed or JobStatus.Completed or JobStatus.Cancelled,
                        "the eval job to end before its row is written",
                        cancellationToken: cancellationToken);
                }));
        });

        await SaveSuiteAsync(host);

        using var triggered = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/run", UriKind.Relative),
            new { },
            TestContext.Current.CancellationToken);
        triggered.EnsureSuccessStatusCode();

        var evalRunId = (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid();

        var run = await WaitForStatusAsync(host, evalRunId, "Failed");

        run.GetProperty("passed").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task A_run_the_queue_refuses_is_closed_as_failed()
    {
        await using var host = await StartAsync(static services =>
            services.AddSingleton<IJobStore>(static _ => new RefusingJobStore(new InMemoryJobStore(), JobHandlerKeys.Eval)));

        await SaveSuiteAsync(host);

        await TriggerRefusedAsync(host, "the queue is unavailable");

        using var listed = await host.Client.GetAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/runs", UriKind.Relative),
            TestContext.Current.CancellationToken);
        listed.EnsureSuccessStatusCode();

        var row = (await TraconTestHost.ReadJsonAsync(listed)).EnumerateArray().ShouldHaveSingleItem();

        row.GetProperty("status").GetString().ShouldBe("Failed");
        row.GetProperty("passed").GetInt32().ShouldBe(0);
        row.GetProperty("failed").GetInt32().ShouldBe(row.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_row_that_cannot_be_written_queues_no_job()
    {
        await using var host = await StartAsync(static services =>
            services.AddSingleton<IEvalStore>(static _ => new HookedEvalStore(
                new InMemoryEvalStore(),
                static (_, _) => throw new InvalidOperationException("the eval store is unavailable"))));

        await SaveSuiteAsync(host);

        await TriggerRefusedAsync(host, "the eval store is unavailable");

        var jobs = await host.Services.GetRequiredService<IJobStore>().QueryAsync(
            new JobQuery
            {
                TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
                HandlerKey = JobHandlerKeys.Eval,
            },
            TestContext.Current.CancellationToken);

        jobs.ShouldBeEmpty("a job queued without its row fails on every attempt");
    }

    [Fact]
    public async Task A_row_the_store_wrote_before_its_write_failed_is_closed_as_failed()
    {
        var inner = new InMemoryEvalStore();

        // The store commits the row and the call fails after it, the way a reply lost on the wire does.
        await using var host = await StartAsync(services =>
            services.AddSingleton<IEvalStore>(new HookedEvalStore(
                inner,
                async (run, cancellationToken) =>
                {
                    _ = await inner.CreateRunAsync(run, cancellationToken);

                    throw new InvalidOperationException("the eval store dropped the reply");
                })));

        await SaveSuiteAsync(host);
        await TriggerRefusedAsync(host, "the eval store dropped the reply");

        using var listed = await host.Client.GetAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/runs", UriKind.Relative),
            TestContext.Current.CancellationToken);
        listed.EnsureSuccessStatusCode();

        (await TraconTestHost.ReadJsonAsync(listed)).EnumerateArray().ShouldHaveSingleItem()
            .GetProperty("status").GetString().ShouldBe("Failed", "no job was queued, so nothing else would close the row");
    }

    private static Task<TraconTestHost> StartAsync(Action<IServiceCollection> configureServices)
        => TraconTestHost.StartAsync(
            configureTracon: static builder =>
            {
                builder
                    .AddModelProvider(new FakeModelProvider("ordered-model").RespondsWith("an answer"))
                    .AddAgent(TestData.Definition(AgentName) with { Model = new ModelBinding { Provider = "ordered-model", Model = "ordered-1" } });
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: configureServices);

    private static async Task SaveSuiteAsync(TraconTestHost host)
    {
        using (var suite = await host.Client.PutAsJsonAsync(
                   new Uri($"/tracon/api/evals/{SuiteName}", UriKind.Relative),
                   new EvalSuiteSaveRequest
                   {
                       AgentName = AgentName,
                       Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement,
                   },
                   TestContext.Current.CancellationToken))
        {
            suite.EnsureSuccessStatusCode();
        }

        using var cases = await host.Client.PutAsJsonAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/cases", UriKind.Relative),
            new object[] { new { query = "question" } },
            TestContext.Current.CancellationToken);
        cases.EnsureSuccessStatusCode();
    }

    private static async Task TriggerRefusedAsync(TraconTestHost host, string cause)
    {
        try
        {
            using var refused = await host.Client.PostAsJsonAsync(
                new Uri($"/tracon/api/evals/{SuiteName}/run", UriKind.Relative),
                new { },
                TestContext.Current.CancellationToken);

            refused.IsSuccessStatusCode.ShouldBeFalse();
        }
        catch (InvalidOperationException exception) when (exception.Message.Contains(cause, StringComparison.Ordinal))
        {
            // TestServer hands the server's unhandled exception to the client; a real server answers 500. Either way the
            // caller gets no eval run.
        }
    }

    private static async Task<JsonElement> WaitForStatusAsync(TraconTestHost host, Guid evalRunId, string status)
    {
        var detail = await WaitUntil.ValueAsync(
            async () =>
            {
                using var response = await host.Client.GetAsync(
                    new Uri($"/tracon/api/evals/runs/{evalRunId}", UriKind.Relative),
                    TestContext.Current.CancellationToken);

                return await TraconTestHost.ReadJsonAsync(response);
            },
            body => string.Equals(body.GetProperty("run").GetProperty("status").GetString(), status, StringComparison.Ordinal),
            $"the eval run to read {status}");

        return detail.GetProperty("run");
    }

    private sealed class ThrowingScope : IHostTenantScope
    {
        public IDisposable? Begin(string tenantId) => throw new InvalidOperationException("the tenant is unknown to the host");
    }
}
