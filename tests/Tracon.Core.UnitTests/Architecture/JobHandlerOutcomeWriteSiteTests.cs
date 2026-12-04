using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Every built-in <see cref="IJobHandler"/> is a known site that states what a
/// store error AFTER its work does: it must neither record the finished work as
/// failed nor make the worker run the work again.
/// </summary>
/// <remarks>
/// <para>
/// The defect this guards repeated four times in one round: the worker held its
/// outcome write in the handler's try, the eval handler closed a finished
/// eval as Failed on a store error, the webhook handler delivered an
/// accepted webhook a second time, and the queued run handlers failed a
/// finished run on a session-save error. Each was found by reading code,
/// not by a test. The behaviour itself is proven by each handler's own tests
/// (<c>EvalJobHandlerFinalWriteTests</c>, <c>WebhookDeliveryFinalWriteTests</c>,
/// <c>JobWorkerLeaseContractTests</c>, <c>AgentBatchJobHandlerTests</c>,
/// <c>QueuedTurnSessionSaveTests</c>).
/// </para>
/// <para>
/// The gate does not read the code. It makes a NEW handler fail until someone
/// names how its result writes are kept apart from its work (usually
/// <c>JobOutcomeWriteRetry</c>, or a report outside the work's try), and a
/// handler that disappears fails too, so the list cannot go stale.
/// </para>
/// </remarks>
public sealed partial class JobHandlerOutcomeWriteSiteTests
{
    private static readonly Dictionary<string, string> KnownHandlers = new(StringComparer.Ordinal)
    {
        ["src/Tracon.Core/Approvals/ApprovalResumeJobHandler.cs"] =
            "the session save after the resumed run is tried again under the proven lease through QueuedTurn; past it the job fails with NonRetryableJobException and the run is not repeated ",
        ["src/Tracon.Core/Evaluation/EvalJobHandler.cs"] =
            "the write that closes the run is outside the cases' try and goes through JobOutcomeWriteRetry; so does the write that records a failed attempt, which must not replace the failure the worker judges; a per-case report error ends the attempt, as for batches",
        ["src/Tracon.Core/Evaluation/OnlineEvalJobHandler.cs"] =
            "a failed score write is compensated and the judge runs again on the retry - deliberate, a half-written set would freeze the checkpoint",
        ["src/Tracon.Core/Retention/RetentionFanOutJobHandler.cs"] =
            "the report is outside the fan-out's try; a report error ends the attempt, and a repeat that comes while the tenants' jobs still wait or run queues no second one; a job that has finished in the meantime is queued again, which is harmless because a sweep is safe to repeat (RetentionFanOutJobHandlerTests)",
        ["src/Tracon.Core/Retention/RetentionJobHandler.cs"] =
            "the success report is outside the sweep's try; a report error ends the attempt, and the sweep is safe to repeat",
        ["src/Tracon.Core/Scheduling/AgentBatchJobHandler.cs"] =
            "the item report is outside the run's try; a report error ends the attempt and the worker decides",
        ["src/Tracon.Core/Scheduling/AgentRunJobHandler.cs"] =
            "the session save after the run is tried again under the proven lease through QueuedTurn; past it the job fails with NonRetryableJobException and the model is not called again ",
        ["src/Tracon.Core/Scheduling/RunContinuationJobHandler.cs"] =
            "the session save after the continued run is tried again under the proven lease through QueuedTurn; past it the job fails with NonRetryableJobException and the turn is not repeated ",
        ["src/Tracon.Core/Scheduling/WorkflowJobHandler.cs"] =
            "the item report is outside the workflow's try; a report error ends the attempt and the worker decides; with recovery on, the item carries its run id, so the next lease finds the run finished and does not run it again ",
        ["src/Tracon.Core/Scheduling/WorkflowRunJobHandler.cs"] =
            "the engine closes the run; the handler's only read after it (the run's final status) is outside the run's try and a store error there completes the job instead of failing it, so the run is not repeated ",
        ["src/Tracon.Core/Webhooks/WebhookDeliveryJobHandler.cs"] =
            "the writes after a send, accepted or failed, go through JobOutcomeWriteRetry and never throw, so a failed send keeps its ladder delay; a delivery that is no longer Pending is not sent again",
    };

    [Fact]
    public void Every_job_handler_states_what_a_store_error_after_its_work_does()
    {
        var root = FindRepositoryRoot();

        var actual = RepositorySourceSnapshot
            .EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => HandlerDeclaration().IsMatch(RepositorySourceSnapshot.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        var unknown = actual.Where(path => !KnownHandlers.ContainsKey(path)).Order(StringComparer.Ordinal).ToList();
        var gone = KnownHandlers.Keys.Where(path => !actual.Contains(path)).Order(StringComparer.Ordinal).ToList();

        unknown.ShouldBeEmpty(
            "A new job handler was added. Keep its result writes apart from its work: a store error after the work " +
            "must not record the work as failed or make the worker run it again (JobOutcomeWriteRetry, or a report " +
            "outside the work's try). Prove it with a test that fails the first write, then add the file here with " +
            "the reason.");
        gone.ShouldBeEmpty("A known job handler no longer exists; remove it from the list.");
    }

    [Fact]
    public void The_scan_sees_a_primary_constructor_declaration_and_skips_a_comment()
    {
        HandlerDeclaration().IsMatch("internal sealed class Widget(ILogger? logger = null) : IJobHandler").ShouldBeTrue();
        HandlerDeclaration().IsMatch("internal sealed class Widget : IJobHandler, IDisposable").ShouldBeTrue();
        HandlerDeclaration().IsMatch("    ILogger<Widget>? logger = null) : IJobHandler").ShouldBeTrue();
        HandlerDeclaration().IsMatch("        // NOTE: IJobHandler is at-least-once").ShouldBeFalse();
    }

    // A class declaration, or the closing parenthesis of a primary constructor,
    // followed by a base list that names IJobHandler. A comment line is skipped.
    [GeneratedRegex(
        @"^(?!\s*//)[^\r\n]*(?:\)|\bclass\s+\w+(?:<[^>\r\n]*>)?)\s*:\s*(?:[\w.]+(?:<[^>\r\n]*>)?\s*,\s*)*IJobHandler\b",
        RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex HandlerDeclaration();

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
