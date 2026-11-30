using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The approval request of a call the pre-check refused is answered by the refusal: it is not listed as waiting, and a
/// decision on it is refused before anything is written.
/// </summary>
/// <remarks>
/// The approval agent keeps the request of a refused call in the history without an answer while another call of its batch
/// waits. Every reader of the history took it for a waiting request: the session listed it, and a decision on it wrote an
/// "approved" audit row and, with "remember", a standing rule for the whole tenant, for a call the chain refuses.
/// </remarks>
public sealed partial class ApprovalPreCheckTests
{
    [Fact]
    public async Task A_refused_call_is_not_listed_as_pending_while_another_call_of_the_batch_waits_and_a_decision_on_it_is_refused()
    {
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler((request, calls) =>
            string.Equals(request.ToolName, Cancel, StringComparison.Ordinal) && calls == 1
                ? ToolAuthorizationResult.Deny(Denied)
                : ToolAuthorizationResult.Allow());
        var model = new FakeModelProvider("precheck-model")
            .CallsTools((Cancel, new { orderId = "ORD-7" }), (Refund, new { orderId = "ORD-7" }))
            .EchoesLastToolResult();

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler));

        var first = await StreamAsync(host, new AgentRunRequest { Message = "cancel and refund it", SessionId = "s-refused-pending" });
        var waiting = ApprovalRequestId(first);

        var (pending, messages) = await SessionAsync(host, "s-refused-pending");
        var refused = RequestIdOf(messages, Cancel);

        refused.ShouldNotBeNull("the history keeps the refused call's request, unanswered");
        pending.ShouldBe([waiting], "only the call that can run waits; the refused one was answered by its refusal");

        // A decision on the refused request, with remember, together with nothing else.
        using var decided = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest
            {
                SessionId = "s-refused-pending",
                Approvals = [new ToolApprovalDecision { RequestId = refused!, Approved = true, Remember = true }],
            },
            TestContext.Current.CancellationToken);

        decided.StatusCode.ShouldBe(HttpStatusCode.Conflict, await decided.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        (await host.Services.GetRequiredService<IToolApprovalRuleStore>().ListAsync("default", TestContext.Current.CancellationToken))
            .ShouldBeEmpty("no standing rule is written for a call the chain refuses");
        (await host.Services.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Action = "approval.decision" }, TestContext.Current.CancellationToken))
            .ShouldBeEmpty("no approval is recorded for a request nobody was asked");

        // The request that waits is answered as before, and the refused call still does not run.
        await StreamAsync(host, Approve("s-refused-pending", waiting));

        bodies.Count(Cancel).ShouldBe(0);
        bodies.Count(Refund).ShouldBe(1);
    }

    private static async Task<(string[] Pending, JsonElement Messages)> SessionAsync(TraconTestHost host, string sessionId)
    {
        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/{sessionId}", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var detail = await TraconTestHost.ReadJsonAsync(response);

        return ([.. detail.GetProperty("pendingRequestIds").EnumerateArray().Select(static id => id.GetString()!)], detail.GetProperty("messages").Clone());
    }

    /// <summary>The id of the approval request in the history whose call names <paramref name="tool"/>.</summary>
    private static string? RequestIdOf(JsonElement element, string tool)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("requestId", out var requestId) &&
                element.TryGetProperty("toolCall", out var call) &&
                call.ValueKind == JsonValueKind.Object &&
                call.TryGetProperty("name", out var name) &&
                string.Equals(name.GetString(), tool, StringComparison.Ordinal))
            {
                return requestId.GetString();
            }

            foreach (var property in element.EnumerateObject())
            {
                if (RequestIdOf(property.Value, tool) is { } found)
                {
                    return found;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (RequestIdOf(item, tool) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }
}
