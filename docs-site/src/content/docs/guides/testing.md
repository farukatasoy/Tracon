---
title: Test agents without model calls
description: "Test agents without network model calls: the in-memory host, a scripted fake provider, recorded requests, and run assertions."
---

:::note[Preview packages]
Tracon is published as `1.0.0-preview.12`. Use `--prerelease` for discovery or
pin the exact version for reproducible builds.
:::

`Tracon.Testing` runs your agent through the real Tracon HTTP, catalog, tool,
recording, and streaming pipeline without a database or network model call. You
control the provider response, then assert against the recorded run model rather than
mocking internal services.

```mermaid
flowchart TD
    accTitle: What each test level proves
    accDescr: FakeModelProvider scripts the model turn, TraconTestHost runs the real HTTP, catalog, tool, recording, and streaming pipeline over in-memory stores, and RunAssertions reads the recorded run. Live providers and SQL behaviour are outside this host and need their own tests.
    FAKE["FakeModelProvider<br/>scripted model turns"] --> HOST["TraconTestHost<br/>real pipeline, in-memory stores"]
    HOST --> ASSERT["RunAssertions<br/>read the recorded run"]
    HOST -.->|not proved| LIVE["A live provider:<br/>instructions · features · token counts · tool schema"]
    HOST -.->|not proved| SQL["SQL behaviour:<br/>migrations · transactions · leases · collation"]
    LIVE --> SMOKE["Per-provider smoke tests"]
    SQL --> INTEG["Integration tests against a real store"]
```

Add it to the test project only:

```bash
dotnet add package Tracon.Testing --prerelease
```

The meta package does not include it. The package targets .NET 10, has no Native AOT
promise, and does not depend on xUnit, NUnit, MSTest, Shouldly, or FluentAssertions.

## Test a complete tool loop

This xUnit example scripts one tool call and then makes the final model response
depend on the real tool result:

```csharp
using Tracon;
using Tracon.Testing;

public sealed class SupportAgentTests
{
    [Fact]
    public async Task Order_status_comes_from_the_registered_tool()
    {
        var provider = new FakeModelProvider()
            .CallsTool("get_order_status", new { orderId = "ORD-7" })
            .EchoesLastToolResult("Agent: ");

        await using var host = await TraconTestHost.StartAsync(options =>
        {
            options.ModelProvider = provider;
            options.ConfigureTracon = tracon => tracon
                .AddToolsFrom(typeof(OrderTools))
                .AddAgent(new AgentDefinition
                {
                    Name = "support",
                    Instructions = "Give a short, factual order status.",
                    Model = new ModelBinding
                    {
                        Provider = provider.Name,
                        Model = "fake-model",
                    },
                    ToolNames = ["get_order_status"],
                    Origin = AgentDefinitionOrigin.Code,
                });
        });

        var run = await host.RunAsync("support", "Where is ORD-7?");

        run.ShouldHaveCompleted()
            .ShouldHaveCalledTool("get_order_status", times: 1)
            .ShouldHaveOutputContaining("Order ORD-7 has shipped.");
    }

    private static class OrderTools
    {
        [TraconTool(
            "get_order_status",
            "Returns the current shipping status of an order.")]
        public static string GetOrderStatus(string orderId)
            => $"Order {orderId} has shipped.";
    }
}
```

`RunAsync()` posts to the real management run endpoint, drains its SSE stream, reads
the final run record and events, and returns `RunAssertions`. A missing agent, rejected
request, missing run frame, or missing run record throws
`TraconAssertionException` with the observed response.

## Script deterministic model behavior

Each model has an ordered response queue. Each provider call consumes one step:

```csharp
var provider = new FakeModelProvider()
    .RespondsWith(
        "First model response",
        "Second model response")
    .EchoesUserMessage();
```

After the two fixed responses are consumed, every later call echoes the latest user
message. The fallback lasts for the lifetime of that provider. If you do not select a
fallback, the lasting fallback text is `fake response`.

Available scripts are:

| Method | Behavior |
|---|---|
| `RespondsWith(params string[])` | Enqueues fixed text responses |
| `RespondsWith(text, inputTokens, outputTokens)` | Enqueues text with reported usage for cost and metric tests |
| `CallsTool(name, arguments)` | Enqueues one model-requested tool call |
| `CallsTool(name, arguments, inputTokens, outputTokens)` | Enqueues a tool call whose turn reports its token usage, for budget, cost and metric tests |
| `CallsTools(params calls)` | Enqueues one turn that asks for several tools at once |
| `CallsTools(inputTokens, outputTokens, params calls)` | The same turn, reporting its token usage once |
| `EchoesUserMessage()` | Uses the latest user message after the queue drains |
| `EchoesLastToolResult(prefix, ...)` | Uses the latest real tool result after the queue drains |
| `ForModel(modelId, configure)` | Gives one model an independent queue and fallback |
| `WithModel(ModelDescriptor)` | Advertises an explicit model descriptor |

Use separate queues when an agent graph selects more than one model:

```csharp
var provider = new FakeModelProvider()
    .ForModel("router", script => script
        .CallsTool("background_agents_start_task", new { agentName = "researcher" })
        .RespondsWith("Routing complete."))
    .ForModel("researcher", script => script
        .RespondsWith("Research complete.", inputTokens: 120, outputTokens: 24));
```

`ForModel()` also advertises that model when it is not already in `Models`. The
default provider is named `fake`. Without explicit models, it advertises
`fake-model` with an 8,192-token context window and a 1,024-token output limit.

## Inspect what reached the provider

`Requests` is ordered oldest to newest and records the actual messages, chat options,
tool definitions, and streaming mode that reached the fake:

```csharp
Assert.Equal(2, provider.Requests.Count); // tool request, then final response

var firstRequest = provider.Requests[0];
Assert.True(firstRequest.IsStreaming);
Assert.Contains(firstRequest.Messages, message =>
    message.Text?.Contains("Where is ORD-7?", StringComparison.Ordinal) == true);
Assert.Contains(firstRequest.Options?.Tools ?? [], tool =>
    tool.Name == "get_order_status");
```

A [hosted tool](/guides/hosted-tools/) reaches the fake as its tool object, for example a
`HostedWebSearchTool`, so a test can check the selection without a network call. The fake runs
every hosted kind; the provider table in [Model providers](/guides/model-providers/#hosted-tools)
applies to the shipped providers only.

Inspect recorded requests when a test must prove prompt history, model options, or
tool exposure. Assert run behavior for user-visible outcomes. Tests tied to every
internal message can become brittle when the framework changes harmless formatting.

## Use framework-neutral run assertions

`RunAssertions` exposes `Record`, ordered `Events`, and `ToolInvocations`. Its fluent
methods throw `TraconAssertionException` on a mismatch:

```csharp
run.ShouldHaveCompleted();
run.ShouldHaveFailed();
run.ShouldHaveFailedWith("content_blocked");
run.ShouldHaveCalledTool("refund_order");
run.ShouldHaveCalledTool("refund_order", times: 1);
run.ShouldNotHaveCalledTool("delete_account");
run.ShouldHaveOutputContaining("refunded");
```

`ShouldHaveOutputContaining()` uses a completed message when present. For an SSE run,
it joins message-delta events. The helper does not combine both forms and therefore
does not duplicate output.

Use the raw host when a scenario needs an endpoint the convenience method does not
cover:

```csharp
await using var host = await TraconTestHost.StartAsync(options =>
{
    options.Prefix = "/control";
    options.ModelProvider = new FakeModelProvider().EchoesUserMessage();
    options.ConfigureTracon = tracon => tracon.AddAgent(agent);
});

using var response = await host.Client.GetAsync("/control/api/agents");
response.EnsureSuccessStatusCode();
```

`host.Services` exposes the built service provider for assertions against public
stores and services.

### Assert a run your own host recorded

An application that already has its own test host (a `WebApplicationFactory` with Tracon added, and
`FakeModelProvider` registered there) reads a run with `RunAssertions.ForRunAsync` and gets the same assertions:

```csharp
using Tracon.Testing;

// services: your test host's services, for example a WebApplicationFactory's Services.
// runId: the run your test started, as its response named it.
static async Task AssertTheScriptWasSavedAsync(IServiceProvider services, Guid runId)
{
    var run = await RunAssertions.ForRunAsync(services, runId, tenantId: "acme");

    run.ShouldHaveCompleted().ShouldHaveCalledTool("save_script");
}
```

The run store reads in the ambient tenant, and a test thread outside a request usually has the default one or none.
Pass the run's tenant when it ran in another; a run that is not found there throws `TraconAssertionException` naming the
tenant. The record, the events and the tool calls are read once, when the call returns.

## Host defaults and limits

`TraconTestHostOptions` is the host's configuration: `Prefix` sets the mapped
path, `ModelProvider` swaps in your own fake, and `ConfigureServices`,
`ConfigureTracon`, and `ConfigureEndpoints` are the three hooks that let a test
reach the real registration chain.

| Host behavior | Default or limit |
|---|---|
| ASP.NET Core host | `WebApplication.CreateSlimBuilder()` with `UseTestServer()` |
| Persistence | In-memory stores; no database or migration |
| Route prefix | `/tracon` |
| Model provider | `new FakeModelProvider().EchoesUserMessage()` |
| External model traffic | None |
| Test framework dependency | None |
| Target framework | .NET 10 only |
| Native AOT | Not supported by the testing package |

`ConfigureServices` runs before `AddTracon()`. `ConfigureTracon` runs after
the fake provider is registered. `ConfigureEndpoints` changes `MapTracon()`
options. This order lets a test register its dependencies, then agents and tools,
then endpoint behavior without replacing the host.

## Test what a run does when the host stops

`host.StopAsync()` stops the host the way a deployment stops a process: the hosted services stop
and the job worker sees its stopping token. The stores stay readable until `DisposeAsync`. A queued
workflow run the stop cuts off closes `Canceled`, with the error type `interrupted` and no
cancellation request, which is the record a run event sink reads to tell a stopped host from a
cancel somebody asked for:

```csharp
public static class StoppedHostTests
{
    // A node that holds until the host stops it.
    public static ValueTask<TraconTestHost> StartAsync()
        => TraconTestHost.StartAsync(options => options.ConfigureTracon = tracon =>
        {
            tracon.UseWorkflows();
            tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>("hold", _ => async (messages, _, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return messages;
            });
        });

    // Save a workflow with the node, queue a run with `Prefer: respond-async`, wait until the node runs, then:
    public static async Task<RunRecord?> StopAndReadAsync(TraconTestHost host, Guid runId)
    {
        await host.StopAsync();

        // Status == Canceled, Error?.Type == TraconErrorTypes.Interrupted, CancelRequestedAt == null
        return await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId);
    }
}
```

Only the worker's own stop produces that record: a job handler called directly, with a
`JobContext` a test builds itself, has none of the worker's stop signals. In a host of your own,
start its hosted services, let the worker lease the job, and call `IHost.StopAsync`.

## Test a seam with the context Tracon passes it

A seam you write is called with a context object: the approval presenter gets a
`ToolApprovalContext`, a factory agent gets an `AgentFactoryContext`, a hosted tool factory gets a
`HostedToolContext`. Tracon builds the real one during a run. A unit test builds it with an object
initializer and calls your code directly, with no host and no store:

```csharp
using Tracon;
using Tracon.Testing;

public sealed class RefundApprovalPresenter : IToolApprovalPresenter
{
    public ValueTask<ToolApprovalPresentation?> PresentAsync(
        ToolApprovalContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(context.GetString("orderId") is { } orderId
            ? new ToolApprovalPresentation
            {
                EntityType = "order",
                EntityId = orderId,
                Message = $"Refund {context.GetNumber("amount"):0.00} on order {orderId}",
            }
            : null);
}

public static class SupportAgentFactory
{
    public static AIAgent Build(AgentFactoryContext context)
        => context.ChatClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = context.AgentName,
            ChatOptions = new ChatOptions { Instructions = "Give a short, factual order status." },
        });
}

public sealed class SeamTests
{
    [Fact]
    public async Task Approval_card_names_the_order_and_the_amount()
    {
        var presentation = await new RefundApprovalPresenter().PresentAsync(new ToolApprovalContext
        {
            TenantId = "contoso",
            ToolName = "issue_refund",
            Arguments = new Dictionary<string, object?> { ["orderId"] = "ORD-7", ["amount"] = 40 },
        });

        Assert.Equal("ORD-7", presentation?.EntityId);
        Assert.Equal("Refund 40.00 on order ORD-7", presentation?.Message);
    }

    [Fact]
    public async Task Factory_agent_answers_through_the_client_it_is_given()
    {
        var provider = new FakeModelProvider().RespondsWith("Order ORD-7 has shipped.");
        var model = new ModelBinding { Provider = provider.Name, Model = "fake-model" };

        var agent = SupportAgentFactory.Build(new AgentFactoryContext
        {
            AgentName = "support",
            Services = new ServiceCollection().BuildServiceProvider(),
            Model = model,
            ChatClient = provider.CreateChatClient(model),
        });

        var response = await agent.RunAsync("Where is ORD-7?");

        Assert.Equal("support", agent.Name);
        Assert.Equal("Order ORD-7 has shipped.", response.Text);
        Assert.Single(provider.Requests);
    }
}
```

`provider.CreateChatClient(model)` is the client a test passes as `ChatClient`. It answers from the
script and records each request, but it carries none of the model rings a run adds (budget,
fallback, content guards). The presenter test passes plain values in `Arguments`. A run passes
`JsonElement` values, and `GetString` and `GetNumber` read both. The hosted tool factory test is in
[Hosted tools](/guides/hosted-tools/#test-an-agent-that-uses-a-hosted-tool).

## Know what this test does not prove

The host proves Tracon integration with your definitions and code tools. It does
not prove that a live provider follows instructions, supports a requested model
feature, returns the same token counts, or accepts the same tool schema. Keep a small
separate smoke-test suite for each real provider and model you deploy.

The in-memory stores do not prove SQL migrations, transaction behavior, cross-process
leases, database collation, or provider-specific query behavior. Test those boundaries
against the real PostgreSQL, SQL Server, or SQLite package in integration tests.

:::caution[Production caveat]
Never reference `Tracon.Testing` from the production application. It transitively
depends on the ASP.NET Core test host, uses reflection for anonymous tool arguments,
and makes no AOT promise. A deterministic fake is a test oracle, not evidence of model
quality or production-provider compatibility.
:::

## The tool dependency trap

The Microsoft Agent Framework pipeline gives tool calls an empty
`AIFunctionArguments.Services`. A tool must not resolve its dependency inside the tool
method. Capture dependencies when the tool object or registration factory is built.
`ConfigureServices` can register the repository, but the tool registration must take
it from DI at setup time. The test host uses the real pipeline, so it exposes this
mistake instead of hiding it.

## Troubleshooting

| Symptom | Check |
|---|---|
| `RunAsync()` throws before assertions | Read the embedded status and body; confirm the agent name, provider/model binding, tool names, and endpoint policy |
| The second run returns an unexpected response | Script queues are consumed once; set the intended lasting fallback or create a fresh provider per test |
| Two models consume each other's steps | Give each binding a `ForModel()` queue and use the exact model ID |
| The tool never runs | Match `CallsTool()` and `ToolNames` to the registered `TraconTool` name, including case |
| A tool dependency is null | Capture it in the tool instance or registration factory; do not resolve it from `AIFunctionArguments.Services` |
| Output assertion misses text that appeared in the stream | Inspect `run.Events`; verify message-delta recording is enabled for the host scenario |
| Tests affect one another | Do not share a mutable `FakeModelProvider`; its queue and `Requests` last for its lifetime |
| SQL behavior passes in the host but fails in deployment | The host is intentionally in-memory; add a database integration test for that contract |
| A substitute of a Tracon store throws `ArgumentNullException` (`Parameter 'type'`) when you configure a member | Castle.Core 5.2.1 cannot proxy an interface member that has a default body, and NSubstitute (5.3.0 and 6.2.0 alike) fails inside it. Stores such as `IRunStore` add members with a default body (`ReadEventsOfRunsAsync`). Castle.Core 5.1.1, NSubstitute's own dependency, works; another package can lift it to 5.2.1. Pin 5.1.1 if your graph allows, or test against the real in-memory store `TraconTestHost` registers (`host.Services`) |
| Live provider behavior differs from the fake | Add a bounded provider smoke test; fake scripts do not evaluate instruction following or schema support |

## Read next

- [Your first agent](/getting-started/first-agent/) — the application these tests are written against
- [Runs and recording](/concepts/runs/) — the record a test reads to prove what happened
- [Write your own tool](/guides/write-your-own-tool/) — fuzz-test your own `IToolArgumentsValidator` or `IToolAuthorizationHandler` with `Tracon.Testing.Contracts.Xunit`
