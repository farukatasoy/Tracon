using System.Collections;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Tracon.Core.UnitTests.Tools;

/// <summary>
/// The one warning of a compiled agent for declarations that matched no extension tool, when two runs of the
/// agent end at the same moment.
/// </summary>
public sealed class ExtensionToolDeclarationReportTests
{
    [Fact]
    public async Task Two_runs_that_report_at_the_same_moment_warn_once()
    {
        // Both reports pass the "not reported yet" check and then meet while they read the declarations, so a
        // report that only checked a flag and set it later would log twice.
        using var both = new Barrier(2);
        var log = new RecordingLogger();
        var rules = new ExtensionToolGovernance(
            "test-agent",
            governance: null,
            new MeetingDeclarations(both),
            [],
            describedBy: new Dictionary<string, string>(StringComparer.Ordinal) { ["cancel_ordr"] = "orders" },
            logger: log);

        await Task.WhenAll(ReportAsync(rules), ReportAsync(rules));

        log.Warnings.ShouldHaveSingleItem().ShouldContain("'cancel_ordr' (extension 'orders')", Case.Sensitive);
    }

    private static Task ReportAsync(ExtensionToolGovernance rules)
    {
        var run = new ToolRulesRun(rules);
        _ = run.NoteModelRequest();

        // A thread of its own for each, so the two can wait for each other.
        return Task.Factory.StartNew(
            () => rules.ReportUnmatchedDeclarations(run),
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>One declaration; enumerating its name waits for the other report.</summary>
    private sealed class MeetingDeclarations(Barrier both) : IReadOnlyDictionary<string, ExtensionToolOptions>
    {
        private const string Name = "cancel_ordr";

        public IEnumerable<string> Keys
        {
            get
            {
                // A report that never gets here lets the other one go on after the bound.
                both.SignalAndWait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                yield return Name;
            }
        }

        public IEnumerable<ExtensionToolOptions> Values => [new ExtensionToolOptions()];

        public int Count => 1;

        public ExtensionToolOptions this[string key] => new();

        public bool ContainsKey(string key) => string.Equals(key, Name, StringComparison.Ordinal);

        public bool TryGetValue(string key, out ExtensionToolOptions value)
        {
            value = new ExtensionToolOptions();
            return ContainsKey(key);
        }

        public IEnumerator<KeyValuePair<string, ExtensionToolOptions>> GetEnumerator()
            => Keys.Select(static name => KeyValuePair.Create(name, new ExtensionToolOptions())).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IReadOnlyList<string> Warnings => [.. _warnings];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}
