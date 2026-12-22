namespace Tracon;

/// <summary>A follow-up turn of an <see cref="EvalCase"/>: a user message that continues the conversation.</summary>
/// <remarks>
/// <para>
/// The first turn of a case is its own <see cref="EvalCase.Query"/>. Each entry of
/// <see cref="EvalCase.FollowUpTurns"/> is one more user message, sent after the
/// answers of the turns before it: the agent sees those real answers, including
/// its own tool calls and their results, as the history of the conversation.
/// </para>
/// <para>
/// Every turn is judged on its own, with the suite's checks: the response is the
/// turn's answer, and <see cref="ExpectedOutput"/> and
/// <see cref="ExpectedToolCalls"/> are the turn's.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var draft = new EvalCaseDraft
/// {
///     Query = "Where is order ORD-1001?",
///     FollowUpTurns =
///     [
///         new EvalCaseTurn
///         {
///             Query = "Ship it to Ankara instead.",
///             ExpectedToolCalls = [new EvalExpectedToolCall { Name = "update_address" }],
///         },
///     ],
/// };
/// </code>
/// </example>
public sealed record EvalCaseTurn
{
    /// <summary>The user message of this turn. It cannot be empty.</summary>
    public required string Query { get; init; }

    /// <summary>The expected output of this turn's answer. Referenced by the <c>containsExpected</c> check.</summary>
    public string? ExpectedOutput { get; init; }

    /// <summary>
    /// The tool calls this turn's answer is expected to make. Read by the
    /// <c>toolCallArgsMatch</c> check, which matches them the way it matches a case's own.
    /// </summary>
    public IReadOnlyList<EvalExpectedToolCall> ExpectedToolCalls { get; init; } = [];
}
