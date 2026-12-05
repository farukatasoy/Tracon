# Tracon.Testing

Helpers that let a consumer building an agent on Tracon test their own
agent **without calling a real model**: a non-networked model provider, an
in-memory host fixture, and assertions on run records.

The package binds to **no test framework** (xunit, NUnit, MSTest, Shouldly,
FluentAssertions). It throws `TraconAssertionException` when an assertion
fails; every framework counts that as a failure.

## Setup

```bash
dotnet add package Tracon.Testing --prerelease
```

**The meta package (`Tracon`) does not reference this package.**
`Tracon.Testing` is referenced only from your test project, not from your
production application.

## Quick start

```csharp
[Fact]
public async Task Tool_is_called_when_order_status_is_asked()
{
    var provider = new FakeModelProvider()
        .CallsTool("get_order_status", new { orderId = "ORD-7" })
        .EchoesUserMessage();

    await using var host = await TraconTestHost.StartAsync(options =>
    {
        options.ModelProvider = provider;
        options.ConfigureTracon = builder => builder
            .AddToolsFrom(typeof(OrderTools))
            .AddAgent(new AgentDefinition
            {
                Name = "support",
                Instructions = "Give a short answer.",
                Model = new ModelBinding { Provider = provider.Name, Model = "fake-model" },
                ToolNames = ["get_order_status"],
                Origin = AgentDefinitionOrigin.Code,
            });
    });

    var run = await host.RunAsync("support", "Where is ORD-7?");

    run.ShouldHaveCompleted()
       .ShouldHaveCalledTool("get_order_status", times: 1)
       .ShouldHaveOutputContaining("Echo:");
}
```

## `FakeModelProvider`

Each model has its own **ordered response queue**. A call pops the next step
in the queue; once the queue is drained, every subsequent call returns the
default behavior (a fixed text, or the echo of the last user message via
`EchoesUserMessage()`). This is **lasting** for the provider's lifetime: it
does not infer "which tool was already called" by scanning message history.

```csharp
// Default queue: simple scenarios using a single model.
var provider = new FakeModelProvider()
    .RespondsWith("first response", "second response")
    .EchoesUserMessage();          // once the queue is drained

// Per-model queue: different models of the same provider (e.g. a router
// and the sub-agent it hands off to) must behave INDEPENDENTLY.
var routing = new FakeModelProvider()
    .ForModel("router-model", cfg => cfg
        .CallsTool("background_agents_start_task", new { agentName = "researcher" })
        .CallsTool("background_agents_wait_for_first_completion", new { taskIds = new[] { 1 } })
        .EchoesUserMessage())
    .ForModel("researcher-model", cfg => cfg
        .RespondsWith("research complete"));
```

A turn that asks for a tool is a model call like any other: it spends tokens, and the
run's token budget, usage and cost read them from the turn. Give the turn its usage the
way you give a text turn its usage, and a test of the budget goes through the path a real
provider takes — no tool has to charge the tree from its own body:

```csharp
var spending = new FakeModelProvider()
    // The turn that asks for the tool reports 400 input and 100 output tokens.
    .CallsTool("get_order_status", new { orderId = "ORD-7" }, inputTokens: 400, outputTokens: 100)
    .RespondsWith("Shipped.", inputTokens: 10, outputTokens: 5);

// Several calls in one turn: the usage is reported once for the turn.
var parallel = new FakeModelProvider()
    .CallsTools(inputTokens: 40, outputTokens: 20,
        ("lookup_order", new { orderId = "ORD-7" }),
        ("lookup_customer", null))
    .EchoesLastToolResult("Done: ");
```

With the run tree's token ceiling (`Tracon:AgentGraph:MaxTotalTokens`) set to 500, the
first provider's tool turn alone spends it (500 tokens), so the tool does not start and the
run ends `Failed` with error type `run_budget_exceeded`.

## `TraconTestHost`

Built on `WebApplication.CreateSlimBuilder()` + `UseTestServer()` —
`Microsoft.AspNetCore.Mvc.Testing`'s `WebApplicationFactory<T>` is **not
used**, because it requires an entry-point assembly and locks the consumer
into a hosting model. In-memory stores are a first-class implementation
, so the host needs no database.

```csharp
await using var host = await TraconTestHost.StartAsync(options =>
{
    options.ModelProvider = new FakeModelProvider().EchoesUserMessage();
    options.ConfigureTracon = builder => builder.AddAgent(...);
});

// Raw HTTP access is also possible:
using var response = await host.Client.GetAsync("/tracon/api/agents");
```

`host.StopAsync()` stops the host the way a deployment stops a process and keeps
`host.Services` readable. A queued workflow run the stop cuts off is recorded
`Canceled` with the error type `interrupted` and no cancellation request, the
record a run event sink reads to tell a stopped host from a cancel.

## Your tool must not expect a dependency from DI

`AIFunctionArguments.Services` is **empty** in MAF's run pipeline
(`Microsoft.Extensions.AI.EmptyServiceProvider`). If a tool needs a
dependency, that dependency is taken **at setup time**:

```csharp
// WRONG: resolving from arguments.Services inside the tool body returns
// null at run time.
public static class OrderTools
{
    [TraconTool]
    public static string GetOrderStatus(string orderId, AIFunctionArguments arguments)
    {
        var repo = arguments.Services!.GetRequiredService<IOrderRepository>(); // null
        ...
    }
}

// CORRECT: the dependency is taken in the constructor, the tool is
// registered through a factory.
public sealed class OrderTools(IOrderRepository repository)
{
    public string GetOrderStatus(string orderId) => repository.Find(orderId);
}

tracon.AddTool(provider =>
{
    var tools = new OrderTools(provider.GetRequiredService<IOrderRepository>());
    return AIFunctionFactory.Create(tools.GetOrderStatus, "get_order_status");
});
```

This trap was measured: an isolated probe program did not
prove the real pipeline. `TraconTestHost` builds the real pipeline, not a
separate probe — so this failure shows up in tests the exact same way.

## `RunAssertions`

```csharp
run.ShouldHaveCompleted();
run.ShouldHaveCalledTool("refund_order");
run.ShouldHaveCalledTool("refund_order", times: 1);
run.ShouldNotHaveCalledTool("delete_account");
run.ShouldHaveFailedWith("content_filtered");
run.ShouldHaveOutputContaining("refunded");
```

Streaming runs are covered too: `run_events` fills in on the streaming path as
well, no separate type is needed.

A run your own host recorded (an application test host with Tracon added) is read
with `RunAssertions.ForRunAsync(services, runId, tenantId)` and takes the same
assertions. Pass the run's tenant when it is not the ambient one.

## Dependencies

The package depends on `Tracon.Core` and `Tracon.AspNetCore`; the
in-memory host fixture needs the package that builds the endpoints.
`Tracon.AspNetCore` is the only package that carries prerelease MAF
packages; since `Tracon.Testing` depends on it, it inherits those
prerelease dependencies **transitively**. This is acceptable — the test
package is **not** in the production dependency graph.

The package takes **no test framework** dependency.

## Links

- Guide: <https://tracon.dev/guides/testing/>
- Capability map: <https://tracon.dev/capabilities/>
- API reference: <https://tracon.dev/api/>

Licence: MIT. The text ships in the package as LICENSE.md.
Details: <https://tracon.dev/reference/licensing/>
