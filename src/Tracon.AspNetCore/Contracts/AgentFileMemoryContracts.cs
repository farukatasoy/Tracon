using System.ComponentModel;

namespace Tracon;

/// <summary>The files of an agent's file memory.</summary>
[Description("The files of an agent's file memory: every file of the agent's directory, which text search reads too.")]
internal sealed record AgentFileMemoryResponse
{
    /// <summary>Gets the agent the files belong to.</summary>
    [Description("Agent name.")]
    public required string AgentName { get; init; }

    /// <summary>Gets one page of the files, ordered by path.</summary>
    [Description("One page of the files, ordered by path, compared ordinally (by character code, the same on every database).")]
    public required IReadOnlyList<AgentFileMemoryFile> Files { get; init; }

    /// <summary>Gets the number of files of the whole directory.</summary>
    [Description("The number of files of the whole directory, whatever page was asked for.")]
    public required int TotalFiles { get; init; }

    /// <summary>Gets the size of the whole directory.</summary>
    [Description("The size of the whole directory: the UTF-8 bytes of the text of every file, whatever page was asked for.")]
    public required long TotalBytes { get; init; }
}

/// <summary>A file of an agent's file memory, without its content.</summary>
[Description("A file of an agent's file memory, without its content.")]
internal sealed record AgentFileMemoryFile
{
    /// <summary>Gets the path of the file inside the agent's directory.</summary>
    [Description("The path of the file inside the agent's directory, with '/' between directories and no leading '/'.")]
    public required string Path { get; init; }

    /// <summary>Gets the size of the file.</summary>
    [Description("The size of the file: the UTF-8 bytes of its text, whether or not its content is protected at rest.")]
    public required long Bytes { get; init; }

    /// <summary>Gets when the file last changed.</summary>
    [Description("When the file last changed. Null when the file store does not keep the time (the in-memory store and a file store the application brings).")]
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>The outcome of an erasure of an agent's file memory.</summary>
[Description("The outcome of an erasure of an agent's file memory.")]
internal sealed record AgentFileMemoryEraseResult
{
    /// <summary>Gets the number of files the call deleted.</summary>
    [Description("The number of files this call deleted. Zero when the agent had none.")]
    public required int DeletedFiles { get; init; }
}
