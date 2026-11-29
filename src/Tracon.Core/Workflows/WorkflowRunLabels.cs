namespace Tracon;

/// <summary>
/// The one rule for the labels of a run that continues another: a resume and an answer.
/// </summary>
/// <remarks>
/// The caller's labels win (the attribution the host or the HTTP identity pipeline gives the call). A caller with none
/// continues the labels of the run it continues, so the whole chain stays under one domain record. The user is never
/// inherited: it is who acted.
/// </remarks>
internal static class WorkflowRunLabels
{
    /// <summary>Picks the labels a continuing run carries.</summary>
    /// <param name="caller">The caller's labels; <see langword="null"/> when it has none.</param>
    /// <param name="source">The labels of the run being continued.</param>
    /// <returns>The caller's labels when it has any; otherwise the source's.</returns>
    public static IReadOnlyDictionary<string, string>? Inherit(
        IReadOnlyDictionary<string, string>? caller,
        IReadOnlyDictionary<string, string>? source)
        => caller is { Count: > 0 } ? caller : source;
}
