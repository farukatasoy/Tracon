namespace Tracon;

/// <summary>
/// Writes the frames of one run stream with ascending ids, from any flow that writes into it.
/// </summary>
/// <remarks>
/// <para>
/// The stream has more than one writer: the endpoint's own loop sends the updates, and the run sends its live signals
/// from inside a model call or a tool call, a tool's progress from a task of its own. Taking the id and writing the frame
/// under one gate keeps the ids in the order the client reads the frames.
/// </para>
/// <para>
/// Disposing waits for the frame being written: a live signal given up on after the sink timeout may still hold the
/// gate when the endpoint returns. A write after that fails with <see cref="ObjectDisposedException"/>.
/// </para>
/// </remarks>
/// <param name="write">Writes one frame: id, event name, data.</param>
internal sealed class FrameSequence(Func<long, string, string, CancellationToken, Task> write) : IAsyncDisposable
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
            await write(_next++, eventName, data, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Waits for the frame being written and closes the gate.</summary>
    /// <returns>The completion task.</returns>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
