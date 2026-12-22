namespace Tracon;

/// <summary>
/// The reserved <c>Custom</c> events a stream shows while the run goes on, not only after it ends.
/// </summary>
/// <remarks>
/// The list is closed and lives here only: the run writer hands these events to the live hook
/// (<c>TraconRunOptions.AfterLiveSignalRecorded</c>), the native agent stream sends each as a <c>custom</c>
/// frame and the AG-UI stream as a <c>CUSTOM</c> event. Adding a type changes the wire contract of both
/// surfaces, so the type's own documentation and the endpoint description change with it. The three notices
/// the run stream sends right before <c>done</c> (<c>RunNoticeMirror</c>) are a different list.
/// </remarks>
internal static class RunLiveSignals
{
    /// <summary>Tells whether an event of this reserved custom type is sent live.</summary>
    /// <param name="customType">The event's <c>CustomType</c>.</param>
    /// <returns><see langword="true"/> when a stream sends it as the run records it.</returns>
    internal static bool IsLive(string? customType)
        => customType is RunEventCustomTypes.Citation
            or RunEventCustomTypes.Content
            or RunEventCustomTypes.Context
            or RunEventCustomTypes.ToolProgress;
}
