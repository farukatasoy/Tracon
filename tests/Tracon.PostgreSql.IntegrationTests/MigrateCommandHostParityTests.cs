using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tracon.Cli.FunctionalTests.Infrastructure;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// The schema <c>tracon migrate</c> prepares is the one a host with the same settings reads: a host that applies no
/// migration itself finds nothing pending on it.
/// </summary>
[Collection(nameof(CliTestGroup))]
public sealed class MigrateCommandHostParityTests(PostgresFixture fixture)
{
    [Fact]
    public async Task A_host_with_the_same_settings_finds_nothing_pending()
    {
        await using var database = await CliDatabase.CreateAsync(fixture);

        // Before the step the host says so: the warning this case expects to be absent afterwards can be seen.
        (await StartWarningsAsync(database)).ShouldHaveSingleItem().ShouldContain("pending");

        var migrate = await CliRunner.RunAsync(
            ["migrate", .. database.Arguments, "--schema", "acme", "--knowledge", "--dimensions", "8", "--read-views"]);

        migrate.ExitCode.ShouldBe(0, migrate.Combined);
        (await StartWarningsAsync(database)).ShouldBeEmpty();
    }

    /// <summary>Starts a host that applies nothing itself and returns what it warned about.</summary>
    private static async Task<IReadOnlyList<string>> StartWarningsAsync(CliDatabase database)
    {
        using var warnings = new WarningLog();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerProvider>(warnings);
        services.AddTracon().UsePostgreSql(options =>
        {
            options.ConnectionString = database.ConnectionString;
            options.SchemaName = "acme";
            options.EnableKnowledge = true;
            options.EnableReadViews = true;
            options.AutoApplyMigrations = false;
        });
        services.Configure<TraconKnowledgeOptions>(static options => options.Dimensions = 8);

        await using var provider = services.BuildServiceProvider();
        await provider.GetServices<IHostedService>().OfType<MigrationHostedService>().Single()
            .StartAsync(TestContext.Current.CancellationToken);

        provider.GetRequiredService<SchemaReadyGate>().IsReady.ShouldBeTrue();

        return warnings.Messages;
    }

    /// <summary>Collects what is logged at warning level or above.</summary>
    private sealed class WarningLog : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Add(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
