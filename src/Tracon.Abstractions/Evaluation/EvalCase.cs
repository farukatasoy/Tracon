namespace Tracon;

/// <summary>A single test case inside an <see cref="EvalSuite"/>.</summary>
/// <remarks>
/// A case is one turn - <see cref="Query"/> and its expectations - optionally
/// continued by <see cref="FollowUpTurns"/>. Read all turns in order with
/// <see cref="GetTurns"/>.
/// </remarks>
public sealed record EvalCase
{
    /// <summary>The largest number of turns a case may have: <see cref="Query"/> and its follow-up turns together.</summary>
    /// <remarks>
    /// Every turn sends the whole conversation so far again, so the tokens of a case
    /// grow with the square of its turn count.
    /// </remarks>
    public const int MaxTurns = 20;

    /// <summary>The case identifier.</summary>
    public Guid Id { get; init; }

    /// <summary>The identifier of the suite this case belongs to.</summary>
    public required Guid SuiteId { get; init; }

    /// <summary>The sequence number within the suite (starts at 0).</summary>
    public required int Seq { get; init; }

    /// <summary>The query text sent to the agent: the first turn of the case.</summary>
    public required string Query { get; init; }

    /// <summary>
    /// The expected output of the first turn. Referenced by the <c>containsExpected</c> check.
    /// </summary>
    public string? ExpectedOutput { get; init; }

    /// <summary>
    /// The tool calls the first turn expects, by name and optionally by arguments.
    /// </summary>
    /// <remarks>
    /// Referenced by the <c>toolCallArgsMatch</c> check. An empty list expects
    /// nothing, so that check passes. The <c>toolCalled</c> check does not read
    /// this field: it takes its tool names from its own <c>tools</c> field in the
    /// suite's <c>checks</c> definition.
    /// </remarks>
    public IReadOnlyList<EvalExpectedToolCall> ExpectedToolCalls { get; init; } = [];

    /// <summary>Text given to the model as extra context.</summary>
    /// <remarks>
    /// <para>
    /// The agent receives it through the document channel, ahead of
    /// <see cref="Query"/>: the case run builds the messages a production run
    /// with documents sends (see <see cref="AgentRunDocument"/>). Plain text
    /// goes as one document named <c>context</c>. Text made only of document
    /// channel blocks - what promoting a run with documents stores here, one
    /// <c>-----BEGIN TRACON DOCUMENT-----</c> block per document - goes back as
    /// one document per block, unchanged, so the case repeats the run's
    /// messages.
    /// </para>
    /// <para>
    /// The evaluator receives the same text as its context, for checks that
    /// judge an answer against reference material.
    /// </para>
    /// <para>
    /// A multi-turn case sends the context once, ahead of its first turn; every
    /// turn's evaluation receives it as context.
    /// </para>
    /// </remarks>
    public string? Context { get; init; }

    /// <summary>The run the case was generated from. <see langword="null"/> when hand-written.</summary>
    public Guid? SourceRunId { get; init; }

    /// <summary>The reason for promotion. <see langword="null"/> when hand-written.</summary>
    public EvalCaseSource? SourceKind { get; init; }

    /// <summary>The promotion time. <see langword="null"/> when hand-written.</summary>
    public DateTimeOffset? PromotedAt { get; init; }

    /// <summary>
    /// Values for the target agent's <see cref="AgentDefinition.Parameters"/>
    /// schema. <see langword="null"/> for an agent that declares no parameters.
    /// </summary>
    /// <remarks>
    /// Evaluating a parameterized agent without this field would run every
    /// case against unresolved <c>{{name}}</c> placeholders left literally in
    /// the instructions text - the same missing-parameter check that
    /// <c>POST /api/agents/{name}/run</c> applies also runs here, and a case
    /// missing a required value fails outright rather than running with a
    /// broken prompt.
    /// </remarks>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }

    /// <summary>
    /// The turns after the case's own query, in order. An empty list is a single-turn case.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each follow-up turn is sent with the earlier turns' real answers as history,
    /// and judged on its own. A turn whose run fails or stops at an approval ends the
    /// case; a turn whose check fails does not. The case passes only when every turn
    /// ran and passed. Turns run without a session, so an agent component that keeps
    /// its state in a session sees each turn as a new session.
    /// </para>
    /// <para>
    /// A case has at most <see cref="MaxTurns"/> turns in all, and no follow-up turn
    /// may have an empty query; a case that breaks either rule fails without reaching
    /// the model. An <see cref="IEvalStore"/> writes these turns with the case.
    /// </para>
    /// </remarks>
    public IReadOnlyList<EvalCaseTurn> FollowUpTurns { get; init; } = [];

    /// <summary>Every turn of the case in order: the case's own query and expectations first, then <see cref="FollowUpTurns"/>.</summary>
    /// <returns>A new list; a single-turn case answers one entry.</returns>
    public IReadOnlyList<EvalCaseTurn> GetTurns()
    {
        var turns = new List<EvalCaseTurn>(FollowUpTurns.Count + 1)
        {
            new() { Query = Query, ExpectedOutput = ExpectedOutput, ExpectedToolCalls = ExpectedToolCalls },
        };

        turns.AddRange(FollowUpTurns);

        return turns;
    }
}
