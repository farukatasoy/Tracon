using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Tracon.Testing;

namespace Tracon.Testing.UnitTests;

public sealed class TraconTestHostTests
{
    [Fact]
    public async Task Default_setup_starts_without_any_extra_configuration()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var response = await host.Client.GetAsync("/tracon/api/meta");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Responds_from_a_different_prefix_when_one_is_given()
    {
        await using var host = await TraconTestHost.StartAsync(options => options.Prefix = "/panel");

        using var response = await host.Client.GetAsync("/panel/api/meta");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DisposeAsync_stops_the_application()
    {
        var host = await TraconTestHost.StartAsync();
        var client = host.Client;

        await host.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(() => client.GetAsync("/tracon/api/meta"));
    }

    [Fact]
    public async Task RunAsync_runs_a_registered_agent_and_returns_its_record()
    {
        await using var host = await TraconTestHost.StartAsync(options =>
        {
            options.ModelProvider = new FakeModelProvider().EchoesUserMessage();
            options.ConfigureTracon = builder => builder.AddAgent(new AgentDefinition
            {
                Name = "assistant",
                Instructions = "Give a short answer.",
                Model = new ModelBinding { Provider = options.ModelProvider.Name, Model = "fake-model" },
                Origin = AgentDefinitionOrigin.Code,
            });
        });

        var run = await host.RunAsync("assistant", "hello");

        run.ShouldHaveCompleted();
        run.Record.AgentName.ShouldBe("assistant");
    }

    [Fact]
    public async Task ForRunAsync_reads_a_run_from_the_hosts_services_outside_the_test_host()
    {
        await using var host = await StartWithAgentAsync();

        var run = await host.RunAsync("assistant", "hello");

        // What an application's own test host does: it has the services and a run id, not a TraconTestHost.
        var read = await RunAssertions.ForRunAsync(host.Services, run.Record.Id, cancellationToken: TestContext.Current.CancellationToken);

        read.ShouldHaveCompleted().ShouldHaveOutputContaining("hello");
        read.Record.Id.ShouldBe(run.Record.Id);
        read.Events.Count.ShouldBe(run.Events.Count);

        var inItsTenant = await RunAssertions.ForRunAsync(
            host.Services,
            run.Record.Id,
            run.Record.TenantId,
            TestContext.Current.CancellationToken);
        inItsTenant.Events.Count.ShouldBe(run.Events.Count);
    }

    [Fact]
    public async Task ForRunAsync_names_the_tenant_when_the_run_is_not_found()
    {
        await using var host = await StartWithAgentAsync();

        var run = await host.RunAsync("assistant", "hello");

        var elsewhere = await Should.ThrowAsync<TraconAssertionException>(async () =>
            await RunAssertions.ForRunAsync(host.Services, run.Record.Id, "another-tenant", TestContext.Current.CancellationToken));
        elsewhere.Message.ShouldContain("another-tenant", Case.Sensitive);

        var missing = await Should.ThrowAsync<TraconAssertionException>(async () =>
            await RunAssertions.ForRunAsync(host.Services, Guid.NewGuid(), cancellationToken: TestContext.Current.CancellationToken));
        missing.Message.ShouldContain("ambient tenant", Case.Sensitive);
    }

    [Fact]
    public async Task ForRunAsync_reads_the_events_and_tool_calls_of_a_run_in_the_tenant_it_is_given()
    {
        var model = new FakeModelProvider().CallsTool("lookup").RespondsWith("done");

        await using var host = await TraconTestHost.StartAsync(options =>
        {
            options.ModelProvider = model;
            options.ConfigureTracon = builder => builder
                .AddTool(AIFunctionFactory.Create(static () => "found", "lookup", "Looks the answer up."))
                .AddAgent(new AgentDefinition
                {
                    Name = "assistant",
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding { Provider = model.Name, Model = "fake-model" },
                    ToolNames = ["lookup"],
                    Origin = AgentDefinitionOrigin.Code,
                })
                .UseTenancy(static tenancy =>
                {
                    tenancy.Enabled = true;
                    tenancy.AllowHeaderResolution = true;
                });
        });

        // A run of another tenant than the test thread's: what a multi-tenant application's own test starts.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tracon/api/agents/assistant/run")
        {
            Content = JsonContent.Create(new { message = "hello" }),
        };
        request.Headers.Add("X-Tracon-Tenant", "acme");
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        const string RunIdField = "\"runId\":\"";
        var runId = Guid.Parse(body.AsSpan(body.IndexOf(RunIdField, StringComparison.Ordinal) + RunIdField.Length, 36));

        var run = await RunAssertions.ForRunAsync(host.Services, runId, "acme", TestContext.Current.CancellationToken);

        run.Record.TenantId.ShouldBe("acme");
        run.ShouldHaveCompleted().ShouldHaveCalledTool("lookup", times: 1);
        run.Events.ShouldNotBeEmpty();

        await Should.ThrowAsync<TraconAssertionException>(async () =>
            await RunAssertions.ForRunAsync(host.Services, runId, cancellationToken: TestContext.Current.CancellationToken));
    }

    private static ValueTask<TraconTestHost> StartWithAgentAsync()
        => TraconTestHost.StartAsync(options =>
        {
            options.ModelProvider = new FakeModelProvider().EchoesUserMessage();
            options.ConfigureTracon = builder => builder.AddAgent(new AgentDefinition
            {
                Name = "assistant",
                Instructions = "Give a short answer.",
                Model = new ModelBinding { Provider = options.ModelProvider.Name, Model = "fake-model" },
                Origin = AgentDefinitionOrigin.Code,
            });
        });
}
