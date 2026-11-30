using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A streamed A2A turn runs inside the application's own tenant scope, opened for the caller's tenant, after the caller has
/// gone.
/// </summary>
/// <remarks>
/// The library keeps a streamed turn running once its caller has hung up, and the turn's tools run then, with no request.
/// Tracon bound its own ambient tenant to the turn, but not the application's: an application that keeps the request's
/// tenant on the request had its tools read no tenant there.
/// </remarks>
public sealed partial class A2AConversationTests
{
    [Fact]
    public async Task A_streamed_turn_reads_the_callers_host_tenant_after_the_caller_left()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, UserFromHeadersHandler.TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);
        var requests = new RequestEndProbe();
        await using var host = await StartHostScopedAsync(probe, model, requests);

        await LeaveStreamedTurnAsync(host, model, requests, "from acme", "acme", expectedCalls: 1);

        model.Open();

        await WaitUntil.TrueAsync(() => model.Reads.ContainsKey("from acme"), "the turn to read its tenant");
        model.Reads["from acme"].ShouldBe("acme", "a tool of the turn reads the tenant of the caller that sent it");
        await WaitUntil.TrueAsync(() => probe.Begins == 1 && probe.Disposes == 1, "the turn to close the scope it opened");
    }

    [Fact]
    public async Task Two_streamed_turns_of_two_tenants_each_read_their_own_host_tenant()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, UserFromHeadersHandler.TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);
        var requests = new RequestEndProbe();
        await using var host = await StartHostScopedAsync(probe, model, requests);

        await LeaveStreamedTurnAsync(host, model, requests, "from acme", "acme", expectedCalls: 1);
        await LeaveStreamedTurnAsync(host, model, requests, "from globex", "globex", expectedCalls: 2);
        await model.RequestsGoneAsync();

        model.Open();

        await WaitUntil.TrueAsync(() => model.Reads.Count == 2, "both turns to read their tenant");
        model.Reads["from acme"].ShouldBe("acme");
        model.Reads["from globex"].ShouldBe("globex");
    }

    [Fact]
    public async Task An_async_local_host_reads_the_same_tenant_with_the_extra_scope()
    {
        var probe = new HostTenantProbe(HostTenantShape.AsyncLocal, UserFromHeadersHandler.TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);
        var requests = new RequestEndProbe();
        await using var host = await StartHostScopedAsync(probe, model, requests);

        await LeaveStreamedTurnAsync(host, model, requests, "from acme", "acme", expectedCalls: 1);

        model.Open();

        await WaitUntil.TrueAsync(() => model.Reads.ContainsKey("from acme"), "the turn to read its tenant");
        model.Reads["from acme"].ShouldBe("acme");
    }

    [Fact]
    public async Task A_host_scope_that_cannot_open_answers_500_and_the_streamed_turn_never_starts()
    {
        // A streamed turn starts when the answer is first read, which is after the scope is asked for. A single SendMessage
        // has run its turn before the answer executes, inside the request and its own middleware's scope; there the 500
        // replaces an answer that was already made, as on a cross-tenant request.
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, UserFromHeadersHandler.TenantHeader) { ThrowOnBegin = true };
        var model = new HostTenantReadingModelProvider(probe);
        model.Open();
        await using var host = await StartHostScopedAsync(probe, model, new RequestEndProbe());

        using var response = await SendStreamingAsync(host, Agent, "from acme", contextId: "ctx-1", user: "ada", tenant: "acme");
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError, body);
        body.ShouldNotContain("private-host-detail", Case.Sensitive, "the application's exception is logged, never returned");
        model.Calls.ShouldBe(0, "no turn starts outside the application's tenant");
        LoggedError(host, "could not be opened for an A2A turn").ShouldBeTrue();
    }

    [Fact]
    public async Task A_host_scope_that_cannot_close_is_logged_and_the_answer_is_unchanged()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, UserFromHeadersHandler.TenantHeader) { ThrowOnDispose = true };
        var model = new HostTenantReadingModelProvider(probe);
        model.Open();
        await using var host = await StartHostScopedAsync(probe, model, new RequestEndProbe());

        var (response, body) = await SendAsync(host, Agent, "from acme", contextId: "ctx-1", user: "ada", tenant: "acme");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        HasResult(body).ShouldBeTrue(body.ToString());
        probe.Disposes.ShouldBe(1);
        LoggedError(host, "could not be closed after an A2A turn").ShouldBeTrue();
    }

    private static async Task LeaveStreamedTurnAsync(
        TraconTestHost host,
        HostTenantReadingModelProvider model,
        RequestEndProbe requests,
        string text,
        string tenant,
        int expectedCalls)
    {
        using var hangUp = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var abandoned = SendStreamingAsync(host, Agent, text, contextId: "ctx-" + tenant, user: "ada", tenant: tenant, cancellationToken: hangUp.Token);

        await WaitUntil.TrueAsync(() => model.Calls == expectedCalls);
        await HangUpAsync(hangUp, abandoned);
        await requests.EndedAsync();
        await model.RequestsGoneAsync();
    }

    private static Task<TraconTestHost> StartHostScopedAsync(HostTenantProbe probe, HostTenantReadingModelProvider model, RequestEndProbe requests)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .AddModelProvider(model)
                    .AddAgent(TestData.Definition(Agent) with
                    {
                        Model = new ModelBinding { Provider = HostTenantReadingModelProvider.ProviderName, Model = HostTenantReadingModelProvider.ModelName },
                    })
                    .UseA2A(static options => options.ExposedAgents.Add(Agent))
                    .UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.ClaimType = UserFromHeadersHandler.TenantClaim;
                    });
            },
            configureServices: services =>
            {
                services
                    .AddAuthentication(UserFromHeadersHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, UserFromHeadersHandler>(UserFromHeadersHandler.SchemeName, configureOptions: null);
                services.AddHttpContextAccessor();
                services.AddSingleton<IHostTenantScope>(probe);
            },
            configureApp: app =>
            {
                requests.Watch(app);
                probe.Watch(app);
            },
            configureAfterMap: static app => app.MapTraconA2A());
}
