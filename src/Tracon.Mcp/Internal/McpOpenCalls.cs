using System.Collections.Concurrent;

namespace Tracon;

/// <summary>
/// The calls of one MCP connection that still need its client: a call that follows a task, and what it sends after it
/// gave up. The connection tells them it is closing and waits until each has let go before it closes the client.
/// </summary>
/// <remarks>
/// <para>
/// A call takes a lease before it uses the client and only then reads <see cref="Closing"/>: either it sees the
/// connection closing and stops, or the closing connection sees its lease and waits for it.
/// </para>
/// <para>
/// A call that leaves a request behind (a <c>tasks/cancel</c>) holds its lease until that request has ended. Every such
/// request is bounded, so a server that does not answer holds the connection no longer than those bounds.
/// </para>
/// </remarks>
internal sealed class McpOpenCalls : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Lease, byte> _leases = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly Lock _gate = new();
    private Task? _closed;

    /// <summary>Creates the set of a new connection.</summary>
    public McpOpenCalls() => Closing = _closing.Token;

    /// <summary>Cancelled when the connection starts to close.</summary>
    public CancellationToken Closing { get; }

    /// <summary>Whether a call still holds a lease, so closing the connection waits for it.</summary>
    public bool HasLeases => !_leases.IsEmpty;

    /// <summary>Takes a lease; the connection waits for it before it closes its client.</summary>
    /// <returns>The lease.</returns>
    public Lease Enter()
    {
        var lease = new Lease(this);
        _leases[lease] = 0;

        return lease;
    }

    /// <summary>Tells the calls the connection is closing and waits until each of them has let go.</summary>
    /// <returns>A task that ends when every lease has been released.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed ??= CloseAsync();
        }

        return new ValueTask(_closed);
    }

    private async Task CloseAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_leases.Keys.Select(static lease => lease.Released)).ConfigureAwait(false);
        _closing.Dispose();
    }

    /// <summary>One call's hold on the connection.</summary>
    internal sealed class Lease(McpOpenCalls owner)
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _leftBehind;

        /// <summary>Ends when the call has let go.</summary>
        public Task Released => _released.Task;

        /// <summary>Keeps the lease, after <see cref="Release"/>, until <paramref name="request"/> ends.</summary>
        /// <param name="request">A request the call no longer waits for; it must end on its own and not fault.</param>
        public void LeaveBehind(Task request) => _leftBehind = request;

        /// <summary>Lets go of the connection, once the request left behind (if any) has ended.</summary>
        public void Release()
        {
            if (_leftBehind is null || _leftBehind.IsCompleted)
            {
                End();

                return;
            }

            _ = _leftBehind.ContinueWith(
                static (_, state) => ((Lease)state!).End(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void End()
        {
            owner._leases.TryRemove(this, out _);
            _released.TrySetResult();
        }
    }
}
