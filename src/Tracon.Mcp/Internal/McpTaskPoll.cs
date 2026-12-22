namespace Tracon;

/// <summary>
/// One <c>tasks/get</c> of an open task, and whether the server's answer to it made the MCP client ask again.
/// </summary>
/// <remarks>
/// <para>
/// The MCP client repeats any request whose result is <c>input_required</c>, at once and up to ten times, because that is how
/// a server asks for input in the middle of a call. The state of a task is not such a call: a task that waits for input says
/// so in its <c>status</c>. A server that answers <c>tasks/get</c> with that result was asked eleven times for each poll, with
/// no wait in between, whatever poll interval the installation set.
/// </para>
/// <para>
/// The client gives no switch for the repetition, so it is stopped where its second request leaves:
/// <see cref="McpTaskPollHandler"/> refuses a <c>tasks/get</c> that follows an answered one in the same poll. A request that is
/// sent again because the first was not answered (an OAuth challenge) passes.
/// </para>
/// <para>
/// Held in an <see cref="AsyncLocal{T}"/> that the poll loop opens in its own body. The write flows down: the client sends
/// its requests inside the flow of the call.
/// </para>
/// </remarks>
internal sealed class McpTaskPoll : IDisposable
{
    private static readonly AsyncLocal<McpTaskPoll?> Holder = new();

    private volatile bool _answered;
    private volatile bool _repeated;

    private McpTaskPoll()
    {
    }

    /// <summary>Gets the poll the current asynchronous flow belongs to, if any.</summary>
    public static McpTaskPoll? Current => Holder.Value;

    /// <summary>Gets whether the client tried to ask again after the server had answered.</summary>
    public bool Repeated => _repeated;

    /// <summary>Opens a poll. Call it from the body of the method that sends the request.</summary>
    /// <returns>The poll; dispose it when the request has ended.</returns>
    public static McpTaskPoll Begin()
    {
        var poll = new McpTaskPoll();
        Holder.Value = poll;

        return poll;
    }

    /// <summary>Notes that the server answered.</summary>
    public void Answered() => _answered = true;

    /// <summary>Tells whether another request may leave in this poll.</summary>
    /// <returns><see langword="false"/> when the server has answered already.</returns>
    public bool MaySend()
    {
        if (!_answered)
        {
            return true;
        }

        _repeated = true;

        return false;
    }

    /// <inheritdoc />
    public void Dispose() => Holder.Value = null;
}

/// <summary>Refuses a second <c>tasks/get</c> of one poll (<see cref="McpTaskPoll"/>).</summary>
internal sealed class McpTaskPollHandler : DelegatingHandler
{
    // The header names the method since the protocol revision that has tasks.
    private const string MethodHeader = "Mcp-Method";

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (McpTaskPoll.Current is not { } poll
            || !request.Headers.TryGetValues(MethodHeader, out var methods)
            || !methods.Contains("tasks/get", StringComparer.Ordinal))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (!poll.MaySend())
        {
            throw new HttpRequestException("The MCP server answered tasks/get with a request for input instead of the state of the task.");
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            poll.Answered();
        }

        return response;
    }
}
