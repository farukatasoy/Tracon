using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An MCP tool call runs the agent inside the application's own tenant scope, opened for the caller's tenant, even when the
/// call outlives the request that started it.
/// </summary>
/// <remarks>
/// <para>
/// A task-mode call returns its task id at once and runs the agent on a background task with no request. Tracon opened its
/// own ambient tenant there, but not the application's: an application that keeps the request's tenant on the request
/// (and opens an override only through <see cref="IHostTenantScope"/>) had its tools read no tenant once the request ended.
/// </para>
/// </remarks>
public sealed class McpHostTenantScopeTests
{
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string AgentName = "tenant-agent";
    private const string ToolName = "tracon_tenant-agent";

    [Fact]
    public async Task An_mcp_task_reads_the_callers_host_tenant_after_the_request_ended()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);

        await using var host = await StartAsync(probe, model);
        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");

        var taskId = await CallAsTaskAsync(client, "from acme");

        await WaitUntil.TrueAsync(() => model.Calls == 1);
        await model.RequestsGoneAsync();
        model.Open();

        await FinishAsync(client, taskId);

        model.Reads["from acme"].ShouldBe("acme", "a tool of a task reads the tenant of the caller that started it");
        await WaitUntil.TrueAsync(() => probe.Begins == 1 && probe.Disposes == 1, "the call to close the scope it opened");
    }

    [Fact]
    public async Task Two_mcp_tasks_of_two_tenants_each_read_their_own_host_tenant()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);

        await using var host = await StartAsync(probe, model);
        await using var acme = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");
        await using var globex = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "globex");

        var acmeTask = await CallAsTaskAsync(acme, "from acme");
        var globexTask = await CallAsTaskAsync(globex, "from globex");

        await WaitUntil.TrueAsync(() => model.Calls == 2);
        await model.RequestsGoneAsync();
        model.Open();

        await FinishAsync(acme, acmeTask);
        await FinishAsync(globex, globexTask);

        model.Reads["from acme"].ShouldBe("acme");
        model.Reads["from globex"].ShouldBe("globex");
    }

    [Fact]
    public async Task An_async_local_host_reads_the_same_tenant_with_the_extra_scope()
    {
        var probe = new HostTenantProbe(HostTenantShape.AsyncLocal, TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);

        await using var host = await StartAsync(probe, model);
        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");

        var taskId = await CallAsTaskAsync(client, "from acme");

        await WaitUntil.TrueAsync(() => model.Calls == 1);
        await model.RequestsGoneAsync();
        model.Open();

        await FinishAsync(client, taskId);

        model.Reads["from acme"].ShouldBe("acme");
    }

    [Fact]
    public async Task A_host_scope_that_cannot_open_fails_the_mcp_call_without_running_the_agent()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader) { ThrowOnBegin = true };
        var model = new HostTenantReadingModelProvider(probe);

        await using var host = await StartAsync(probe, model);
        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");

        var taskId = await CallAsTaskAsync(client, "from acme");
        var final = await FinishAsync(client, taskId);

        var result = JsonSerializer.Deserialize<CallToolResult>(final.ShouldBeOfType<CompletedTaskResult>().Result, McpJsonUtilities.DefaultOptions)!;

        result.IsError.ShouldBe(true);
        var text = result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text;
        text.ShouldContain("tenant scope could not be opened", Case.Sensitive);
        text.ShouldNotContain("private-host-detail", Case.Sensitive, "the application's exception is logged, never returned");
        model.Calls.ShouldBe(0, "no agent runs outside the application's tenant");

        RunRecord run;

        using (AmbientTenantScope.Begin("acme"))
        {
            run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(Guid.Parse(taskId), TestContext.Current.CancellationToken)).ShouldNotBeNull();
        }

        run.Status.ShouldNotBe(RunStatus.Queued, "the task's row does not stay open");
        run.Status.ShouldNotBe(RunStatus.Running);
    }

    [Fact]
    public async Task A_host_scope_that_cannot_close_is_logged_and_changes_nothing()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader) { ThrowOnDispose = true };
        var model = new HostTenantReadingModelProvider(probe);
        model.Open();

        await using var host = await StartAsync(probe, model);
        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");

        var taskId = await CallAsTaskAsync(client, "from acme");
        var final = await FinishAsync(client, taskId);

        var result = JsonSerializer.Deserialize<CallToolResult>(final.ShouldBeOfType<CompletedTaskResult>().Result, McpJsonUtilities.DefaultOptions)!;

        (result.IsError ?? false).ShouldBeFalse();
        result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text.ShouldBe("read: from acme");
        // The task reads Completed once the result is stored; the scope closes after it, as the handler returns.
        await WaitUntil.TrueAsync(() => probe.Disposes == 1, "the call to close the scope it opened");
        // The probe counts the call before it throws, and the line is written after the throw.
        await WaitUntil.TrueAsync(
            () => host.Logs.Entries.Any(static entry => entry.StartsWith("Error", StringComparison.Ordinal)
                && entry.Contains("could not be closed", StringComparison.Ordinal)),
            "the error line of the scope that could not close");
    }

    [Fact]
    public async Task A_cancelled_mcp_task_closes_the_host_scope()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);

        await using var host = await StartAsync(probe, model);
        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");

        var taskId = await CallAsTaskAsync(client, "from acme");

        await WaitUntil.TrueAsync(() => model.Calls == 1);
        await client.CancelTaskAsync(taskId);

        await WaitUntil.TrueAsync(() => probe.Begins == 1 && probe.Disposes == 1, "the cancelled task to close the scope it opened");
    }

    [Fact]
    public async Task A_synchronous_mcp_call_opens_the_host_scope_inside_the_one_its_request_opened()
    {
        var probe = new HostTenantProbe(HostTenantShape.AsyncLocal, TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);
        model.Open();

        await using var host = await StartAsync(probe, model, enableTasks: false);
        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");

        var outcome = await client.CallToolAsTaskAsync(
            new CallToolRequestParams { Name = ToolName, Arguments = Arguments("from acme") },
            cancellationToken: TestContext.Current.CancellationToken);

        outcome.IsTask.ShouldBeFalse();
        (outcome.Result.ShouldNotBeNull().IsError ?? false).ShouldBeFalse();
        model.Reads["from acme"].ShouldBe("acme");
        await WaitUntil.TrueAsync(() => probe.Begins == 1 && probe.Disposes == 1, "the call to close the scope it opened");
    }

    [Fact]
    public async Task A_synchronous_mcp_call_whose_host_scope_cannot_open_fails_without_running_the_agent()
    {
        var probe = new HostTenantProbe(HostTenantShape.AsyncLocal, TenantHeader) { ThrowOnBegin = true };
        var model = new HostTenantReadingModelProvider(probe);
        model.Open();

        await using var host = await StartAsync(probe, model, enableTasks: false);
        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp", tenantHeader: "acme");

        var outcome = await client.CallToolAsTaskAsync(
            new CallToolRequestParams { Name = ToolName, Arguments = Arguments("from acme") },
            cancellationToken: TestContext.Current.CancellationToken);

        outcome.IsTask.ShouldBeFalse();
        outcome.Result.ShouldNotBeNull().IsError.ShouldBe(true);
        model.Calls.ShouldBe(0);
    }

    private static Task<TraconTestHost> StartAsync(HostTenantProbe probe, HostTenantReadingModelProvider model, bool enableTasks = true)
        => TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .AddModelProvider(model)
                .AddAgent(TestData.Definition(AgentName) with
                {
                    Model = new ModelBinding { Provider = HostTenantReadingModelProvider.ProviderName, Model = HostTenantReadingModelProvider.ModelName },
                })
                .UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                })
                .UseMcpServer(options =>
                {
                    options.ExposedAgents.Add(AgentName);
                    options.EnableTasks = enableTasks;
                }),
            configureServices: services =>
            {
                services.AddHttpContextAccessor();
                services.AddSingleton<IHostTenantScope>(probe);
            },
            configureApp: probe.Watch,
            configureAfterMap: static app => app.MapTraconMcpServer());

    private static async Task<string> CallAsTaskAsync(McpClient client, string message)
    {
        var outcome = await client.CallToolAsTaskAsync(
            new CallToolRequestParams { Name = ToolName, Arguments = Arguments(message) },
            cancellationToken: TestContext.Current.CancellationToken);

        outcome.IsTask.ShouldBeTrue();

        return outcome.TaskCreated!.TaskId;
    }

    private static Task<GetTaskResult> FinishAsync(McpClient client, string taskId)
        => WaitUntil.ValueAsync(
            () => client.GetTaskAsync(taskId, TestContext.Current.CancellationToken).AsTask(),
            static result => result is CompletedTaskResult or FailedTaskResult or CancelledTaskResult,
            "the task to end");

    private static Dictionary<string, JsonElement> Arguments(string message)
        => new(StringComparer.Ordinal) { ["message"] = JsonSerializer.SerializeToElement(message) };
}
