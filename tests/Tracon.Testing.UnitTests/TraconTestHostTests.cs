using System.Net;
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
