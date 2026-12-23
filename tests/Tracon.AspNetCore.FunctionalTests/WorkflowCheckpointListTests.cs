using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The checkpoint list of a workflow run: what a caller gets to choose the point a resume starts from.
/// </summary>
public sealed class WorkflowCheckpointListTests
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";

    [Fact]
    public async Task The_list_carries_what_names_a_checkpoint_and_no_state()
    {
        await using var host = await StartAsync();
        var runId = await RunAsync(host, tenant: null);

        using var response = await host.Client.GetAsync($"/tracon/api/workflows/runs/{runId}/checkpoints");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var checkpoints = (await TraconTestHost.ReadJsonAsync(response)).EnumerateArray().ToList();

        checkpoints.Count.ShouldBeGreaterThan(1);

        foreach (var checkpoint in checkpoints)
        {
            checkpoint.EnumerateObject().Select(static property => property.Name)
                .ShouldBe(["checkpointId", "parentCheckpointId", "createdAt", "stateMafVersion"], ignoreOrder: true);
            checkpoint.GetProperty("checkpointId").GetString().ShouldNotBeNullOrEmpty();
            checkpoint.GetProperty("stateMafVersion").GetString().ShouldNotBeNullOrEmpty();
        }

        // Oldest first, and the first one has no parent: the order a caller numbers them in.
        checkpoints[0].GetProperty("parentCheckpointId").ValueKind.ShouldBe(JsonValueKind.Null);

        // Every later one names its parent, and the parent is one of the listed checkpoints.
        var ids = checkpoints.Select(static checkpoint => checkpoint.GetProperty("checkpointId").GetString()).ToList();

        foreach (var checkpoint in checkpoints.Skip(1))
        {
            ids.ShouldContain(checkpoint.GetProperty("parentCheckpointId").GetString(), StringComparer.Ordinal);
        }
        checkpoints.Select(static checkpoint => checkpoint.GetProperty("createdAt").GetDateTimeOffset())
            .ShouldBeInOrder(SortDirection.Ascending);
    }

    [Fact]
    public async Task Another_tenants_run_is_not_found()
    {
        await using var host = await StartAsync(static builder => builder.UseTenancy(static options =>
        {
            options.Enabled = true;
            options.AllowHeaderResolution = true;
        }));
        var runId = await RunAsync(host, TenantA);

        using (var own = await ListAsync(host, runId, TenantA))
        {
            own.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await TraconTestHost.ReadJsonAsync(own)).GetArrayLength().ShouldBeGreaterThan(0);
        }

        using var other = await ListAsync(host, runId, TenantB);

        other.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static Task<TraconTestHost> StartAsync(Action<ITraconBuilder>? configure = null)
        => TraconTestHost.StartAsync(builder =>
        {
            builder
                .AddAgent(TestData.Definition("writer"))
                .AddAgent(TestData.Definition("editor"))
                .UseWorkflows();

            configure?.Invoke(builder);
        });

    private static async Task<Guid> RunAsync(TraconTestHost host, string? tenant)
    {
        using var save = new HttpRequestMessage(HttpMethod.Put, "/tracon/api/workflows/chain")
        {
            Content = JsonContent.Create(new WorkflowSaveRequest
            {
                Kind = WorkflowKind.Sequential,
                AgentNames = ["writer", "editor"],
            }),
        };

        using (var saved = await SendAsync(host, save, tenant))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var run = new HttpRequestMessage(HttpMethod.Post, "/tracon/api/workflows/chain/run")
        {
            Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = "hello" }),
        };

        using var response = await SendAsync(host, run, tenant);
        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync());

        // 'done' is what says every super-step, and so every checkpoint, was written.
        frames[^1].Event.ShouldBe("done");

        return JsonDocument.Parse(frames[0].Data).RootElement.GetProperty("runId").GetGuid();
    }

    private static async Task<HttpResponseMessage> ListAsync(TraconTestHost host, Guid runId, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/tracon/api/workflows/runs/{runId}/checkpoints");

        return await SendAsync(host, request, tenant);
    }

    private static Task<HttpResponseMessage> SendAsync(TraconTestHost host, HttpRequestMessage request, string? tenant)
    {
        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        return host.Client.SendAsync(request);
    }
}
