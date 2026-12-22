namespace Tracon;

/// <summary>
/// How Tracon records the progress an MCP server reports while one of its tools runs
/// (<see cref="TraconMcpOptions.ToolProgress"/>).
/// </summary>
/// <remarks>
/// <para>
/// While on, a <c>tools/call</c> request made inside a run carries a <c>progressToken</c>, and each
/// <c>notifications/progress</c> the server answers with becomes a <c>tracon.tool.progress</c> event of
/// that run (<see cref="RunEventCustomTypes.ToolProgress"/>): the console draws it on the tool's card, and
/// the run stream and the AG-UI stream send it while the call runs. While off, no token is sent.
/// </para>
/// <para>
/// The server is not trusted: a call writes at most <see cref="MaxEventsPerCall"/> events, no two closer
/// than <see cref="MinInterval"/>, so a server that reports thousands of times a second cannot fill the
/// run's record or a client's stream.
/// </para>
/// <para>
/// With <see cref="TraconMcpOptions.EnableTasks"/> on, no token is sent to a server that offers the MCP
/// Tasks extension, and its calls report no progress: the calls may run as tasks, the extension has no
/// progress notifications for a task, and a server that sends one from inside a task can fail the call.
/// </para>
/// </remarks>
public sealed class McpToolProgressOptions
{
    /// <summary>Whether progress is asked for and recorded. The default is <see langword="true"/>.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The most progress events one tool call writes. The default is 100: at the default
    /// <see cref="MinInterval"/> a call is reported for more than a minute and a half.
    /// </summary>
    /// <remarks>Used only while <see cref="Enabled"/> is on. Must be at least 1; any other value fails at startup.</remarks>
    public int MaxEventsPerCall { get; set; } = 100;

    /// <summary>
    /// The shortest time between two progress events of one call. The default is 1 second.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Of the values that arrive within the interval, the last one is written when it ends, or when the call
    /// ends first. Zero writes each value as it arrives, up to <see cref="MaxEventsPerCall"/>.
    /// </para>
    /// <para>
    /// Used only while <see cref="Enabled"/> is on. Must not be negative and at most about 49.7 days; any
    /// other value fails at startup.
    /// </para>
    /// </remarks>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromSeconds(1);
}
