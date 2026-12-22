using System.Text.Json;
using AGUI.Abstractions;
using AGUI.Server;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Turns the result of a state tool into <c>STATE_SNAPSHOT</c> or <c>STATE_DELTA</c>.
/// </summary>
/// <remarks>
/// <para>
/// The SDK's own <c>MapResultAsStateSnapshot</c> takes a <see cref="JsonElement"/> and fails the stream on anything else.
/// Every tool registered in code answers with text, so the text is read here. A result that is not a state is not sent and
/// the run goes on: the model has read the result either way, and a wrong state on the screen is worse than an unchanged one.
/// </para>
/// </remarks>
internal static class AGUIStateEvents
{
    /// <summary>
    /// Binds the state tools of the endpoint to the converter's options.
    /// </summary>
    /// <param name="options">The converter's options.</param>
    /// <param name="settings">The endpoint's settings.</param>
    /// <param name="registry">The tools registered in code; only a server-side one can update the state.</param>
    /// <param name="logger">The logger of a result that is not a state.</param>
    /// <param name="runId">The run.</param>
    public static void Bind(
        AGUIStreamOptions options,
        AGUIEndpointSettings settings,
        IToolRegistry registry,
        ILogger logger,
        Guid runId)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(registry);

        if (settings.StateSnapshotTools.Count == 0 && settings.StateDeltaTools.Count == 0)
        {
            return;
        }

        foreach (var tool in registry.List())
        {
            if (tool.RunsOnClient)
            {
                continue;
            }

            var name = tool.Name;

            if (settings.StateSnapshotTools.Contains(name))
            {
                options.MapResult(name, result => Map(result, name, delta: false, logger, runId));
            }
            else if (settings.StateDeltaTools.Contains(name))
            {
                options.MapResult(name, result => Map(result, name, delta: true, logger, runId));
            }
        }
    }

    private static IEnumerable<BaseEvent> Map(FunctionResultContent result, string toolName, bool delta, ILogger logger, Guid runId)
    {
        if (TryRead(result, delta, out var state))
        {
            return delta ? [new StateDeltaEvent { Delta = state }] : [new StateSnapshotEvent { Snapshot = state }];
        }

        // Never the result itself: a tool's output is not for the log.
        logger.LogWarning(
            "The result of the state tool '{ToolName}' in run {RunId} is not {Expected}; no state event was sent.",
            toolName,
            runId,
            delta ? "a JSON Patch array" : "a JSON value");

        return [];
    }

    /// <summary>Reads the state a result carries.</summary>
    /// <param name="result">The result of the call.</param>
    /// <param name="delta">Whether a JSON Patch is expected.</param>
    /// <param name="state">The state.</param>
    /// <returns><see langword="true"/> when the result is one.</returns>
    internal static bool TryRead(FunctionResultContent result, bool delta, out JsonElement state)
    {
        ArgumentNullException.ThrowIfNull(result);

        state = default;

        if (result.Exception is not null)
        {
            return false;
        }

        var text = result.Result switch
        {
            string value => value,
            JsonElement element => element.GetRawText(),
            _ => null,
        };

        if (!TryParse(text, out var parsed))
        {
            return false;
        }

        // A tool that returns a string holding JSON answers with a JSON string: the JSON inside it is the state.
        if (parsed.ValueKind == JsonValueKind.String && !TryParse(parsed.GetString(), out parsed))
        {
            return false;
        }

        if (parsed.ValueKind == JsonValueKind.Null || IsTrimmed(parsed) || IsUnsupported(parsed))
        {
            return false;
        }

        if (delta && !IsPatch(parsed))
        {
            return false;
        }

        state = parsed;

        return true;
    }

    private static bool TryParse(string? text, out JsonElement element)
    {
        element = default;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            element = document.RootElement.Clone();

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The envelope a result over its byte limit is handed to the model in: {"truncated":true,"omittedBytes":n,"content":"…"}.
    // It is JSON, and it is not the tool's state.
    private static bool IsTrimmed(JsonElement element)
        => element.ValueKind == JsonValueKind.Object
            && element.EnumerateObject().Count() == 3
            && element.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True
            && element.TryGetProperty("omittedBytes", out var omitted) && omitted.ValueKind == JsonValueKind.Number
            && element.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String;

    // The stable text a result that could not be serialized is replaced with.
    private static bool IsUnsupported(JsonElement element)
        => element.ValueKind == JsonValueKind.Object
            && element.EnumerateObject().Count() == 1
            && element.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            && error.ValueEquals("tool_result_unsupported");

    private static bool IsPatch(JsonElement element)
        => element.ValueKind == JsonValueKind.Array
            && element.EnumerateArray().All(static operation =>
                operation.ValueKind == JsonValueKind.Object
                && operation.TryGetProperty("op", out var op) && op.ValueKind == JsonValueKind.String
                && operation.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String);
}
