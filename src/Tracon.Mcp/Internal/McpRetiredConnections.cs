using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The connections the catalog let go of, from the moment one leaves the catalog until it has closed.
/// </summary>
/// <remarks>
/// <para>
/// A connection with a call that follows a task waits for the <c>tasks/cancel</c> it sends, so a server that does not
/// answer holds its close for the length of that request's bound. That wait must not become another server's or another
/// tenant's: a refresh pass queues what it lets go, publishes the tool list, and then starts the closes side by side
/// without waiting for them. Disposing the catalog waits for all of them.
/// </para>
/// <para>A close that fails is logged: one broken connection neither stops the others nor goes unseen.</para>
/// </remarks>
internal sealed class McpRetiredConnections(ILogger logger) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly List<(McpTenantServerKey Key, IAsyncDisposable Connection, Func<bool> HasOpenCalls)> _queued = [];
    private readonly List<Task> _running = [];

    // The close of each connection that still had calls open when it started.
    private readonly Dictionary<McpTenantServerKey, Task> _closingWithOpenCalls = [];

    /// <summary>Takes the connection of <paramref name="key"/> out of <paramref name="connections"/> and queues it.</summary>
    /// <param name="connections">The catalog's connections.</param>
    /// <param name="key">The server.</param>
    /// <remarks>Both steps happen under one lock, so disposing does not miss a connection between them.</remarks>
    public void Retire(ConcurrentDictionary<McpTenantServerKey, McpConnection> connections, McpTenantServerKey key)
    {
        lock (_gate)
        {
            if (connections.TryRemove(key, out var connection))
            {
                Queue(key, connection, () => connection.HasOpenCalls);
            }
        }
    }

    /// <summary>Keeps a connection that has left the catalog until <see cref="CloseQueued"/> closes it.</summary>
    /// <param name="key">The server.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="hasOpenCalls">Whether a call still needs the connection, asked when its close starts.</param>
    public void Queue(McpTenantServerKey key, IAsyncDisposable connection, Func<bool> hasOpenCalls)
    {
        lock (_gate)
        {
            _queued.Add((key, connection, hasOpenCalls));
        }
    }

    /// <summary>Starts the close of every queued connection, side by side.</summary>
    public void CloseQueued()
    {
        lock (_gate)
        {
            foreach (var (key, connection, hasOpenCalls) in _queued)
            {
                var open = hasOpenCalls();
                var close = Run(key, () => connection.DisposeAsync().AsTask());

                if (open)
                {
                    _closingWithOpenCalls[key] = close;
                }
            }

            _queued.Clear();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> once a connection of <paramref name="key"/> that still had calls open has closed.
    /// </summary>
    /// <param name="key">The server.</param>
    /// <param name="work">The work.</param>
    /// <returns><see langword="false"/> when no such close is running; the caller then does the work itself.</returns>
    public bool TryRunAfterClose(McpTenantServerKey key, Func<Task> work)
    {
        lock (_gate)
        {
            if (!_closingWithOpenCalls.TryGetValue(key, out var close) || close.IsCompleted)
            {
                return false;
            }

            _ = Run(
                key,
                async () =>
                {
                    await close.ConfigureAwait(false);
                    await work().ConfigureAwait(false);
                });

            return true;
        }
    }

    /// <summary>Closes what is queued and waits for every close that is still running.</summary>
    /// <returns>A task that ends when they have all ended; a failed one is logged, not thrown.</returns>
    public async ValueTask DisposeAsync()
    {
        CloseQueued();
        Task[] running;

        lock (_gate)
        {
            running = [.. _running];
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    // On the pool, so that nothing of a close runs on the stack of the pass or under the lock. Called under the lock.
    private Task Run(McpTenantServerKey key, Func<Task> work)
    {
        var run = Task.Run(
            async () =>
            {
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
                {
                    // The text can carry what the server sent: cut it, as for every other message about a server.
                    logger.LogWarning(
                        "Closing the connection to MCP server '{ServerName}' of tenant '{TenantId}' failed: {Error}",
                        key.ServerName,
                        key.TenantId,
                        McpTaskTool.Brief(exception));
                }
            },
            CancellationToken.None);

        _running.RemoveAll(static task => task.IsCompleted);
        _running.Add(run);

        return run;
    }
}
