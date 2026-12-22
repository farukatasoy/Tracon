using System.Text.Json;

namespace Tracon;

/// <summary>The result of one turn of a multi-turn <see cref="EvalCase"/>.</summary>
/// <remarks>
/// A turn that did not run has no result: after a turn whose run failed or stopped
/// at an approval, the later turns of the case are not sent.
/// </remarks>
public sealed record EvalTurnResult
{
    /// <summary>The position of the turn in the case, starting at 0: the case's own query.</summary>
    public required int Turn { get; init; }

    /// <summary>The identifier of the run record of this turn.</summary>
    public Guid? RunId { get; init; }

    /// <summary>Reports whether the turn passed all of the suite's checks.</summary>
    public required bool Passed { get; init; }

    /// <summary>The text output the agent produced for this turn.</summary>
    public string? Output { get; init; }

    /// <summary>Per-check score list of this turn (free-form JSON), shaped like a case result's score list.</summary>
    /// <remarks>
    /// An unset value is stored as the empty JSON array, never as
    /// <see cref="JsonValueKind.Undefined"/> - see <see cref="FreeFormJson"/>.
    /// </remarks>
    public JsonElement Scores
    {
        get;
        init => field = FreeFormJson.OrEmpty(value);
    } = FreeFormJson.Empty;

    /// <summary>The failure reason. Populated only when the turn did not pass.</summary>
    public string? FailureReason { get; init; }
}
