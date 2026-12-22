namespace Tracon;

/// <summary>
/// Writes the frames of one run stream with ascending ids, from any flow that writes into it.
/// </summary>
/// <remarks>
/// The stream has more than one writer: the endpoint's own loop sends the updates, and the run sends its live
/// signals from inside a model call or a tool call, a tool's progress from a task of its own. Taking the id and
/// writing the frame under one gate keeps the ids in the order the client reads the frames.
/// </remarks>
internal sealed class FrameSequence(SseWriter writer) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _next;

    /// <summary>Writes one named frame.</summary>
    /// <param name="eventName">The SSE event name.</param>
    /// <param name="data">The frame's data.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The completion task.</returns>
    public async ValueTask WriteAsync(string eventName, string data, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await writer.WriteEventAsync(_next++, eventName, data, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}
