using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Tracon;

/// <summary>
/// Serializes the follow-up turns of an eval case (<c>eval_cases.follow_up_turns</c>) and the turn results
/// of a case result (<c>eval_case_results.turn_results</c>) - <c>jsonb</c> in PostgreSQL, plain text in SQL
/// Server and SQLite, the convention <c>eval_cases.parameters</c> uses.
/// </summary>
/// <remarks>
/// <para>
/// A single-turn case and its result store <c>NULL</c>, so their rows look like the rows written before
/// the columns existed.
/// </para>
/// <para>
/// Follow-up turns that are there and cannot be read never become "no follow-up turn": a case would pass
/// on its first turn alone and measure less than it was written to measure. They read as a follow-up turn
/// with an empty query, which the eval refuses to run; the listing still works. Turn results are a record
/// of a run that already happened and whose outcome the row states on its own, so an unreadable entry is
/// left out.
/// </para>
/// </remarks>
internal static class EvalTurnsCodec
{
    /// <summary>Serializes follow-up turns to JSON text.</summary>
    /// <param name="turns">The turns. <see langword="null"/> or empty produces <see langword="null"/>.</param>
    public static string? SerializeTurns(IReadOnlyList<EvalCaseTurn>? turns)
    {
        if (turns is null or { Count: 0 })
        {
            return null;
        }

        return Write(writer =>
        {
            foreach (var turn in turns)
            {
                writer.WriteStartObject();
                writer.WriteString("query", turn.Query);

                if (turn.ExpectedOutput is not null)
                {
                    writer.WriteString("expectedOutput", turn.ExpectedOutput);
                }

                // The same text eval_cases.expected_tool_calls holds, nested.
                if (ExpectedToolCallsCodec.Serialize(turn.ExpectedToolCalls) is { } calls)
                {
                    writer.WritePropertyName("expectedToolCalls");
                    writer.WriteRawValue(calls);
                }

                writer.WriteEndObject();
            }
        });
    }

    /// <summary>Reads the follow-up turns of a case row.</summary>
    /// <param name="json">The column; <see langword="null"/> or empty is a single-turn case.</param>
    /// <returns>The turns; an empty list for a single-turn case.</returns>
    public static IReadOnlyList<EvalCaseTurn> DeserializeTurns(string? json)
    {
        if (json is not { Length: > 0 })
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);

            return document.RootElement.ValueKind == JsonValueKind.Array
                ? [.. document.RootElement.EnumerateArray().Select(ReadTurn)]
                : [Unreadable()];
        }
        catch (JsonException)
        {
            return [Unreadable()];
        }
    }

    /// <summary>Serializes turn results to JSON text.</summary>
    /// <param name="results">The results. <see langword="null"/> or empty produces <see langword="null"/>.</param>
    public static string? SerializeResults(IReadOnlyList<EvalTurnResult>? results)
    {
        if (results is null or { Count: 0 })
        {
            return null;
        }

        return Write(writer =>
        {
            foreach (var result in results)
            {
                writer.WriteStartObject();
                writer.WriteNumber("turn", result.Turn);

                if (result.RunId is { } runId)
                {
                    writer.WriteString("runId", runId);
                }

                writer.WriteBoolean("passed", result.Passed);

                if (result.Output is not null)
                {
                    writer.WriteString("output", result.Output);
                }

                writer.WritePropertyName("scores");
                result.Scores.WriteTo(writer);

                if (result.FailureReason is not null)
                {
                    writer.WriteString("failureReason", result.FailureReason);
                }

                writer.WriteEndObject();
            }
        });
    }

    /// <summary>Reads the turn results of a case result row.</summary>
    /// <param name="json">The column; <see langword="null"/> or empty is a single-turn case.</param>
    /// <returns>The readable entries, in order.</returns>
    public static IReadOnlyList<EvalTurnResult> DeserializeResults(string? json)
    {
        if (json is not { Length: > 0 })
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);

            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var results = new List<EvalTurnResult>();

            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (TryReadResult(entry) is { } result)
                {
                    results.Add(result);
                }
            }

            return results;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Write(Action<Utf8JsonWriter> writeElements)
    {
        var buffer = new ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writeElements(writer);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static EvalCaseTurn ReadTurn(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("query", out var query) ||
            query.ValueKind != JsonValueKind.String)
        {
            return Unreadable();
        }

        return new EvalCaseTurn
        {
            Query = query.GetString()!,
            ExpectedOutput = entry.TryGetProperty("expectedOutput", out var output) && output.ValueKind == JsonValueKind.String
                ? output.GetString()
                : null,

            // An unreadable list of calls reads the way the case's own column does: it fails the check.
            ExpectedToolCalls = entry.TryGetProperty("expectedToolCalls", out var calls)
                ? ExpectedToolCallsCodec.Deserialize(calls.GetRawText(), legacyNames: null)
                : [],
        };
    }

    private static EvalCaseTurn Unreadable() => new() { Query = string.Empty };

    private static EvalTurnResult? TryReadResult(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("turn", out var turn) ||
            turn.ValueKind != JsonValueKind.Number ||
            !turn.TryGetInt32(out var position) ||
            !entry.TryGetProperty("passed", out var passed) ||
            passed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return null;
        }

        return new EvalTurnResult
        {
            Turn = position,
            RunId = entry.TryGetProperty("runId", out var runId) && runId.ValueKind == JsonValueKind.String && runId.TryGetGuid(out var id)
                ? id
                : null,
            Passed = passed.GetBoolean(),
            Output = entry.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String
                ? output.GetString()
                : null,
            Scores = entry.TryGetProperty("scores", out var scores) ? scores.Clone() : default,
            FailureReason = entry.TryGetProperty("failureReason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString()
                : null,
        };
    }
}
