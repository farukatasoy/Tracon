using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A queued run (<c>Prefer: respond-async</c>) whose call to an approval-required tool the tool chain would refuse does not
/// close <c>AwaitingApproval</c> and leaves nothing in the inbox: the approval inbox is a list of questions a person can
/// answer, and a call that cannot run is not one.
/// </summary>
public sealed class ApprovalPreCheckQueuedTests
{
    private const string AgentName = "queued-precheck-agent";
    private const string Cancel = "cancel_order";
    private const string Refusal = "Not authorized to cancel orders.";

    private static readonly Uri Run = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);
    private static readonly Uri PendingApprovals = new("/tracon/api/approvals/pending", UriKind.Relative);

    [Fact]
    public async Task A_refused_call_completes_the_run_and_writes_no_pending_approval()
    {
        var bodies = 0;
        var model = Model();

        await using var host = await StartAsync(
            model,
            () => Interlocked.Increment(ref bodies),
            services => services.AddSingleton<IToolAuthorizationHandler>(new Handler(ToolAuthorizationResult.Deny(Refusal))));

        var runId = await QueueAsync(host, "queued-refused");

        (await host.WaitForRunStatusAsync(runId, "Completed")).ShouldBe("Completed");

        using var pending = await host.Client.GetAsync(PendingApprovals, TestContext.Current.CancellationToken);

        (await TraconTestHost.ReadJsonAsync(pending)).EnumerateArray().ShouldBeEmpty("the inbox holds nothing for a call that cannot run");
        Volatile.Read(ref bodies).ShouldBe(0);

        model.Requests[^1].Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .Select(static result => result.Result?.ToString())
            .ShouldBe([Refusal]);
    }

    [Fact]
    public async Task A_call_that_passes_closes_awaiting_approval_and_is_listed_as_before()
    {
        var bodies = 0;

        await using var host = await StartAsync(
            Model(),
            () => Interlocked.Increment(ref bodies),
            services => services.AddSingleton<IToolAuthorizationHandler>(new Handler(ToolAuthorizationResult.Allow())));

        var runId = await QueueAsync(host, "queued-allowed");

        (await host.WaitForRunStatusAsync(runId, "AwaitingApproval")).ShouldBe("AwaitingApproval");

        using var pending = await host.Client.GetAsync(PendingApprovals, TestContext.Current.CancellationToken);
        var listed = (await TraconTestHost.ReadJsonAsync(pending)).EnumerateArray().ShouldHaveSingleItem();

        listed.GetProperty("toolName").GetString().ShouldBe(Cancel);
        Volatile.Read(ref bodies).ShouldBe(0);
    }

    private static FakeModelProvider Model()
        => new FakeModelProvider("queued-precheck-model")
            .CallsTool(Cancel, new { orderId = "ORD-7" })
            .EchoesLastToolResult();

    private static Task<TraconTestHost> StartAsync(FakeModelProvider model, Action body, Action<IServiceCollection> configureServices)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder
                    .AddModelProvider(model)
                    .AddTool(
                        (Func<string, string>)(orderId =>
                        {
                            body();

                            return $"{orderId} canceled.";
                        }),
                        name: Cancel,
                        description: "Cancels an order.",
                        configure: static options => options.RequiresApproval = true)
                    .AddAgent(new AgentDefinition
                    {
                        Name = AgentName,
                        Instructions = "Give a short answer.",
                        Model = new ModelBinding { Provider = "queued-precheck-model", Model = "queued-1" },
                        ToolNames = [Cancel],
                    });
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: configureServices);

    private static async Task<Guid> QueueAsync(TraconTestHost host, string session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Run)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "cancel the order", SessionId = session }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    private sealed class Handler(ToolAuthorizationResult answer) : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(answer);
    }
}
