using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A remote skill whose content pin no longer matches is refused on every run, and the audit trail holds one line
/// an hour for it; the metric counts every refusal.
/// </summary>
public sealed class McpSkillRejectionAuditTests
{
    private const string Model = "skill-client-model";
    private const string Agent = "support";
    private const int Runs = 10;

    [Fact]
    public async Task Ten_runs_of_a_stale_pin_write_one_line_and_count_ten_refusals()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Refunds are paid within 14 days.");
        using var meterFactory = new TestMeterFactory();
        using var measured = new MetricCollector(meterFactory.Meter);
        var model = new FakeModelProvider(Model).RespondsWith("done");

        await using var host = await StartAsync(server.Endpoint, model, meterFactory);
        await SaveAsync(host, pin: new string('0', 64));

        for (var run = 0; run < Runs; run++)
        {
            await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = $"run-{run}" });
        }

        var (entity, reason) = (await McpSkillClientHost.RejectionsAsync(host)).ShouldHaveSingleItem();
        entity.ShouldBe("remote/refunds");
        reason.ShouldContain("pinned", Case.Sensitive);

        var refusals = measured.Snapshot(TraconDiagnostics.McpSkillRejectionCounterName);
        refusals.Sum(static measurement => measurement.Value).ShouldBe(Runs);
        refusals.ShouldAllBe(static measurement => measurement.Tags.Count == 1
            && (string?)measurement.Tags[TraconDiagnostics.Tags.McpServerName] == "remote");

        // The skill was refused every time: no run was offered it.
        model.Requests.Count.ShouldBe(Runs);
        model.Requests.ShouldAllBe(static request =>
            !(request.Options!.Instructions ?? string.Empty).Contains(SkillMcpServer.Description("refunds"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_next_hour_writes_another_line()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Rules.");
        var clock = new ManualClock();
        var model = new FakeModelProvider(Model).RespondsWith("done");

        await using var host = await StartAsync(server.Endpoint, model, clock: clock);
        await SaveAsync(host, pin: new string('0', 64));

        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "first" });
        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "second" });
        clock.Advance(TimeSpan.FromHours(1));
        await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "third" });

        (await McpSkillClientHost.RejectionsAsync(host)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Another_tenants_same_refusal_gets_its_own_line()
    {
        await using var server = await SkillMcpServer.StartAsync();
        server.Publish("refunds", "Rules.");
        var model = new FakeModelProvider(Model).RespondsWith("done");

        await using var host = await McpSkillClientHost.StartAsync(
            [("tenant-a", server.Endpoint), ("tenant-b", server.Endpoint)],
            builder =>
            {
                builder.AddModelProvider(model);
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });
            });

        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            await SaveAsync(host, pin: new string('0', 64), tenant);
            await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = tenant }, tenant);
            await McpSkillClientHost.RunAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = tenant + "-again" }, tenant);
        }

        (await McpSkillClientHost.RejectionsAsync(host, "tenant-a")).ShouldHaveSingleItem();
        (await McpSkillClientHost.RejectionsAsync(host, "tenant-b")).ShouldHaveSingleItem();
    }

    private static Task<TraconTestHost> StartAsync(
        Uri endpoint,
        FakeModelProvider model,
        TestMeterFactory? meterFactory = null,
        TimeProvider? clock = null)
        => McpSkillClientHost.StartAsync(
            [("default", endpoint)],
            builder => builder.AddModelProvider(model),
            services =>
            {
                if (meterFactory is not null)
                {
                    services.AddSingleton<IMeterFactory>(meterFactory);
                }

                if (clock is not null)
                {
                    services.AddSingleton(clock);
                }
            });

    private static async Task SaveAsync(TraconTestHost host, string pin, string? tenant = null)
        => (await McpSkillClientHost.SaveAsync(
                host,
                McpSkillClientHost.Agent(Agent, Model, McpSkillClientHost.Reference("refunds", pin)),
                tenant))
            .Status.ShouldBe(System.Net.HttpStatusCode.Created);
}
