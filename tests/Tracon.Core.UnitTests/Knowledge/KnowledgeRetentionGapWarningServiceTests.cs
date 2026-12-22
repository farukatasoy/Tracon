using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.VectorData;
using InMemoryVectorStore = Tracon.Tests.Common.InMemoryVectorStore;

namespace Tracon.Core.UnitTests.Knowledge;

/// <summary>
/// A retention rule for knowledge documents reaches the PostgreSQL table only. A host that keeps the documents in a vector store
/// of its own and wrote such a rule hears at startup that it deletes nothing.
/// </summary>
public sealed class KnowledgeRetentionGapWarningServiceTests
{
    [Theory]
    [InlineData("configuration", true)]
    [InlineData("configuration, retention off", false)]
    [InlineData("policy", true)]
    [InlineData("policy, off", false)]
    [InlineData("policy of another target", false)]
    [InlineData("none", false)]
    public async Task A_rule_that_deletes_nothing_is_named_at_startup(string rule, bool warned)
    {
        var log = new Recorder();
        using var vectors = new InMemoryVectorStore();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(log));
        services.AddSingleton<VectorStore>(vectors);
        services.AddTracon().UseVectorDataKnowledgeStore();
        services.Configure<TraconRetentionOptions>(options =>
        {
            options.Enabled = string.Equals(rule, "configuration", StringComparison.Ordinal);
            options.DocumentEmbeddings.MaxAgeDays = rule.StartsWith("configuration", StringComparison.Ordinal) ? 30 : null;
        });

        await using var provider = services.BuildServiceProvider();

        if (rule.StartsWith("policy", StringComparison.Ordinal))
        {
            await provider.GetRequiredService<IRetentionPolicyStore>().SavePolicyAsync(
                new RetentionPolicy
                {
                    Id = Guid.NewGuid(),
                    TenantId = "*",
                    Target = rule.EndsWith("another target", StringComparison.Ordinal) ? RetentionTargets.RunEvents : RetentionTargets.DocumentEmbeddings,
                    MaxAgeDays = 30,
                    Enabled = !rule.EndsWith("off", StringComparison.Ordinal),
                    CreatedAt = DateTimeOffset.UnixEpoch,
                    UpdatedAt = DateTimeOffset.UnixEpoch,
                },
                TestContext.Current.CancellationToken);
        }

        var check = provider.GetServices<ITraconStartupCheck>().OfType<KnowledgeRetentionGapWarningService>().ShouldHaveSingleItem();
        await check.StartAsync(TestContext.Current.CancellationToken);

        log.Warnings.Count(static message => message.Contains("deletes nothing", StringComparison.Ordinal))
            .ShouldBe(warned ? 1 : 0);
    }

    private sealed class Recorder : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
