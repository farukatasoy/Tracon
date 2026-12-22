using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// A run is closed in the run store from two places only: the writer of the run's own runner, and the judge's own
/// control-plane run. Every other close goes through <see cref="RunClosure"/>.
/// </summary>
/// <remarks>
/// <para>
/// A close that writes the row alone is a run that ended without its closing event: a registered
/// <see cref="IRunEventSink"/> sees the run start and never sees it end, and whatever a host keeps in step with the run stays
/// locked. Nineteen places did exactly that before <see cref="RunClosure"/> existed, and the next one is a line that calls
/// <c>IRunStore.CompleteRunAsync</c> because it is the call that is at hand.
/// </para>
/// <para>
/// The gate does not read the code; it makes a NEW direct close fail until it goes through the closer. It matches EVERY
/// <c>.CompleteRunAsync(</c> whatever its argument or its receiver is: a close written as <c>store.CompleteRunAsync(done, token)</c>,
/// <c>services.GetRequiredService&lt;IRunStore&gt;().CompleteRunAsync(…)</c> or <c>store?.CompleteRunAsync(…)</c> is a close
/// like the rest, and only a call that is directly on one of the listed receivers is left out. The receivers that are not the run store (an eval run's store, a retention run's store, the trace
/// collector) are on a list of their own, each with its reason; a new receiver is a decision, not a gap.
/// </para>
/// </remarks>
public sealed class RunClosureSiteTests
{
    private static readonly (string File, string Reason)[] Sites =
    [
        ("src/Tracon.Core/Recording/RunEventWriter.Completion.cs", "the runner's own writer: it writes the closing event, hands it to the sinks, then writes the row"),
        ("src/Tracon.Core/Evaluation/EvaluatorRunJudge.cs", "the judge's own control-plane run (kind Eval): it writes no event and reaches no sink, as the model judge's run does not"),
    ];

    private static readonly (string Receiver, string Reason)[] OtherReceivers =
    [
        ("evalStore", "the store of an eval run: not a row of the run store"),
        ("policyStore", "the store of a retention run: not a row of the run store"),
        ("TraceCollector", "the trace collector: closes its trace, not a run row"),
    ];

    [Fact]
    public void Only_the_runner_and_the_judge_close_a_run_row_without_the_closer()
    {
        var root = FindRepositoryRoot();

        var sites = RepositorySourceSnapshot
            .EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: path, Relative: Path.GetRelativePath(root, path).Replace('\\', '/')))
            .Where(site => !site.Relative.Contains("/obj/", StringComparison.Ordinal))
            .Where(site => !site.Relative.StartsWith("src/Tracon.Testing", StringComparison.Ordinal))
            .Where(site => ClosesARunRow(RepositorySourceSnapshot.ReadAllText(site.Path)))
            .Select(static site => site.Relative)
            .Order(StringComparer.Ordinal)
            .ToList();

        sites.ShouldBe(
            [.. Sites.Select(static site => site.File).Order(StringComparer.Ordinal)],
            "A run that something other than its runner closes goes through RunClosure.CloseAsync: it writes the closing " +
            "event and tells every IRunEventSink. A new direct IRunStore.CompleteRunAsync belongs there.");
    }

    [Theory]
    [InlineData("await runStore.CompleteRunAsync(new RunCompletion { RunId = id }, ct);", true)]
    [InlineData("await runStore.CompleteRunAsync(\n    new RunCompletion\n    {", true)]
    [InlineData("await _store.CompleteRunAsync(completion, token).ConfigureAwait(false);", true)]
    [InlineData("await _store.CompleteRunAsync(done, token).ConfigureAwait(false);", true)]
    [InlineData("await store\n    .CompleteRunAsync(Build(run), token);", true)]
    [InlineData("await services.GetRequiredService<IRunStore>().CompleteRunAsync(done, ct);", true)]
    [InlineData("await store?.CompleteRunAsync(done, ct);", true)]
    [InlineData("await store!\n    .CompleteRunAsync(done, ct);", true)]
    [InlineData("await Resolve().CompleteRunAsync(done, ct);", true)]
    [InlineData("await evalStore?.CompleteRunAsync(new EvalRunCompletion { Id = id }, ct);", false)]
    [InlineData("await evalStore!.CompleteRunAsync(new EvalRunCompletion { Id = id }, ct);", false)]
    [InlineData("await evalStore.CompleteRunAsync(new EvalRunCompletion { Id = id }, ct);", false)]
    [InlineData("await policyStore.CompleteRunAsync(run.Id, now, null, ct);", false)]
    [InlineData("await policyStore\n    .CompleteRunAsync(run.Id, now, error, ct);", false)]
    [InlineData("await _services.TraceCollector.CompleteRunAsync(\n    runId, status);", false)]
    public void The_scan_sees_a_close_of_a_run_row_and_skips_the_other_stores(string source, bool expected)
        => ClosesARunRow(source).ShouldBe(expected);

    // The literal first: the optional receiver makes the pattern backtrack at every position of every file, and on a
    // loaded machine that ran past the match timeout on files that cannot match at all.
    private static bool ClosesARunRow(string source)
        => source.Contains(".CompleteRunAsync(", StringComparison.Ordinal) && Regex
            .Matches(
                source,
                @"(?:(?<receiver>[A-Za-z_][A-Za-z0-9_]*)\s*[!?]?\s*)?\.CompleteRunAsync\(",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5))
            .Any(static match => !OtherReceivers.Any(other => string.Equals(other.Receiver, match.Groups["receiver"].Value, StringComparison.Ordinal)));

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tracon.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException(
                $"Repository root not found. Searched upwards from '{AppContext.BaseDirectory}' for Tracon.slnx.");
    }
}
