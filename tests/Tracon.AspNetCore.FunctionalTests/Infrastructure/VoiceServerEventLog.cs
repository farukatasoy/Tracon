using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// The order in which the server did things for one voice conversation: the frames it sent, the close, the records it wrote
/// and the observers it called.
/// </summary>
/// <remarks>
/// <para>
/// What a client reads says nothing about the order the server worked in: a frame that was sent early and one that was sent
/// late both arrive "some time" before the client looks. The order of a conversation's end is the promise being measured, so
/// it is read on the server's own side. <see cref="Attach"/> puts a wrapper around the socket the endpoint accepts; the store
/// and the observers of a test write into the same log.
/// </para>
/// <para>
/// An entry is one of <c>frame:&lt;type&gt;</c> (a text frame the server sent; <c>ended</c> carries its reason),
/// <c>close</c>, <c>store:&lt;end reason&gt;</c> and <c>observer:&lt;name&gt;:&lt;end reason&gt;</c>.
/// </para>
/// </remarks>
internal sealed class VoiceServerEventLog
{
    private readonly Lock _gate = new();
    private readonly List<string> _entries = [];

    /// <summary>Appends an entry.</summary>
    /// <param name="entry">The entry.</param>
    public void Add(string entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }

    /// <summary>Reads the entries so far.</summary>
    /// <returns>A copy, in the order they were written.</returns>
    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    /// <summary>Reads the entries that mark the end of a conversation, leaving the frames of the turns out.</summary>
    /// <returns>The <c>done</c> and <c>ended</c> frames, the close, the records and the observers, in order.</returns>
    public IReadOnlyList<string> Milestones()
        => [.. Snapshot().Where(static entry => entry is "frame:done" or "close"
            || entry.StartsWith("frame:ended", StringComparison.Ordinal)
            || entry.StartsWith("store", StringComparison.Ordinal)
            || entry.StartsWith("observer", StringComparison.Ordinal))];

    /// <summary>Wraps every socket the application accepts, so that what the server sends and when it closes are logged.</summary>
    /// <param name="app">The application; call after the endpoints are mapped, so that the middleware runs after the one that provides the socket.</param>
    public void Attach(WebApplication app)
        => app.Use(async (context, next) =>
        {
            if (context.Features.Get<IHttpWebSocketFeature>() is { IsWebSocketRequest: true } inner)
            {
                context.Features.Set<IHttpWebSocketFeature>(new LoggingFeature(inner, this));
            }

            await next(context);
        });

    private sealed class LoggingFeature(IHttpWebSocketFeature inner, VoiceServerEventLog log) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => inner.IsWebSocketRequest;

        public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
            => new LoggingWebSocket(await inner.AcceptAsync(context), log);
    }

    private sealed class LoggingWebSocket(WebSocket inner, VoiceServerEventLog log) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

        public override string? CloseStatusDescription => inner.CloseStatusDescription;

        public override WebSocketState State => inner.State;

        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort() => inner.Abort();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            log.Add("close");

            return inner.CloseAsync(closeStatus, statusDescription, cancellationToken);
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => inner.Dispose();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => inner.ReceiveAsync(buffer, cancellationToken);

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            => inner.ReceiveAsync(buffer, cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Record(messageType, buffer);

            return inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Record(messageType, buffer.Span);

            return inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken)
        {
            Record(messageType, buffer.Span);

            return inner.SendAsync(buffer, messageType, messageFlags, cancellationToken);
        }

        private void Record(WebSocketMessageType messageType, ReadOnlySpan<byte> payload)
        {
            if (messageType != WebSocketMessageType.Text)
            {
                return;
            }

            using var frame = JsonDocument.Parse(payload.ToArray());
            var type = frame.RootElement.GetProperty("type").GetString();

            log.Add(string.Equals(type, "ended", StringComparison.Ordinal)
                ? $"frame:ended:{frame.RootElement.GetProperty("reason").GetString()}"
                : $"frame:{type}");
        }
    }
}

/// <summary>A voice session store that keeps what it is given and writes into a <see cref="VoiceServerEventLog"/>.</summary>
/// <remarks>
/// It writes <c>store:&lt;end reason&gt;</c> for the record a conversation closes with and nothing for any other, and it
/// writes it when the write has FINISHED: a write that is held (<see cref="HoldClosingWrite"/>) has not happened yet, so the
/// log tells a frame sent while the record was still being written from one sent after.
/// </remarks>
internal sealed class LoggingVoiceSessionStore(VoiceServerEventLog log, bool failing = false) : IVoiceSessionStore
{
    private readonly Lock _gate = new();
    private readonly List<VoiceSessionRecord> _records = [];
    private readonly TaskCompletionSource _closingWriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _hold;

    /// <summary>Gets a task that completes when the write of a closing record has begun.</summary>
    public Task ClosingWriteEntered => _closingWriteEntered.Task;

    /// <summary>Makes the write of the closing record wait until <see cref="ReleaseClosingWrite"/>; call before the conversation ends.</summary>
    public void HoldClosingWrite() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Lets a held write finish.</summary>
    public void ReleaseClosingWrite() => _hold?.TrySetResult();

    /// <summary>Gets the records the store took, in order.</summary>
    public IReadOnlyList<VoiceSessionRecord> Records
    {
        get
        {
            lock (_gate)
            {
                return [.. _records];
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(VoiceSessionRecord record, CancellationToken cancellationToken = default)
    {
        if (record.EndedAt is not null)
        {
            _closingWriteEntered.TrySetResult();

            if (_hold is { } hold)
            {
                await hold.Task;
            }

            log.Add(failing ? $"store-failed:{record.EndReason}" : $"store:{record.EndReason}");
        }

        if (failing)
        {
            throw new IOException("the database is down");
        }

        lock (_gate)
        {
            _records.Add(record);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<VoiceSessionRecord>> QueryAsync(
        string tenantId,
        VoiceSessionQuery query,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<VoiceSessionRecord>>(
            [.. Records.Where(record => string.Equals(record.TenantId, tenantId, StringComparison.Ordinal))]);
}

/// <summary>An observer that notes what it is told, and can fail, hang or stay quiet on request.</summary>
internal sealed class RecordingVoiceSessionObserver(string name, VoiceServerEventLog? log = null) : IVoiceSessionObserver
{
    private readonly Lock _gate = new();
    private readonly List<VoiceSessionEnded> _calls = [];
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _tokenCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets or sets an exception to throw once the call is noted, instead of returning.</summary>
    public Exception? Throws { get; init; }

    /// <summary>Gets or sets whether the call waits for ever, until its token is cancelled.</summary>
    public bool Hangs { get; init; }

    /// <summary>Gets what the observer was told, in order.</summary>
    public IReadOnlyList<VoiceSessionEnded> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>Gets whether the token the observer was given was already cancelled when the call began.</summary>
    public bool TokenWasCancelledOnEntry { get; private set; }

    /// <summary>Gets a task that completes when the observer's token is cancelled while it hangs.</summary>
    public Task TokenCancelled => _tokenCancelled.Task;

    /// <summary>Waits until the observer has been called.</summary>
    /// <returns>The completion task.</returns>
    public Task EnteredAsync() => _entered.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

    /// <inheritdoc />
    public async ValueTask OnEndedAsync(VoiceSessionEnded ended, CancellationToken cancellationToken = default)
    {
        TokenWasCancelledOnEntry = cancellationToken.IsCancellationRequested;

        lock (_gate)
        {
            _calls.Add(ended);
        }

        log?.Add($"observer:{name}:{ended.Record.EndReason}{(ended.RecordSaved ? string.Empty : ":unsaved")}");
        _entered.TrySetResult();

        if (Throws is not null)
        {
            throw Throws;
        }

        if (Hangs)
        {
            // Nothing completes this wait but the token: the observer is as slow as the budget lets it be.
            var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetCanceled(),
                never);

            try
            {
                await never.Task;
            }
            catch (OperationCanceledException)
            {
                _tokenCancelled.TrySetResult();

                throw;
            }
        }
    }
}
