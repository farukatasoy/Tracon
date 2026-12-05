using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A model that names a call with an identity it used before. A refusal the pre-check held for an earlier call is bound
/// to that call: a later call of the same tool that every gate allows is asked about as any other, and the refused call
/// itself still never runs.
/// </summary>
/// <remarks>
/// <para>
/// Some models and providers give every call to a tool the same identity, turn after turn. The refusal held for one such
/// call used to outlive it whenever the call never entered the tool chain, and the next call with the identity was taken
/// for the refused one: its request was not listed as waiting and a decision on it was refused with a conflict, so the
/// person could not approve a call that may run.
/// </para>
/// <para>
/// The other side is the one that matters: the "let it through" answer of a refused call is kept by the framework's approval
/// agent, and the refused call enters the tool chain when that answer is given to the loop. These tests pin when that is,
/// so a framework release that keeps the answer longer turns them red.
/// </para>
/// </remarks>
public sealed partial class ApprovalPreCheckTests
{
    private const string FixedCancelCallId = "call-" + Cancel;
    private const string RefusalKeyPrefix = "Tracon.ToolGate.Refusal:";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_refusal_left_by_a_call_that_never_ran_does_not_hide_a_later_allowed_call_that_reuses_the_identity(bool harness, bool withoutToolName)
    {
        // The refusal a call left in the session when the call never reached the chain: the tool left the agent before the
        // answer was given, or the session was saved by a release that did not end a refusal with its call. A refusal saved
        // before the tool's name was kept names no tool and applies to any call with the identity.
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, _) => ToolAuthorizationResult.Allow());
        var fake = new FakeModelProvider("precheck-model")
            .RespondsWith("Hello.")
            .CallsTool(Cancel, new { orderId = "ORD-7" })
            .EchoesLastToolResult();

        await using var host = await StartFixedAsync(new FixedCallIdProvider(fake), bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler), harness);

        await StreamAsync(host, new AgentRunRequest { Message = "hello", SessionId = "s-stale" });
        await HoldStaleRefusalAsync(host, "s-stale", FixedCancelCallId, withoutToolName ? null : Cancel);

        var second = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-stale" });
        var requestId = ApprovalRequestId(second);

        var (pending, _) = await SessionAsync(host, "s-stale");

        pending.ShouldBe([requestId], "the call every gate allows waits for the person; the old refusal was not its answer");
        (await RefusalKeysAsync(host, "s-stale")).ShouldBeEmpty("the allowed call with the identity ends the refusal its earlier call left");

        using var decided = await host.Client.PostAsJsonAsync(RunUri, Approve("s-stale", requestId), TestContext.Current.CancellationToken);

        decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        bodies.Count(Cancel).ShouldBe(1, "the person approved it and every gate allows it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_call_of_an_abandoned_batch_never_runs_when_a_later_allowed_call_reuses_its_identity(bool harness)
    {
        // Run 1: cancel_order is refused and let through the approval step, refund_order waits. Run 2: the person does not
        // answer and writes again; the model calls cancel_order again with the same identity, and this time every gate allows
        // it. Run 3: the person answers the request of the abandoned batch. The refused call must not run at any point.
        var bodies = new ToolBodies();
        var cancelAsks = 0;
        var handler = new ScriptedHandler((request, _) =>
            string.Equals(request.ToolName, Cancel, StringComparison.Ordinal) && Interlocked.Increment(ref cancelAsks) == 1
                ? ToolAuthorizationResult.Deny(Denied)
                : ToolAuthorizationResult.Allow());
        var fake = new FakeModelProvider("precheck-model")
            .CallsTools((Cancel, new { orderId = "ORD-7" }), (Refund, new { orderId = "ORD-7" }))
            .CallsTool(Cancel, new { orderId = "ORD-7" })
            .EchoesLastToolResult();

        await using var host = await StartFixedAsync(new FixedCallIdProvider(fake), bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler), harness);

        var first = await StreamAsync(host, new AgentRunRequest { Message = "cancel and refund it", SessionId = "s-abandoned" });
        var abandoned = ApprovalRequestId(first);

        ApprovalToolNames(first).ShouldBe([Refund]);
        (await RefusalKeysAsync(host, "s-abandoned")).ShouldBe([RefusalKeyPrefix + FixedCancelCallId], "the refusal waits in the session with its batch");

        var second = await StreamAsync(host, new AgentRunRequest { Message = "never mind, cancel it after all", SessionId = "s-abandoned" });

        // The framework gives the refused call's "let it through" answer to the loop at the start of the very next run,
        // whether or not the batch's other request was answered: the call enters the chain and is refused by its refusal
        // there, before the model makes the next call with the identity.
        fake.Requests[1].Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .Any(static result => string.Equals(result.Result?.ToString(), Denied, StringComparison.Ordinal))
            .ShouldBeTrue("the refused call was answered by its refusal in the run after the batch");
        ApprovalToolNames(second).ShouldBe([Cancel], "the later call every gate allows is asked about");
        (await RefusalKeysAsync(host, "s-abandoned")).ShouldBeEmpty();

        using var late = await host.Client.PostAsJsonAsync(RunUri, Approve("s-abandoned", abandoned), TestContext.Current.CancellationToken);

        bodies.Count(Cancel).ShouldBe(0, "the refused call never ran, and the later call was not approved");
        cancelAsks.ShouldBe(2, "the handler was asked once for each call, and the chain did not decide the refused call again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_calls_of_one_answer_with_the_same_identity_end_the_run_before_any_gate_is_asked(bool harness)
    {
        // The case a refusal held for one call and an allowed call of the same batch could share an identity: the framework's
        // approval agent refuses a batch whose requests repeat an identity, before any rule is asked.
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, calls) => calls == 1 ? ToolAuthorizationResult.Deny(Denied) : ToolAuthorizationResult.Allow());
        var fake = new FakeModelProvider("precheck-model")
            .CallsTools((Cancel, new { orderId = "ORD-7" }), (Cancel, new { orderId = "ORD-8" }))
            .EchoesLastToolResult();

        await using var host = await StartFixedAsync(new FixedCallIdProvider(fake), bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler), harness);

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel both", SessionId = "s-repeated" });

        frames.ShouldContain(static frame => string.Equals(frame.Event, "error", StringComparison.Ordinal));
        handler.Calls.ShouldBe(0);
        bodies.Count(Cancel).ShouldBe(0);
        (await RefusalKeysAsync(host, "s-repeated")).ShouldBeEmpty();
    }

    /// <summary>The refusal keys the stored session holds.</summary>
    private static async Task<string[]> RefusalKeysAsync(TraconTestHost host, string sessionId)
    {
        var record = await host.Services.GetRequiredService<ISessionStore>().GetAsync(sessionId, TestContext.Current.CancellationToken);
        var keys = new List<string>();

        if (record is not null)
        {
            Collect(record.State, keys);
        }

        return [.. keys];

        static void Collect(JsonElement element, List<string> keys)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.StartsWith(RefusalKeyPrefix, StringComparison.Ordinal))
                    {
                        keys.Add(property.Name);
                    }

                    Collect(property.Value, keys);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Collect(item, keys);
                }
            }
        }
    }

    /// <summary>Writes a held refusal into the stored session, beside the state the session already keeps.</summary>
    private static async Task HoldStaleRefusalAsync(TraconTestHost host, string sessionId, string callId, string? toolName)
    {
        var store = host.Services.GetRequiredService<ISessionStore>();
        var record = (await store.GetAsync(sessionId, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        var state = JsonNode.Parse(record.State.GetRawText()).ShouldNotBeNull();
        var bag = FindStateBag(state).ShouldNotBeNull("the stored session keeps its state bag");

        var refusal = new JsonObject { ["gate"] = "Authorization", ["reason"] = "Refused long ago." };

        if (toolName is not null)
        {
            refusal["toolName"] = toolName;
        }

        bag[RefusalKeyPrefix + callId] = refusal;

        await store.SaveAsync(record with { State = JsonSerializer.SerializeToElement(state) }, TestContext.Current.CancellationToken);

        (await RefusalKeysAsync(host, sessionId)).ShouldBe([RefusalKeyPrefix + callId]);

        // The object that holds the framework's approval state and Tracon's own keys.
        static JsonObject? FindStateBag(JsonNode node)
        {
            if (node is JsonObject obj)
            {
                if (obj.ContainsKey("Tracon.SessionId"))
                {
                    return obj;
                }

                foreach (var (_, child) in obj)
                {
                    if (child is not null && FindStateBag(child) is { } found)
                    {
                        return found;
                    }
                }
            }

            return null;
        }
    }

    private static Task<TraconTestHost> StartFixedAsync(
        FixedCallIdProvider provider,
        ToolBodies bodies,
        Action<IServiceCollection> configureServices,
        bool harness)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider);
                bodies.Register(builder, Cancel);
                bodies.Register(builder, Refund);
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Work on orders.",
                    Model = new ModelBinding { Provider = "precheck-model", Model = "precheck-1" },
                    ToolNames = [Cancel, Refund],
                    Origin = AgentDefinitionOrigin.Code,
                    Harness = harness ? new HarnessSettings() : null,
                });
            },
            configureServices: configureServices);

    /// <summary>
    /// A model that names every call to a tool with the same identity, turn after turn: the scripted fake answers, and the
    /// identity of each call is replaced by one fixed for its tool.
    /// </summary>
    private sealed class FixedCallIdProvider(FakeModelProvider inner) : IModelProvider
    {
        public string Name => inner.Name;

        public IReadOnlyList<ModelDescriptor> Models => inner.Models;

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(inner.CreateChatClient(binding));

        private static ChatResponseUpdate Rename(ChatResponseUpdate update)
        {
            for (var index = 0; index < update.Contents.Count; index++)
            {
                if (update.Contents[index] is FunctionCallContent call)
                {
                    update.Contents[index] = new FunctionCallContent($"call-{call.Name}", call.Name, call.Arguments);
                }
            }

            return update;
        }

        private sealed class Client(IChatClient inner) : IChatClient
        {
            public async Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                List<ChatResponseUpdate> updates = [];

                await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                {
                    updates.Add(update);
                }

                return updates.ToChatResponse();
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await foreach (var update in inner.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                {
                    yield return Rename(update);
                }
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

            public void Dispose() => inner.Dispose();
        }
    }
}
