using System.ComponentModel;

namespace Tracon;

/// <summary>The files of a session's workspace and the quota they use.</summary>
[Description("The files of a session's workspace and the quota they use.")]
internal sealed record SessionWorkspaceResponse
{
    /// <summary>Gets the session the workspace belongs to.</summary>
    [Description("Session identifier.")]
    public required string SessionId { get; init; }

    /// <summary>Gets one page of the files, ordered by agent and then by path.</summary>
    [Description(
        "One page of the files, ordered by agent and then by path, both compared ordinally (by character code, the same\n" +
        "on every database).")]
    public required IReadOnlyList<SessionWorkspaceFile> Files { get; init; }

    /// <summary>Gets the number of files in the whole workspace.</summary>
    [Description("The number of files in the whole workspace, whatever page was asked for.")]
    public required int TotalFiles { get; init; }

    /// <summary>Gets what the workspace uses against its limits.</summary>
    [Description("What the workspace uses against its limits, counted the way a write is checked.")]
    public required SessionWorkspaceUsage Usage { get; init; }
}

/// <summary>A file of a session's workspace, without its content.</summary>
[Description("A file of a session's workspace, without its content.")]
internal sealed record SessionWorkspaceFile
{
    /// <summary>Gets the agent whose workspace holds the file.</summary>
    [Description("The agent whose workspace holds the file. Each agent of a session has a workspace of its own.")]
    public required string Agent { get; init; }

    /// <summary>Gets the path of the file inside the agent's workspace.</summary>
    [Description("The path of the file inside the agent's workspace, with '/' between directories and no leading '/'.")]
    public required string Path { get; init; }

    /// <summary>Gets the size of the file.</summary>
    [Description("The size of the file: the UTF-8 bytes of its text, whether or not its content is protected at rest.")]
    public required long Bytes { get; init; }

    /// <summary>Gets when the file last changed.</summary>
    [Description("When the file last changed. Null when the file store does not keep the time (one the application brings).")]
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>What a session's workspace uses against its limits.</summary>
[Description("What a session's workspace uses against its limits.")]
internal sealed record SessionWorkspaceUsage
{
    /// <summary>Gets the number of files of the session.</summary>
    [Description("The number of files of the session, every agent included.")]
    public required int SessionFiles { get; init; }

    /// <summary>Gets what the files of the session use.</summary>
    [Description(
        "What the files of the session use against 'maxSessionBytes': the UTF-8 bytes of their text and a fixed\n" +
        "amount for each file. A write is refused when this number and what it adds would pass the limit.")]
    public required long SessionBytes { get; init; }

    /// <summary>Gets the limit of one session.</summary>
    [Description("The limit of one session, in the unit of 'sessionBytes'.")]
    public required long MaxSessionBytes { get; init; }

    /// <summary>Gets what the workspaces of the whole tenant use.</summary>
    [Description(
        "What the workspaces of the whole tenant use, in the unit of 'sessionBytes'. Null when session ownership is on\n" +
        "and the caller does not satisfy the session management policy: the total would show how much other users keep.")]
    public long? TenantBytes { get; init; }

    /// <summary>Gets the limit of the tenant.</summary>
    [Description("The limit of the workspaces of the whole tenant, in the unit of 'sessionBytes'.")]
    public required long MaxTenantBytes { get; init; }

    /// <summary>Gets the limit of one file.</summary>
    [Description("The limit of one file: the UTF-8 bytes of its text.")]
    public required long MaxFileBytes { get; init; }
}
