using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Enforces that every HTTP surface that starts a run, or reaches a run's
/// resources, still calls <c>RunAuthorizationGate</c> (the first two audits of the run-starting surfaces).
/// </summary>
/// <remarks>
/// <para>
/// These endpoints do not share one endpoint filter — each calls the gate
/// explicitly, in its own body, the same reason <c>QuotaGate</c> is not a
/// filter either (an OpenAI-compatible request carries its agent name in the
/// body's <c>model</c> field, not the route). Functional tests that exercise a
/// DENYING handler against each surface (<c>RunAuthorizationEndpointTests</c>,
/// <c>RunResourceAuthorizationTests</c>, <c>VoiceAuthorizationTests</c>)
/// already prove today's behavior; this is the second, cheaper layer both
/// phases' risk tables asked for — a plain source scan that fails loudly if a
/// refactor ever deletes the call from one of these files, without needing to
/// boot a host or resolve a handler.
/// </para>
/// <para>
/// 🚨 The scan cannot discover a brand-new run-starting or resource endpoint
/// added in a later change — that judgment call ("is this a run-starting
/// surface") is not mechanical, and got it wrong: it declared FOUR
/// run-starting files while <c>POST /api/runs/{id}/replay</c> and
/// <c>/v1/chat/completions</c> were already starting real runs without the
/// gate. A later review found them and the list below is now SIX. What this test
/// catches is a REGRESSION: a known call site silently losing its call during
/// a later edit. When a new surface is added, this list must be added to BY
/// HAND, and the change that adds it must say so.
/// </para>
/// </remarks>
public sealed class RunAuthorizationCoverageTests
{
    // 🚨 The real call is formatted across two lines (`RunAuthorizationGate`
    // then `.CheckRunAsync(` on the next, indented line) at every call site -
    // a plain substring search would never match, the exact "split
    // phrase" trap SeamContractDocumentationTests warns about. The regex
    // tolerates any whitespace (including a newline) between the two halves.
    private static readonly Regex StartMarker = new(
        @"RunAuthorizationGate\s*\.\s*CheckRunAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex ResourceMarker = new(
        @"RunAuthorizationGate\s*\.\s*(CheckRunResourceAsync|CheckSessionAsync)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// 🚨 A run started FROM another run — a replay, a workflow resume, a
    /// workflow respond — asks the gate through <c>CheckRunResourceAsync</c>
    /// with <c>RunAccess.Start</c>, not <c>CheckRunAsync</c>: the request has
    /// to carry the SOURCE run's id, which the run-start overload cannot
    /// express. Without it a handler cannot tell "start a run of this agent"
    /// apart from "continue somebody else's".
    /// </summary>
    /// <remarks>
    /// <c>AuthorizeWorkflowRunAsync</c> is named explicitly rather than matched
    /// by a loose pattern: it is <c>WorkflowEndpoints</c>' own two-line wrapper
    /// around the gate (it settles the run's tenant first, so another tenant's
    /// identity never reaches a consumer's handler), and a pattern loose enough
    /// to catch "some method with Run in its name" could be satisfied by a call
    /// that is not the gate at all.
    /// </remarks>
    private static readonly Regex ResourceStartMarker = new(
        @"(?:CheckRunResourceAsync|AuthorizeWorkflowRunAsync)\s*\([^;]*?RunAccess\.Start",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// The session-ownership ratchet, kept in this class rather than a new one
    /// because it guards the SAME failure in the same way: an HTTP surface
    /// that reaches a session without asking whose it is. Session ownership is
    /// a second boundary drawn under the tenant, and it is enforced by explicit
    /// calls for the same reason the authorization gate is — these endpoints
    /// share no route shape.
    /// </summary>
    /// <summary>
    /// The call a run-starting surface makes to pass the gates its turn shares with every other surface that runs an
    /// agent: attribution, authorization, session ownership, quota and pre-flight.
    /// </summary>
    /// <remarks>
    /// 🚨 The gates themselves live ONCE, in <c>AgentTurnService.CheckRunGatesAsync</c>, and the markers below find them
    /// there. What a surface must still prove is that it CALLS the shared method: a new surface that forgot the call
    /// would be ungated, and the single copy of the gates would still be green.
    /// </remarks>
    private static readonly Regex TurnGatesMarker = new(
        @"AgentTurnService\s*\.\s*CheckRunGatesAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// The voice conversation asks the three questions of a run start through <c>VoiceHostContext</c>, which asks
    /// <c>RunAdmission</c>; the driver asks it at the start of a connection and before every run it starts.
    /// </summary>
    /// <remarks>
    /// 🚨 The driver is not an HTTP surface and has no <c>RunAuthorizationGate</c> call, so the lists above cannot see it. The
    /// handshake asks the session gate before the agent is known, so without these questions a caller who may open a
    /// conversation could name any agent in the <c>start</c> frame and no quota applied to a turn.
    /// </remarks>
    private static readonly Regex AdmissionCheckMarker = new(
        @"_admission\s*\.\s*CheckAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex HostRunCheckMarker = new(
        @"_host\s*\.\s*CheckRunAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex RunRefusalCallMarker = new(
        @"await\s+RunRefusalAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex AttributionMarker = new(
        @"RunAttributionGate\s*\.\s*(Check|Validate)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(5));

    private static readonly Regex OwnershipRunMarker = new(
        @"SessionOwnershipGate\s*\.\s*CheckRunSessionAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>Matches either single-session ownership check on a session endpoint.</summary>
    private static readonly Regex OwnershipResourceMarker = new(
        @"SessionOwnershipGate\s*\.\s*(DeniesAsync|TryLoadAsync|ResolveListOwnerFilterAsync)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// The files that START a run. Four came; replay, Chat
    /// Completions, and the two workflow continuation endpoints from 147.
    /// </summary>
    /// <remarks>
    /// 🚨 <c>WorkflowEndpoints.cs</c> appears TWICE, under two different
    /// markers. It holds both <c>POST /api/workflows/{name}/run</c> (which
    /// calls <c>CheckRunAsync</c>) and <c>resume</c>/<c>respond</c> (which open
    /// a NEW run row from an existing one and therefore call
    /// <c>CheckRunResourceAsync</c> with <c>RunAccess.Start</c>). A single
    /// file-level entry would have gone green on the first call alone and
    /// hidden the other two — which is exactly how the audit found them
    /// still ungated.
    /// </remarks>
    private static readonly (string Path, Regex Marker, int Calls)[] ExpectedRunStartingFiles =
    [
        // The agent run endpoint and the AG-UI endpoint share one set of gates (AgentTurnService); each must call it.
        ("src/Tracon.AspNetCore/Internal/AgentTurnService.cs", StartMarker, 1),
        ("src/Tracon.AspNetCore/Endpoints/AgentEndpoints.cs", TurnGatesMarker, 1),
        ("src/Tracon.AGUI/Internal/AGUIRunEndpoint.cs", TurnGatesMarker, 1),
        ("src/Tracon.AspNetCore/Endpoints/WorkflowEndpoints.Execution.cs", StartMarker, 1),
        ("src/Tracon.AspNetCore/Endpoints/WorkflowEndpoints.Execution.cs", ResourceStartMarker, 2),
        ("src/Tracon.AspNetCore/Endpoints/TriggerEndpoints.cs", StartMarker, 1),
        ("src/Tracon.AspNetCore/OpenAICompat/OpenAIResponsesEndpoints.cs", StartMarker, 1),
        ("src/Tracon.AspNetCore/OpenAICompat/OpenAIChatCompletionsEndpoints.cs", StartMarker, 1),
        ("src/Tracon.AspNetCore/Endpoints/RunEndpoints.Operations.cs", ResourceStartMarker, 1),
    ];

    /// <summary>
    /// The files where the two external protocols, A2A and MCP, hand a call over to a run.
    /// </summary>
    /// <remarks>
    /// 🚨 A separate list from <see cref="ExpectedRunStartingFiles"/> on purpose: those files answer an HTTP
    /// status and carry the attribution check, which the attribution ratchet below demands of every entry there.
    /// An external call answers its protocol's own refusal, and neither file is an endpoint. Both ask the gate the
    /// moment their library calls them and not later: the A2A agent proxy before the run is recorded, and the MCP
    /// call-tool filter before the SDK's Tasks filter can create a task, because a task-mode call runs on a background
    /// task that has no request to name its caller from. One call each: a second one in the same file would ask the
    /// installation's handler twice for one call.
    /// </remarks>
    private static readonly (string Path, Regex Marker, int Calls)[] ExpectedExternalRunStartingFiles =
    [
        ("src/Tracon.AspNetCore/A2A/ExternalAgentProxy.cs", StartMarker, 1),
        ("src/Tracon.AspNetCore/McpServer/McpRunAuthorizationFilter.cs", StartMarker, 1),
    ];

    /// <summary>The files that reach a run's or a session's RESOURCES behind the same handler.</summary>
    /// <remarks>
    /// 🚨 <c>OpenAIConversationsEndpoints</c> joined later than
    /// it joined the ownership list below — the same file, the same
    /// miss, found twice. It first got Tracon's own ownership
    /// boundary and stopped there; the consumer's own
    /// <c>IRunAuthorizationHandler</c> was still never asked, so an
    /// installation whose handler refused <c>GET /api/sessions/{id}</c> had
    /// <c>GET /v1/conversations/{id}/items</c> hand over the same history.
    /// A surface can be half-gated, and finding one of its two gates is not
    /// evidence about the other.
    /// </remarks>
    private static readonly (string Path, Regex Marker, int Calls)[] ExpectedResourceFiles =
    [
        ("src/Tracon.AspNetCore/Endpoints/RunEndpoints.cs", ResourceMarker, 4),
        ("src/Tracon.AspNetCore/Endpoints/RunEndpoints.Operations.cs", ResourceMarker, 4),
        ("src/Tracon.AspNetCore/Endpoints/RunEndpoints.FeedbackAndStream.cs", ResourceMarker, 4),
        ("src/Tracon.AspNetCore/Endpoints/ObservabilityEndpoints.cs", ResourceMarker, 3),
        ("src/Tracon.AspNetCore/Endpoints/AttachmentEndpoints.cs", ResourceMarker, 4),
        ("src/Tracon.AspNetCore/Endpoints/ApprovalEndpoints.cs", ResourceMarker, 3),
        ("src/Tracon.AspNetCore/Endpoints/SessionEndpoints.cs", ResourceMarker, 4),
        // Two read checks: a run's pending requests and its answers (GET .../responses, the same 404 as the request list);
        // the tenant-wide list has its own call shape. The release of a locked answer asks for Cancel: it voids an
        // answer and starts no run.
        ("src/Tracon.AspNetCore/Endpoints/WorkflowEndpoints.Execution.cs", ResourceMarker, 4),
        ("src/Tracon.AspNetCore/Endpoints/WorkflowEndpoints.Streams.cs", ResourceMarker, 1),
        ("src/Tracon.AspNetCore/Endpoints/EvalEndpoints.cs", ResourceMarker, 2),
        // 🚨 moved the voice surface's gate calls into a SHARED helper so
        // that the conversation endpoint and the live endpoints deny with the same
        // bytes. The call did not disappear — it is now made once, here, on
        // behalf of both. A future voice endpoint that hand-rolls its own gate is
        // the regression this list still catches.
        ("src/Tracon.AspNetCore/Voice/VoiceEndpointGates.cs", ResourceMarker, 1),
        ("src/Tracon.AspNetCore/OpenAICompat/OpenAIConversationsEndpoints.cs", ResourceMarker, 3),
    ];

    /// <summary>
    /// The run-starting files that can name a SESSION, and therefore have to
    /// ask whose it is.
    /// </summary>
    /// <remarks>
    /// 🚨 <c>OpenAIConversationsEndpoints</c> is on this list because the
    /// change's own audit found it OUTSIDE it: <c>/v1/conversations/{id}</c>
    /// reaches the very same sessions under a different name, so while
    /// <c>GET /api/sessions/{id}</c> answered 404 for another user's session,
    /// <c>GET /v1/conversations/{id}/items</c> returned its whole history and
    /// <c>DELETE</c> removed it. The same class of miss the first run-ownership gate made and
    /// had to come back for — a compatibility surface is a surface.
    ///
    /// 🚨 Three run-starting files, not six. <c>TriggerEndpoints</c> and
    /// <c>OpenAIChatCompletionsEndpoints</c> pass <c>sessionId: null</c> to the
    /// authorization gate — they start sessionless runs and have no session to
    /// own. Listing them here would demand a call that could only ever be a
    /// no-op, and a no-op call is worse than none: the next reader would take
    /// it as evidence that those surfaces carry sessions. If either ever gains
    /// a session parameter, it belongs in this list, and the phase that adds it
    /// must say so in its handover note.
    /// </remarks>
    private static readonly (string Path, Regex Marker, int Calls)[] ExpectedSessionOwnershipFiles =
    [
        // The shared turn holds the run ownership check for the agent run endpoint and the AG-UI endpoint (see TurnGatesMarker).
        ("src/Tracon.AspNetCore/Internal/AgentTurnService.cs", OwnershipRunMarker, 1),
        ("src/Tracon.AspNetCore/Endpoints/WorkflowEndpoints.Execution.cs", OwnershipRunMarker, 1),
        ("src/Tracon.AspNetCore/OpenAICompat/OpenAIResponsesEndpoints.cs", OwnershipRunMarker, 1),
        ("src/Tracon.AspNetCore/Endpoints/SessionEndpoints.cs", OwnershipResourceMarker, 4),
        ("src/Tracon.AspNetCore/Voice/VoiceEndpointGates.cs", OwnershipResourceMarker, 1),
        ("src/Tracon.AspNetCore/OpenAICompat/OpenAIConversationsEndpoints.cs", OwnershipResourceMarker, 3),
    ];

    [Fact]
    public void Every_known_session_reaching_surface_still_calls_the_ownership_gate()
        => AssertEveryFileMatches(
            ExpectedSessionOwnershipFiles,
            "'SessionOwnershipGate.CheckRunSessionAsync(' or '.DeniesAsync(' — another user's session " +
            "can be read, continued, or spoken into there WITHOUT the per-user ownership boundary");

    [Fact]
    public void Every_known_run_starting_surface_still_calls_the_gate()
        => AssertEveryFileMatches(
            ExpectedRunStartingFiles,
            "the run-start gate — a run can start there WITHOUT going through the " +
            "installation's own IRunAuthorizationHandler");

    [Fact]
    public void Every_known_external_protocol_surface_still_calls_the_gate()
        => AssertEveryFileMatches(
            ExpectedExternalRunStartingFiles,
            "the run-start gate — an A2A message or an MCP tool call can start a run there WITHOUT going " +
            "through the installation's own IRunAuthorizationHandler");

    [Fact]
    public void Every_known_run_resource_surface_still_calls_the_gate()
        => AssertEveryFileMatches(
            ExpectedResourceFiles,
            "'RunAuthorizationGate.CheckRunResourceAsync(' or '.CheckSessionAsync(' — another user's run, " +
            "attachments, approvals, or session can be reached there WITHOUT going through the " +
            "installation's own IRunAuthorizationHandler");

    /// <summary>
    /// Every run-starting surface checks the run's attribution BEFORE the
    /// run starts, as many times as it starts a run. Only the agent run
    /// endpoint did; the workflow, replay, OpenAI-compatible and trigger
    /// endpoints started an unattributed run with <c>200</c> where the agent
    /// endpoint answered <c>400</c>. The count per file is the number of
    /// run-start gates that file carries in <see cref="ExpectedRunStartingFiles"/>,
    /// so a surface added there without its attribution check fails here too.
    /// </summary>
    [Fact]
    public void Every_known_run_starting_surface_checks_the_attribution()
        => AssertEveryFileMatches(
            [
                .. ExpectedRunStartingFiles
                    // The callers of the shared turn carry no attribution check of their own: AgentTurnService does, once.
                    .Where(static file => file.Marker != TurnGatesMarker)
                    .GroupBy(static file => file.Path, StringComparer.Ordinal)
                    .Select(static group => (group.Key, AttributionMarker, group.Sum(static file => file.Calls))),
            ],
            "'RunAttributionGate.Check(' or '.Validate(' — a run can start there with an attribution " +
            "that breaks a limit, unattributed, where the agent run endpoint answers 400");

    /// <summary>
    /// The two external protocols check the run's attribution too, in their own refusal shape and before the installation's
    /// handler is asked. They answer a protocol error and not a status, which is why they are not in the list above; an
    /// oversized label set was still dropped quietly when the run was recorded, where the agent run endpoint answers 400.
    /// </summary>
    [Fact]
    public void Every_external_run_starting_surface_checks_the_attribution()
        => AssertEveryFileMatches(
            [
                .. ExpectedExternalRunStartingFiles
                    .Select(static file => (file.Path, AttributionMarker, file.Calls)),
            ],
            "'RunAttributionGate.Validate(' — a run can start there with an attribution that breaks a limit, " +
            "unattributed, where the agent run endpoint answers 400");

    /// <summary>
    /// The drain refusal, in each surface's own protocol shape. A file
    /// counts one match per run it can start in this process.
    /// </summary>
    private static readonly Regex DrainMarker = new(
        @"DrainGate\s*\.\s*Check\s*\(|AgentTurnService\s*\.\s*CheckDrain\s*\(|OpenAICompatSupport\s*\.\s*DrainRefusal\s*\(|GetRequiredService<ITraconDrainState>\(\)\s*\.\s*IsDraining",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// Every surface that starts a run IN THIS PROCESS refuses it while the
    /// process drains. Only the agent run endpoint did; the workflow
    /// run, resume and respond endpoints, replay, both OpenAI-compatible
    /// endpoints, the MCP server's <c>tools/call</c>, A2A and the voice
    /// conversation socket started runs during a drain.
    /// </summary>
    /// <remarks>
    /// 🚨 <c>TriggerEndpoints</c> is NOT here on purpose: an inbound trigger only
    /// writes a job, and the job worker stops leasing while the process drains, so
    /// the job waits instead of being refused. The same holds for an eval run, a
    /// schedule trigger and an approval decision. A surface that starts a run
    /// itself belongs on this list; the phase that adds one must say so.
    /// </remarks>
    [Fact]
    public void Every_known_in_process_run_starting_surface_refuses_while_draining()
        => AssertEveryFileMatches(
            [
                ("src/Tracon.AspNetCore/Endpoints/AgentEndpoints.cs", DrainMarker, 1),
                ("src/Tracon.AGUI/Internal/AGUIRunEndpoint.cs", DrainMarker, 1),
                ("src/Tracon.AspNetCore/Endpoints/WorkflowEndpoints.Execution.cs", DrainMarker, 3),
                ("src/Tracon.AspNetCore/Endpoints/RunEndpoints.Operations.cs", DrainMarker, 1),
                ("src/Tracon.AspNetCore/OpenAICompat/OpenAIChatCompletionsEndpoints.cs", DrainMarker, 1),
                ("src/Tracon.AspNetCore/OpenAICompat/OpenAIResponsesEndpoints.cs", DrainMarker, 1),
                ("src/Tracon.AspNetCore/McpServer/CatalogToolCallHandler.cs", DrainMarker, 1),
                ("src/Tracon.AspNetCore/A2A/ExternalAgentProxy.cs", DrainMarker, 1),
                ("src/Tracon.AspNetCore/Voice/VoiceConversationEndpoint.cs", DrainMarker, 1),
            ],
            "the drain refusal — a run can start there while the process drains, and is cut off " +
            "when it stops");

    /// <summary>
    /// The voice conversation driver asks whether a run may start when the connection starts, before the host's own code is
    /// called, and before the turn and the opening prompt: three call sites of one method that asks the host once.
    /// </summary>
    [Fact]
    public void The_voice_conversation_asks_run_admission_at_its_start_and_before_each_run()
        => AssertEveryFileMatches(
            [
                ("src/Tracon.Core/Voice/VoiceHostContext.cs", AdmissionCheckMarker, 1),
                ("src/Tracon.Core/Voice/VoiceConversationDriver.Control.cs", HostRunCheckMarker, 1),
                ("src/Tracon.Core/Voice/VoiceConversationDriver.Control.cs", RunRefusalCallMarker, 1),
                ("src/Tracon.Core/Voice/VoiceConversationDriver.Turns.cs", RunRefusalCallMarker, 2),
            ],
            "the run check of the voice conversation — a connection or a turn that is not asked can run an agent its caller " +
            "may not run, or past the tenant's quota");

    /// <summary>Regression coverage for the scan itself, isolated from the real repository tree.</summary>
    /// <remarks>
    /// 🚨 The point is the split-phrase trap: a plain <c>Contains</c> would find NEITHER real
    /// call, because every call site wraps the line after the class name. A
    /// scan that silently matches nothing is a test that reports green while
    /// proving nothing, so both directions are asserted here.
    /// </remarks>
    [Fact]
    public void A_file_missing_the_call_is_reported_by_name()
    {
        var directory = Directory.CreateTempSubdirectory("tracon-run-auth-coverage-test");

        try
        {
            var withCall = Path.Combine(directory.FullName, "WithCall.cs");
            var withResourceCall = Path.Combine(directory.FullName, "WithResourceCall.cs");
            var withoutCall = Path.Combine(directory.FullName, "WithoutCall.cs");

            // Matches the real, two-line-wrapped call shape at every actual call site.
            File.WriteAllText(withCall, "if (await RunAuthorizationGate\n        .CheckRunAsync(handler, tenants)");
            File.WriteAllText(withResourceCall, "if (await RunAuthorizationGate\n        .CheckRunResourceAsync(handler, tenants)");
            File.WriteAllText(withoutCall, "// no call here");

            StartMarker.IsMatch(File.ReadAllText(withCall)).ShouldBeTrue();
            StartMarker.IsMatch(File.ReadAllText(withResourceCall)).ShouldBeFalse();
            StartMarker.IsMatch(File.ReadAllText(withoutCall)).ShouldBeFalse();

            ResourceMarker.IsMatch(File.ReadAllText(withResourceCall)).ShouldBeTrue();
            ResourceMarker.IsMatch(File.ReadAllText(withCall)).ShouldBeFalse();
            ResourceMarker.IsMatch(File.ReadAllText(withoutCall)).ShouldBeFalse();

            // The run-from-run marker must see the ACCESS argument, not just the
            // call: a resource call for any other access does not start a run.
            var replayCall = Path.Combine(directory.FullName, "ReplayCall.cs");
            File.WriteAllText(replayCall, "await RunAuthorizationGate\n    .CheckRunResourceAsync(\n        h,\n        t,\n        RunAccess.Start,");

            ResourceStartMarker.IsMatch(File.ReadAllText(replayCall)).ShouldBeTrue();
            ResourceStartMarker.IsMatch(File.ReadAllText(withResourceCall)).ShouldBeFalse();

            // 🚨 The gate counts, it does not merely detect. A marker
            // that matched only the FIRST call site would make every expected
            // count 1 and re-open the exact gap this ratchet closes, so the
            // counting behavior is asserted here rather than inferred from the
            // real tree's numbers.
            var threeCalls = Path.Combine(directory.FullName, "ThreeCalls.cs");
            File.WriteAllText(
                threeCalls,
                "await RunAuthorizationGate\n    .CheckSessionAsync(a);\n" +
                "await RunAuthorizationGate\n    .CheckSessionAsync(b);\n" +
                "await RunAuthorizationGate\n    .CheckRunResourceAsync(c);\n");

            ResourceMarker.Count(File.ReadAllText(threeCalls)).ShouldBe(3);
            ResourceMarker.Count(File.ReadAllText(withoutCall)).ShouldBe(0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Asserts each file still calls its gate the EXACT expected number of
    /// times.
    /// </summary>
    /// <remarks>
    /// 🚨 This used to assert PRESENCE, and presence is not coverage: a file
    /// holds one entry per marker while carrying many call sites, so deleting
    /// all but one left the gate green. MEASURED (2026-09-06):
    /// <c>RunEndpoints.cs</c> carries TWELVE resource checks — eleven could
    /// have been removed silently, and <c>OpenAIConversationsEndpoints.cs</c>
    /// carries three, the file that had to be fixed more than once.
    /// <para>
    /// The count is EXACT, not a floor. A floor would let an addition pay for
    /// a deletion and go green on a net zero, and the point of a ratchet on a
    /// security boundary is that changing it is deliberate: adding a gated
    /// endpoint here must be confirmed by a human updating the number, the
    /// same way <c>SourceLanguageTests</c>' baseline is. The failure message
    /// names the file and both numbers so the update takes one line.
    /// </para>
    /// </remarks>
    private static void AssertEveryFileMatches((string Path, Regex Marker, int Calls)[] expected, string message)
    {
        var root = FindRepositoryRoot();
        var wrong = new List<string>();

        foreach (var (relative, marker, calls) in expected)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

            File.Exists(path).ShouldBeTrue($"'{relative}' no longer exists; this gate has gone stale and must be updated.");

            var actual = marker.Count(File.ReadAllText(path));

            if (actual != calls)
            {
                wrong.Add($"{relative} (expected {calls}, found {actual})");
            }
        }

        wrong.ShouldBeEmpty(
            customMessage: $"The following endpoint file(s) no longer call {message} the expected number of " +
                           "times. A LOWER count means a call site was deleted and that surface is now " +
                           "ungated — restore it. A HIGHER count means a gated surface was added: confirm it " +
                           $"is correctly gated, then update the number here. {string.Join(", ", wrong)}");
    }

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
