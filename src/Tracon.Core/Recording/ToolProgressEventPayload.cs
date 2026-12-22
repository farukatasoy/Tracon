using System.Globalization;

namespace Tracon;

/// <summary>
/// Builds the <see cref="RunEventCustomTypes.ToolProgress"/> event for one progress report an MCP server
/// sent about a tool call that is still running.
/// </summary>
/// <remarks>
/// <para>
/// The server is not trusted. The numbers are kept only when they can be written as JSON and mean something:
/// <see cref="IsReportable"/> refuses a progress value that is not a finite number of zero or more, and a
/// total that is not a finite number above zero is left out. The message is the server's free text; it is cut
/// like every other free text of an event (<see cref="ContentEventPayload.BuildFitting"/>), so the JSON
/// stays whole.
/// </para>
/// <para>
/// The event is written with <c>RecordToolPayloads</c> off too, because the numbers are not data of the
/// call; the writer then hands this builder no message.
/// </para>
/// </remarks>
internal static class ToolProgressEventPayload
{
    /// <summary>Tells whether a progress value can be recorded.</summary>
    /// <param name="progress">The value the server sent.</param>
    /// <returns><see langword="true"/> for a finite number of zero or more.</returns>
    public static bool IsReportable(float progress) => float.IsFinite(progress) && progress >= 0;

    /// <summary>Describes one progress report as a reserved <c>Custom</c> event draft.</summary>
    /// <param name="toolName">The tool the call runs.</param>
    /// <param name="toolCallId">The call's identity, or <see langword="null"/> when the loop did not call the tool.</param>
    /// <param name="progress">The progress; <see cref="IsReportable"/> must hold.</param>
    /// <param name="total">The total the server gave, or <see langword="null"/>.</param>
    /// <param name="message">The server's message, or <see langword="null"/> when there is none or it is not recorded.</param>
    /// <param name="maxPayloadLength">The writer's <c>MaxPayloadLength</c>, or zero or less for none.</param>
    /// <returns>The draft to append with the writer's reserved path.</returns>
    public static RunEventDraft Describe(
        string toolName,
        string? toolCallId,
        float progress,
        float? total,
        string? message,
        int maxPayloadLength = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolName);

        var known = total is { } given && float.IsFinite(given) && given > 0 ? given : (float?)null;
        var text = known is { } whole
            ? string.Create(CultureInfo.InvariantCulture, $"progress: {progress}/{whole}")
            : string.Create(CultureInfo.InvariantCulture, $"progress: {progress}");

        var payload = ContentEventPayload.BuildFitting(
            maxPayloadLength,
            string.IsNullOrEmpty(message) ? null : message,
            cut => ContentEventPayload.Build(writer =>
            {
                ContentEventPayload.WriteString(writer, "type", "tool_progress");
                writer.WriteNumber("progress", progress);

                if (known is { } value)
                {
                    writer.WriteNumber("total", value);
                }

                if (!string.IsNullOrEmpty(cut))
                {
                    ContentEventPayload.WriteString(writer, "message", cut);
                }
            }));

        return new RunEventDraft(RunEventType.Custom)
        {
            CustomType = RunEventCustomTypes.ToolProgress,
            ToolName = toolName,
            ToolCallId = toolCallId,
            Text = text,
            Payload = payload,
        };
    }
}
