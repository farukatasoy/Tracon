using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>The framework's own agent middleware, added with the decorator and extension doors.</summary>
public sealed partial class EscapeHatchAgentTests
{
    // --- AIAgentBuilder.UseLogging in a decorator ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_framework_logging_agent_in_a_decorator_logs_the_run_and_leaves_the_run_events_as_they_are(bool buffered)
    {
        var plain = await RunWithToolAsync(buffered, static _ => { });
        var logged = await RunWithToolAsync(buffered, static builder => builder.AddAgentDecorator<LoggingDecorator>());

        logged.EventTypes.ShouldBe(plain.EventTypes);
        logged.EventTypes.ShouldContain(RunEventType.ToolInvoked);
        logged.Status.ShouldBe(RunStatus.Completed);

        var invoked = buffered ? "RunAsync invoked" : "RunStreamingAsync invoked";
        logged.LoggingLines.ShouldContain(line => line.Contains(invoked, StringComparison.Ordinal));
        plain.LoggingLines.ShouldBeEmpty();
    }

    // --- FunctionInvocationContextExtensions.WrapWithPendingMiddleware in an extension's middleware ---

    /// <summary>
    /// A function middleware that replaces the function of a call keeps the middleware that runs inside it only when it
    /// wraps the replacement with <c>WrapWithPendingMiddleware</c>. Either way the replacement runs in place of the
    /// registered tool and the run records one call.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_replaced_function_passes_the_inner_middleware_only_when_it_is_wrapped(bool wrap, int seenByTheInner)
    {
        var originalCalls = 0;
        var replacementCalls = 0;
        var inner = new List<string>();
        var replacement = AIFunctionFactory.Create(
            () =>
            {
                Interlocked.Increment(ref replacementCalls);
                return "from the replacement";
            },
            "lookup");
        var model = new FakeModelProvider(ProviderName).CallsTool("lookup").EchoesLastToolResult();

        await using var host = await StartAsync(
            model,
            builder => builder
                .AddTool(
                    (Func<string>)(() =>
                    {
                        Interlocked.Increment(ref originalCalls);
                        return "from the original";
                    }),
                    name: "lookup")
                .AddAgentExtension("rewrap", context => context.Use(agent => ReplacingFunction(agent, replacement, wrap, inner)))
                .AddAgent(Definition() with { ToolNames = ["lookup"], ExtensionNames = ["rewrap"] }));

        using var response = await PostRunAsync(host, new AgentRunRequest { Message = "look it up" });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        replacementCalls.ShouldBe(1);
        originalCalls.ShouldBe(0);
        inner.Count.ShouldBe(seenByTheInner);
        model.Requests[^1].Messages
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .ShouldHaveSingleItem()
            .Result!.ToString().ShouldBe("from the replacement");

        var run = (await RunsAsync(host)).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);

        var store = host.Services.GetRequiredService<IRunStore>();
        var row = (await store.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        row.ToolName.ShouldBe("lookup");
        row.Succeeded.ShouldBeTrue();

        var events = await OutputTruncationTests.EventsAsync(host, run.Id);
        events.Count(static e => e.Type == RunEventType.ToolInvoking).ShouldBe(1);
        events.Count(static e => e.Type == RunEventType.ToolInvoked).ShouldBe(1);
    }

    /// <summary>
    /// The framework runs the function middleware registered last first, so the replacing one, registered second, runs
    /// outside the recording one.
    /// </summary>
    private static AIAgent ReplacingFunction(AIAgent agent, AIFunction replacement, bool wrap, List<string> inner)
        => agent.AsBuilder()
            .Use(async (_, context, next, cancellationToken) =>
            {
                lock (inner)
                {
                    inner.Add(context.Function.Name);
                }

                return await next(context, cancellationToken).ConfigureAwait(false);
            })
            .Use(async (_, context, next, cancellationToken) =>
            {
                // MAAI001: the wrapper is marked for evaluation only; it is the recipe under test.
#pragma warning disable MAAI001
                context.Function = wrap ? context.WrapWithPendingMiddleware(replacement) : replacement;
#pragma warning restore MAAI001
                return await next(context, cancellationToken).ConfigureAwait(false);
            })
            .Build();

    private static async Task<LoggedRun> RunWithToolAsync(bool buffered, Action<ITraconBuilder> configure)
    {
        var model = new FakeModelProvider(ProviderName).CallsTool("lookup").RespondsWith("found it");

        await using var host = await StartAsync(
            model,
            builder =>
            {
                builder
                    .AddTool((Func<string>)(static () => "42"), name: "lookup")
                    .AddAgent(Definition() with { ToolNames = ["lookup"] });
                configure(builder);
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{AgentName}/run")
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "look it up" }),
        };

        if (buffered)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var run = (await RunsAsync(host)).ShouldHaveSingleItem();
        var events = await OutputTruncationTests.EventsAsync(host, run.Id);

        return new LoggedRun(
            run.Status,
            [.. events.Select(static e => e.Type)],
            [.. host.Logs.Entries.Where(static line => line.Contains(" LoggingAgent ", StringComparison.Ordinal))]);
    }

    private sealed record LoggedRun(RunStatus Status, List<RunEventType> EventTypes, List<string> LoggingLines);

    private sealed class LoggingDecorator(ILoggerFactory loggerFactory) : IAgentDecorator
    {
        public int Order => 100;

        public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor)
            => agent.AsBuilder().UseLogging(loggerFactory).Build();
    }
}
