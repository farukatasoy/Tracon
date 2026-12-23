using System.Text.Json;

namespace Tracon;

/// <summary>
/// The payload of a <see cref="JobHandlerKeys.Eval"/> job, and of an eval schedule:
/// <c>{"suiteName":"…","modelId"?:…,"numRepetitions"?:…,"agentVersion"?:…,"userId"?:…,"labels"?:{…}}</c>.
/// </summary>
/// <remarks>
/// <para>
/// One reader for every path that meets the payload: the eval run endpoint writes it, a schedule carries it, and the job
/// handler reads it back. They read it by the same rule, so a schedule the starter accepted is a job the handler can run.
/// </para>
/// <para>
/// <c>userId</c> and <c>labels</c> are the attribution the case runs replay: the worker sees no request, so the identity
/// travels in the job. <see cref="EvalRunStarter"/> writes the user it is given over any user the payload names; a schedule's
/// payload never decides it. A part that is malformed or breaks a limit on <see cref="RunLabels"/> is dropped when read,
/// never thrown on: a stored payload may come from an older build, and a throw would fail the job on every attempt.
/// </para>
/// </remarks>
/// <param name="SuiteName">The suite to run.</param>
/// <param name="ModelId">The model to measure instead of the agent's own, as written; read it as <see cref="MeasuredModel"/>.</param>
/// <param name="NumRepetitions">How many times each case runs, as written; <see langword="null"/> when absent.</param>
/// <param name="AgentVersion">The agent version to measure; <see langword="null"/> for the current one.</param>
internal sealed record EvalJobPayload(string SuiteName, string? ModelId, int? NumRepetitions, int? AgentVersion)
{
    /// <summary>The text of the refusal when a payload cannot be read.</summary>
    public const string MissingSuiteName =
        "The eval job payload must carry a 'suiteName' (string) field; 'numRepetitions' and 'agentVersion', when present, are whole numbers.";

    /// <summary>Gets the user the case runs are attributed to, or <see langword="null"/> for none.</summary>
    public string? UserId { get; init; }

    /// <summary>Gets the labels of the case runs, or <see langword="null"/> for none.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>
    /// Gets the model the case runs call instead of the agent's own; <see langword="null"/> for the agent's own, which a
    /// blank value also means.
    /// </summary>
    public string? MeasuredModel => string.IsNullOrWhiteSpace(ModelId) ? null : ModelId;

    /// <summary>Gets how many times each case runs: the written value, at least one.</summary>
    public int Repetitions => Math.Max(1, NumRepetitions ?? 1);

    /// <summary>Reads a payload.</summary>
    /// <param name="payload">The JSON payload.</param>
    /// <returns>
    /// The payload; <see langword="null"/> when it is not an object with a string <c>suiteName</c>, or when it carries a
    /// <c>numRepetitions</c> or an <c>agentVersion</c> that is a number but not a whole 32-bit one.
    /// </returns>
    public static EvalJobPayload? TryRead(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("suiteName", out var suiteNameElement) ||
            suiteNameElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var modelId = payload.TryGetProperty("modelId", out var modelElement) &&
            modelElement.ValueKind == JsonValueKind.String
            ? modelElement.GetString()
            : null;

        if (!TryReadWholeNumber(payload, "numRepetitions", out var numRepetitions) ||
            !TryReadWholeNumber(payload, "agentVersion", out var agentVersion))
        {
            return null;
        }

        return new EvalJobPayload(suiteNameElement.GetString()!, modelId, numRepetitions, agentVersion)
        {
            UserId = ReadUserId(payload),
            Labels = QueuedRunAttribution.ReadLabels(payload, out _),
        };
    }

    /// <summary>Says why a payload's <c>labels</c> cannot be used, for the endpoint that saves it.</summary>
    /// <param name="payload">The JSON payload.</param>
    /// <returns>The reason; <see langword="null"/> when the field is absent or valid.</returns>
    public static string? LabelsProblem(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        _ = QueuedRunAttribution.ReadLabels(payload, out var problem);

        return problem;
    }

    /// <summary>Writes the payload an eval job carries.</summary>
    /// <returns>The JSON payload.</returns>
    public JsonElement Write()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("suiteName", SuiteName);
            WriteNullable(writer, "modelId", ModelId);
            WriteNullable(writer, "numRepetitions", NumRepetitions);
            WriteNullable(writer, "agentVersion", AgentVersion);

            if (UserId is not null)
            {
                writer.WriteString("userId", UserId);
            }

            if (Labels is { Count: > 0 })
            {
                writer.WriteStartObject("labels");

                foreach (var (key, value) in Labels)
                {
                    writer.WriteString(key, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);

        return document.RootElement.Clone();
    }

    // A user that is not a string, is blank, or is longer than a run's user may be reads as none.
    private static string? ReadUserId(JsonElement payload)
        => payload.TryGetProperty("userId", out var element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is { } text
            && !string.IsNullOrWhiteSpace(text)
            && RunLabels.ValidateUserId(text) is null
            ? text
            : null;

    // A field that is absent or not a number reads as null, as it always has; a number that is not a whole 32-bit one
    // (1.5, 1e12) makes the payload unreadable instead of throwing out of the read.
    private static bool TryReadWholeNumber(JsonElement payload, string name, out int? value)
    {
        value = null;

        if (!payload.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number)
        {
            return true;
        }

        if (!element.TryGetInt32(out var number))
        {
            return false;
        }

        value = number;

        return true;
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, int? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }
}
