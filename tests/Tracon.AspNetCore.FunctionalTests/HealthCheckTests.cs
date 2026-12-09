using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Verifies edge cases of <c>AddTraconHealthChecks()</c> + the <c>/health</c> endpoint
/// </summary>
public sealed class HealthCheckTests
{
    private static readonly Uri Health = new("/health", UriKind.Relative);

    [Fact]
    public async Task In_memory_setup_with_a_healthy_provider_returns_200_Healthy()
    {
        await using var server = await FakeOpenAiCompatibleServer.StartAsync();

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder.UseOpenAICompatible("local-test", o => o.Endpoint = server.BaseAddress),
            configureServices: static services => services.AddHealthChecks().AddTraconHealthChecks(),
            configureApp: static app => app.MapHealthChecks("/health"));

        // Warm the cache once: diagnostics reads from the cache, it does not itself trigger a check.
        using (await host.Client.GetAsync(new Uri("/tracon/api/models/health/local-test", UriKind.Relative)))
        {
        }

        using var response = await host.Client.GetAsync(Health);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldContain("Healthy");
    }

    [Fact]
    public async Task No_provider_probed_yet_returns_Healthy_and_says_nothing_has_been_probed()
    {
        // This test used to assert Degraded, which locked the defect in: nothing
        // probes a provider on its own, so a correctly installed application —
        // database reachable, migrations applied, keys resolved — reported
        // Degraded forever and an operator could not tell a real outage from the
        // resting state. The absence of a measurement is not a fault.
        //
        // TraconTestHost registers the "echo" provider by default, which does NOT
        // implement IModelProviderHealthCheck; the cache never sees Healthy.
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => services.AddHealthChecks()
                .AddTraconHealthChecks(),
            configureApp: static app => app.MapHealthChecks(
                "/health",
                new HealthCheckOptions
                {
                    ResponseWriter = static async (context, report) =>
                    {
                        context.Response.ContentType = "text/plain";
                        await context.Response.WriteAsync(
                            report.Status + "|" + string.Join(
                                "|",
                                report.Entries.Select(entry => entry.Value.Description)));
                    },
                }));

        using var response = await host.Client.GetAsync(Health);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();

        body.ShouldStartWith("Healthy");
        body.ShouldContain("has been probed yet");
    }

    [Fact]
    public async Task A_probed_and_unhealthy_provider_still_returns_Degraded_and_names_it()
    {
        // The other side of the same branch: once something HAS been measured
        // and came back bad, the indicator must go yellow. A fake server that
        // refuses the health probe gives the cache a real Unhealthy entry.
        await using var server = await FakeOpenAiCompatibleServer.StartAsync();
        server.ModelsStatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status500InternalServerError;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder.UseOpenAICompatible("local-test", o => o.Endpoint = server.BaseAddress),
            configureServices: static services => services.AddHealthChecks().AddTraconHealthChecks(),
            configureApp: static app => app.MapHealthChecks("/health"));

        // Probe once so the cache holds a measured result rather than Unknown.
        using (await host.Client.GetAsync(new Uri("/tracon/api/models/health/local-test", UriKind.Relative)))
        {
        }

        using var response = await host.Client.GetAsync(Health);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldContain("Degraded");
    }

    [Fact]
    public async Task Open_circuit_breaker_returns_Degraded()
    {
        await using var server = await FakeOpenAiCompatibleServer.StartAsync();

        // 401: not retried by the client, and it counts against the provider. A
        // 400 does not count (it rejects the request, not the provider).
        server.ChatCompletionStatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status401Unauthorized;

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder.UseOpenAICompatible("local-test", o => o.Endpoint = server.BaseAddress),
            configureServices: static services =>
            {
                services.AddHealthChecks().AddTraconHealthChecks();
                services.Configure<TraconOptions>(options =>
                {
                    options.CircuitBreaker.FailureThreshold = 1;
                    options.CircuitBreaker.BreakDuration = TimeSpan.FromMinutes(5);
                });
            },
            configureApp: static app => app.MapHealthChecks("/health"));

        var registry = host.Services.GetRequiredService<IModelProviderRegistry>();
        var binding = new ModelBinding { Provider = "local-test", Model = "fake-local-model" };
        Microsoft.Extensions.AI.ChatMessage[] messages = [new(Microsoft.Extensions.AI.ChatRole.User, "hello")];

        using (var chatClient = registry.CreateChatClient(binding))
        {
            await Should.ThrowAsync<Exception>(() => chatClient.GetResponseAsync(messages));
        }

        using var response = await host.Client.GetAsync(Health);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldContain("Degraded");
    }

    [Fact]
    public async Task Duplicate_SQL_registration_returns_Degraded()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services =>
            {
                services.AddSingleton(new SqlPersistenceRegistrationMarker("PostgreSQL"));
                services.AddSingleton(new SqlPersistenceRegistrationMarker("SQLite"));
                services.AddSingleton<ISqlPersistenceDiagnostics>(new AlwaysHealthySqlDiagnostics("SQLite"));
                services.AddHealthChecks().AddTraconHealthChecks();
            },
            configureApp: static app => app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteEntries }));

        using var response = await host.Client.GetAsync(Health);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        body.ShouldBe("tracon||More than one persistence provider is registered (2); 'SQLite' is in use.");
        body.ShouldNotContain("Use*");
    }

    [Fact]
    public async Task A_host_with_no_model_provider_is_Degraded_and_the_text_names_no_setup_method()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddTracon();
        services.AddHealthChecks().AddTraconHealthChecks();

        await using var provider = services.BuildServiceProvider();
        var report = await provider.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>()
            .CheckHealthAsync(TestContext.Current.CancellationToken);

        var entry = report.Entries.ShouldHaveSingleItem();

        entry.Key.ShouldBe("tracon");
        entry.Value.Status.ShouldBe(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded);
        entry.Value.Description.ShouldBe("No model provider is registered; no agent can run.");
    }

    [Fact]
    public void Without_AddTracon_the_entry_is_still_named_from_the_default_identity()
    {
        var services = new ServiceCollection();

        services.AddHealthChecks().AddTraconHealthChecks(tags: ["ready"]);

        using var provider = services.BuildServiceProvider();
        var registration = provider
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckServiceOptions>>()
            .Value.Registrations.ShouldHaveSingleItem();

        registration.Name.ShouldBe("tracon");
        registration.Tags.ShouldHaveSingleItem().ShouldBe("ready");
    }

    [Fact]
    public async Task Unreachable_SQL_provider_returns_503_Unhealthy()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services =>
            {
                services.AddSingleton(new SqlPersistenceRegistrationMarker("PostgreSQL"));
                services.AddSingleton<ISqlPersistenceDiagnostics>(new UnreachableSqlDiagnostics("PostgreSQL"));
                services.AddHealthChecks().AddTraconHealthChecks();
            },
            configureApp: static app => app.MapHealthChecks("/health"));

        using var response = await host.Client.GetAsync(Health);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).ShouldContain("Unhealthy");
    }

    [Fact]
    public async Task Pending_migrations_return_503_Unhealthy_and_say_how_many()
    {
        // A host that applies no migration itself (AutoApplyMigrations off) starts without the schema; this is the
        // check an orchestrator reads before it sends traffic, so a pending migration must keep the instance out.
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services =>
            {
                services.AddSingleton(new SqlPersistenceRegistrationMarker("PostgreSQL"));
                services.AddSingleton<ISqlPersistenceDiagnostics>(new PendingSqlDiagnostics("PostgreSQL", "0001_initial", "0002_retention"));
                services.AddHealthChecks().AddTraconHealthChecks();
            },
            configureApp: static app => app.MapHealthChecks(
                "/health",
                new HealthCheckOptions
                {
                    ResponseWriter = static async (context, report) =>
                    {
                        context.Response.ContentType = "text/plain";
                        await context.Response.WriteAsync(
                            report.Status + "|" + string.Join(
                                "|",
                                report.Entries.Select(entry => entry.Value.Description)));
                    },
                }));

        using var response = await host.Client.GetAsync(Health);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync();

        body.ShouldStartWith("Unhealthy");
        body.ShouldContain("2 migration(s) are pending");
    }

    [Fact]
    public async Task The_entry_takes_the_identity_name_and_its_text_names_no_setting_route_or_method()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder => builder.Services.Configure<TraconOptions>(static options => options.Identity.Name = "acme"),
            configureServices: static services => services.AddHealthChecks().AddTraconHealthChecks(tags: ["ready"]),
            configureApp: static app => app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteEntries }));

        using var response = await host.Client.GetAsync(Health);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldBe("acme|ready|The setup is healthy. No model provider has been probed yet.");
        body.ShouldNotContain("Tracon");
        body.ShouldNotContain("/api/");
        body.ShouldNotContain("Use");
    }

    [Fact]
    public async Task A_name_the_application_gives_wins_over_the_identity_name()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder => builder.Services.Configure<TraconOptions>(static options => options.Identity.Name = "acme"),
            configureServices: static services => services.AddHealthChecks().AddTraconHealthChecks("control-plane"),
            configureApp: static app => app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteEntries }));

        using var response = await host.Client.GetAsync(Health);

        (await response.Content.ReadAsStringAsync()).ShouldStartWith("control-plane|");
    }

    [Fact]
    public async Task Without_an_identity_name_the_entry_keeps_the_default_name()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => services.AddHealthChecks().AddTraconHealthChecks(),
            configureApp: static app => app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteEntries }));

        using var response = await host.Client.GetAsync(Health);

        (await response.Content.ReadAsStringAsync()).ShouldStartWith("tracon||");
    }

    [Fact]
    public void A_blank_name_is_refused_when_the_check_is_added()
    {
        var services = new ServiceCollection();

        Should.Throw<ArgumentException>(() => services.AddHealthChecks().AddTraconHealthChecks(" "));
    }

    private static Task WriteEntries(HttpContext context, Microsoft.Extensions.Diagnostics.HealthChecks.HealthReport report)
    {
        context.Response.ContentType = "text/plain";

        return context.Response.WriteAsync(string.Join(
            "\n",
            report.Entries.Select(static entry => $"{entry.Key}|{string.Join(",", entry.Value.Tags)}|{entry.Value.Description}")));
    }

    private sealed class PendingSqlDiagnostics(string providerName, params string[] pending) : ISqlPersistenceDiagnostics
    {
        public string ProviderName { get; } = providerName;

        public ValueTask<SqlPersistenceDiagnosticsSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new SqlPersistenceDiagnosticsSnapshot { CanConnect = true, PendingMigrations = pending });
    }

    private sealed class AlwaysHealthySqlDiagnostics(string providerName) : ISqlPersistenceDiagnostics
    {
        public string ProviderName { get; } = providerName;

        public ValueTask<SqlPersistenceDiagnosticsSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new SqlPersistenceDiagnosticsSnapshot { CanConnect = true, PendingMigrations = [] });
    }

    private sealed class UnreachableSqlDiagnostics(string providerName) : ISqlPersistenceDiagnostics
    {
        public string ProviderName { get; } = providerName;

        public ValueTask<SqlPersistenceDiagnosticsSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new SqlPersistenceDiagnosticsSnapshot { CanConnect = false, PendingMigrations = [] });
    }
}
