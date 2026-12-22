using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace Tracon;

/// <summary>
/// The progress listener of one tool call: it takes the server's notifications without blocking and writes them to the
/// run's record at a bounded rate, from one task of its own.
/// </summary>
/// <remarks>
/// <para>
/// The server is not trusted. <see cref="Report"/> only compares and hands the value to a one-slot channel whose newest
/// value wins, so a server that reports thousands of times a second holds up neither the connection's receive loop nor
/// memory. A value that is not a finite number of zero or more, or that does not move past every value before it, is
/// dropped: the protocol requires progress to increase, and the SDK may deliver two notifications out of order.
/// </para>
/// <para>
/// The writer task writes at most <c>MaxEventsPerCall</c> events, with <c>MinInterval</c> between two of them; what
/// arrives in the pause replaces the waiting value. Disposing closes the listener: the value still waiting is written
/// (unless the call was cancelled) and nothing reported later is.
/// </para>
/// </remarks>
internal sealed class McpToolProgressPump : IProgress<ProgressNotificationValue>, IAsyncDisposable
{
    private readonly RunEventWriter _writer;
    private readonly string _toolName;
    private readonly string? _callId;
    private readonly McpToolProgressSettings _settings;
    private readonly CancellationToken _call;
    private readonly Channel<ProgressNotificationValue> _latest = Channel.CreateBounded<ProgressNotificationValue>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _closing = new();
    private readonly Lock _gate = new();
    private Task _writing = Task.CompletedTask;
    private float? _highest;

    private McpToolProgressPump(
        RunEventWriter writer,
        string toolName,
        string? callId,
        McpToolProgressSettings settings,
        CancellationToken call)
    {
        _writer = writer;
        _toolName = toolName;
        _callId = callId;
        _settings = settings;
        _call = call;
    }

    /// <summary>Creates a call's listener and starts its writer task.</summary>
    /// <param name="writer">The writer of the run that makes the call.</param>
    /// <param name="toolName">The qualified tool name.</param>
    /// <param name="callId">The call's identity, when the loop called the tool.</param>
    /// <param name="settings">The connection's progress settings.</param>
    /// <param name="call">The call's cancellation token; a cancelled call writes nothing more.</param>
    /// <returns>The listener; dispose it when the call ends.</returns>
    public static McpToolProgressPump Start(
        RunEventWriter writer,
        string toolName,
        string? callId,
        McpToolProgressSettings settings,
        CancellationToken call)
    {
        var pump = new McpToolProgressPump(writer, toolName, callId, settings, call);
        pump._writing = pump.WriteAsync();

        return pump;
    }

    /// <inheritdoc />
    public void Report(ProgressNotificationValue value)
    {
        if (!ToolProgressEventPayload.IsReportable(value.Progress))
        {
            return;
        }

        lock (_gate)
        {
            if (_highest is { } highest && value.Progress <= highest)
            {
                return;
            }

            // Refused only once the listener is closed: a late notification is dropped.
            if (_latest.Writer.TryWrite(value))
            {
                _highest = value.Progress;
            }
        }
    }

    /// <summary>Closes the listener and waits until what it still holds is written.</summary>
    /// <returns>The completion task.</returns>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _latest.Writer.TryComplete();
        }

        // Ends a pause between two events; the value waiting is written at once.
        await _closing.CancelAsync().ConfigureAwait(false);
        await _writing.ConfigureAwait(false);
        _closing.Dispose();
    }

    private async Task WriteAsync()
    {
        var written = 0;

        try
        {
            while (written < _settings.MaxEventsPerCall &&
                   await _latest.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                if (_call.IsCancellationRequested)
                {
                    break;
                }

                if (!_latest.Reader.TryRead(out var value))
                {
                    continue;
                }

                await _writer
                    .AppendToolProgressAsync(_toolName, _callId, value.Progress, value.Total, value.Message, _call)
                    .ConfigureAwait(false);

                if (++written < _settings.MaxEventsPerCall && !_closing.IsCancellationRequested)
                {
                    await Task.Delay(_settings.MinInterval, _settings.TimeProvider, _closing.Token)
                        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, _call))
        {
            // Observability never fails the call.
            _settings.Logger.LogWarning(
                exception,
                "The progress of tool '{ToolName}' could not be recorded for run {RunId}; the call continues.",
                _toolName,
                _writer.RunId);
        }
        catch (OperationCanceledException)
        {
            // The call was cancelled while an event was being written; there is nothing more to report.
        }
    }
}
