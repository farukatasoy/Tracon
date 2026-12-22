using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace Tracon;

/// <summary>
/// Calls a remote MCP tool as a task (the MCP Tasks extension): the server answers <c>tools/call</c> with a task id and
/// Tracon polls <c>tasks/get</c> until the task ends.
/// </summary>
/// <remarks>
/// <para>
/// It sits directly around the discovered <see cref="McpClientTool"/>, inside <see cref="McpElicitingTool"/> and every
/// Tracon wrapper, and returns for a <see cref="CallToolResult"/> what <see cref="McpClientTool"/> returns for it, so a
/// tool gives the model the same result whether it ran as a task or not.
/// </para>
/// <para>
/// The server is not trusted to decide how long Tracon waits. Each wait it suggests is held between the two poll
/// intervals; the timeout wrapper outside ends the call at <see cref="TraconMcpOptions.TaskTimeout"/>; the request that
/// opens the task is cut at the tool timeout, so a server that opens no task is cut as before; each request about an
/// open task is cut at the connection timeout; input is asked for at most <see cref="MaxInputRounds"/> times. A task
/// Tracon stops following before it ended gets <c>tasks/cancel</c>, sent without holding up the call that gave up. A call
/// that gives up while the task is still being opened waits <see cref="AbandonedCreationGrace"/> for the server's answer,
/// to cancel the task it names, and only then cancels the request.
/// </para>
/// <para>
/// A closing connection stops the calls and waits for them (<see cref="McpOpenCalls"/>), so their <c>tasks/cancel</c>
/// reaches the server before the client closes.
/// </para>
/// <para>Every request goes through the connection's client, with its egress guard and response limit.</para>
/// <para>
/// With a progress listener (<see cref="McpProgressTool"/>), the request that opens the call carries a progress token,
/// so a server that answers directly is heard while it works. A server that opens a task reports nothing further: the
/// Tasks extension does not support progress notifications for tasks.
/// </para>
/// </remarks>
internal sealed class McpTaskTool : DelegatingAIFunction
{
    /// <summary>How many times in a row <c>tasks/get</c> may fail before the call fails.</summary>
    internal const int MaxConsecutiveFailedPolls = 3;

    /// <summary>How many times a task may ask for input before the call fails.</summary>
    internal const int MaxInputRounds = 10;

    /// <summary>
    /// How long the server's answer is waited for after the call gave up on the request that opens the task.
    /// </summary>
    internal static readonly TimeSpan AbandonedCreationGrace = TimeSpan.FromSeconds(5);

    // The id is sent back in a header of every request about the task and written to the log.
    private const int MaxTaskIdLength = 1024;

    /// <summary>How much of a failed task's error text reaches the model and the run record.</summary>
    private const int MaxErrorBytes = 2048;

    private readonly McpClient _client;
    private readonly McpTaskContext _context;
    private readonly IProgress<ProgressNotificationValue>? _progress;

    /// <summary>Wraps a discovered tool.</summary>
    /// <param name="remote">The tool as the MCP client discovered it, under its qualified name.</param>
    /// <param name="client">The connection's client.</param>
    /// <param name="context">The bounds and the services of the connection.</param>
    public McpTaskTool(McpClientTool remote, McpClient client, McpTaskContext context)
        : this(remote, client, context, progress: null)
    {
    }

    private McpTaskTool(McpClientTool remote, McpClient client, McpTaskContext context, IProgress<ProgressNotificationValue>? progress)
        : base(remote)
    {
        Remote = remote;
        _client = client;
        _context = context;
        _progress = progress;
    }

    /// <summary>Returns the tool as it is called by one call that listens for progress.</summary>
    /// <param name="progress">The call's listener.</param>
    /// <returns>A tool of its own for that call.</returns>
    public McpTaskTool WithProgress(IProgress<ProgressNotificationValue> progress)
        => new(Remote, _client, _context, progress);

    /// <summary>Gets the tool as the MCP client discovered it.</summary>
    public McpClientTool Remote { get; }

    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        // Held until this call needs the client no more, the tasks/cancel it sends included.
        var lease = _context.Calls.Enter();

        try
        {
            if (_context.Calls.Closing.IsCancellationRequested)
            {
                throw ConnectionClosed();
            }

            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _context.Calls.Closing);

            try
            {
                return await RunAsync(arguments, lease, stopping.Token).ConfigureAwait(false);
            }
            // The caller's own cancellation wins; a connection that closes under the call says so.
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && _context.Calls.Closing.IsCancellationRequested)
            {
                throw ConnectionClosed();
            }
        }
        finally
        {
            lease.Release();
        }
    }

    private async Task<object?> RunAsync(AIFunctionArguments arguments, McpOpenCalls.Lease lease, CancellationToken stopping)
    {
        var outcome = await OpenAsync(arguments, lease, stopping).ConfigureAwait(false);

        if (!outcome.IsTask)
        {
            return ToToolResult(outcome.Result!);
        }

        var created = outcome.TaskCreated!;

        if (!IsUsableTaskId(created.TaskId))
        {
            throw new TraconException(
                $"MCP server '{_context.ServerName}' answered the call to '{Name}' with a task that has no usable task id.");
        }

        if (_context.Logger.IsEnabled(LogLevel.Information))
        {
            _context.Logger.LogInformation(
                "MCP tool '{ToolName}' runs as task {TaskId} on server '{ServerName}'.",
                Name,
                created.TaskId,
                _context.ServerName);
        }

        GetTaskResult? ended = null;

        try
        {
            ended = await FollowAsync(created, stopping).ConfigureAwait(false);
        }
        finally
        {
            // Every other way out abandons a task that may still be running: the caller's cancellation or the task
            // timeout, a request for input nobody has answered, polls that fail, a closing connection.
            if (ended is null)
            {
                lease.LeaveBehind(CancelAsync(created.TaskId));
            }
        }

        return ended switch
        {
            CompletedTaskResult completed => ToToolResult(ReadResult(completed)),
            FailedTaskResult failed => throw new TraconException(
                $"The task of '{Name}' failed on MCP server '{_context.ServerName}': {Describe(failed.Error)}"),
            _ => throw new TraconException($"MCP server '{_context.ServerName}' cancelled the task of '{Name}'."),
        };
    }

    /// <summary>
    /// The result <see cref="McpClientTool"/> gives the model for a <see cref="CallToolResult"/> (SDK 2.5.0): the content
    /// as AI content when the result is nothing else, and the whole result as JSON otherwise.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <returns>The tool result.</returns>
    private static object ToToolResult(CallToolResult result)
    {
        var options = McpJsonUtilities.DefaultOptions;

        if (result.IsError is not true && result.StructuredContent is null && !HasApplicationMetadata(result.Meta))
        {
            if (result.Content is [var only] && only.ToAIContent(options) is { } single)
            {
                return single;
            }

            if (result.Content.Count > 1)
            {
                var contents = result.Content.Select(block => block.ToAIContent(options)).ToArray();

                if (Array.TrueForAll(contents, static content => content is not null))
                {
                    return contents;
                }
            }
        }

        return JsonSerializer.SerializeToElement(result, (JsonTypeInfo<CallToolResult>)options.GetTypeInfo(typeof(CallToolResult)));
    }

    private static bool HasApplicationMetadata(JsonObject? meta)
        => meta is not null && meta.Any(static entry => !string.Equals(entry.Key, "io.modelcontextprotocol/serverInfo", StringComparison.Ordinal));

    // The arguments go on the wire the way McpClientTool sends them.
    private static Dictionary<string, JsonElement> ToArguments(AIFunctionArguments arguments)
    {
        var typeInfo = McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(object));
        var converted = new Dictionary<string, JsonElement>(arguments.Count, StringComparer.Ordinal);

        foreach (var (name, value) in arguments)
        {
            converted.Add(name, value is JsonElement element ? element : JsonSerializer.SerializeToElement(value, typeInfo));
        }

        return converted;
    }

    private static string Describe(JsonElement error)
    {
        var text = error.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => null,
            JsonValueKind.Object when error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                => message.GetString(),
            _ => error.GetRawText(),
        };

        if (string.IsNullOrWhiteSpace(text))
        {
            return "the server gave no detail.";
        }

        var (kept, trimmed) = TextTrimming.Trim(text, MaxErrorBytes);

        return trimmed ? kept + "…" : kept;
    }

    private CallToolResult ReadResult(CompletedTaskResult completed)
    {
        // A completed task without a result object is not a success with nothing to say.
        if (completed.Result.ValueKind != JsonValueKind.Object)
        {
            throw new TraconException(
                $"MCP server '{_context.ServerName}' completed the task of '{Name}' with no result.");
        }

        var typeInfo = (JsonTypeInfo<CallToolResult>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(CallToolResult));

        try
        {
            return completed.Result.Deserialize(typeInfo)!;
        }
        catch (JsonException exception)
        {
            _context.Logger.LogWarning(
                "The result of the task of tool '{ToolName}' on MCP server '{ServerName}' could not be read: {Error}",
                Name,
                _context.ServerName,
                Brief(exception));
        }

        // Thrown without the cause, here and below: a server's text travels no further than the warning that cuts it.
        throw new TraconException(
            $"MCP server '{_context.ServerName}' completed the task of '{Name}' with a result that is not a tool result.");
    }

    // The request that opens the task is not cut when the run gives up: the server may already have opened a task, and
    // only its answer says which one to cancel (AbandonAsync).
    private async Task<ResultOrCreatedTask<CallToolResult>> OpenAsync(
        AIFunctionArguments arguments,
        McpOpenCalls.Lease lease,
        CancellationToken stopping)
    {
        var parameters = new CallToolRequestParams { Name = Remote.ProtocolTool.Name, Arguments = ToArguments(arguments) };

        // Listened to only while the request that opens the call is out: a task reports no progress.
        var listening = ListenForProgress(parameters);
        var limit = new CancellationTokenSource(_context.CreationTimeout, _context.TimeProvider);
        var request = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var handedOver = false;

        try
        {
            // Started in this flow, so the connection's elicitation handler sees the call scope of this call.
            var creation = _client.CallToolAsTaskAsync(parameters, request.Token).AsTask();

            try
            {
                return await creation.WaitAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                handedOver = true;
                lease.LeaveBehind(AbandonAsync(creation, request, limit));
                throw;
            }
        }
        catch (OperationCanceledException exception) when (limit.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            throw new TraconToolTimeoutException(
                string.Create(CultureInfo.InvariantCulture, $"Tool '{Name}' did not complete within {_context.CreationTimeout.TotalSeconds:0.##}s."),
                exception)
            {
                ToolName = Name,
                Timeout = _context.CreationTimeout,
            };
        }
        finally
        {
            if (listening is not null)
            {
                await listening.DisposeAsync().ConfigureAwait(false);
            }

            if (!handedOver)
            {
                request.Dispose();
                limit.Dispose();
            }
        }
    }

    // As McpClientTool does for a direct call: a token of this request's own, and a handler that passes its
    // notifications on until the registration is disposed.
    private IAsyncDisposable? ListenForProgress(CallToolRequestParams parameters)
    {
        if (_progress is not { } progress)
        {
            return null;
        }

        var token = new ProgressToken(Guid.NewGuid().ToString("N"));
        parameters.Meta = new JsonObject { ["progressToken"] = token.ToString() };

        var typeInfo = (JsonTypeInfo<ProgressNotificationParams>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ProgressNotificationParams));

        return _client.RegisterNotificationHandler(
            NotificationMethods.ProgressNotification,
            (notification, _) =>
            {
                if (notification.Params.Deserialize(typeInfo) is { } report && report.ProgressToken == token)
                {
                    progress.Report(report.Progress);
                }

                return ValueTask.CompletedTask;
            });
    }

    // The call gave up before the server answered: the answer is waited for a little longer so that a task it names
    // is cancelled, and past that the request is cancelled as any other abandoned request is, and the server told.
    private async Task AbandonAsync(
        Task<ResultOrCreatedTask<CallToolResult>> creation,
        CancellationTokenSource request,
        CancellationTokenSource limit)
    {
        try
        {
            using var grace = new CancellationTokenSource(AbandonedCreationGrace, _context.TimeProvider);
            var outcome = await creation.WaitAsync(grace.Token).ConfigureAwait(false);

            if (outcome.IsTask && IsUsableTaskId(outcome.TaskCreated!.TaskId))
            {
                await CancelAsync(outcome.TaskCreated.TaskId).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // The grace passed, or the request reached its limit or failed: no task is known to cancel.
            LogAbandoned(exception);
        }
        finally
        {
            await request.CancelAsync().ConfigureAwait(false);

            try
            {
                // The request is aborted (or, once its response has started, the server is sent notifications/cancelled);
                // the connection stays open until the request has ended.
                using var sending = new CancellationTokenSource(_context.RequestTimeout, _context.TimeProvider);
                await creation.WaitAsync(sending.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogAbandoned(exception);
            }

            request.Dispose();
            limit.Dispose();
        }
    }

    private void LogAbandoned(Exception exception)
    {
        if (_context.Logger.IsEnabled(LogLevel.Debug))
        {
            _context.Logger.LogDebug(
                "The request that opens a task of tool '{ToolName}' on MCP server '{ServerName}' was abandoned: {Error}",
                Name,
                _context.ServerName,
                Brief(exception));
        }
    }

    // A server's error text reaches a log only as far as a model would read it.
    internal static string Brief(Exception exception)
        => TextTrimming.Trim($"{exception.GetType().Name}: {exception.Message}", MaxErrorBytes).Text;

    // The id is sent back in a header of every request about the task and written to the log.
    private static bool IsUsableTaskId(string taskId)
        => !string.IsNullOrWhiteSpace(taskId)
            && taskId.Length <= MaxTaskIdLength
            && !taskId.AsSpan().ContainsAnyInRange('\u0000', '\u001F');

    /// <summary>Polls an open task until it ends, answering the input it asks for.</summary>
    /// <returns>The terminal state: completed, failed or cancelled.</returns>
    private async Task<GetTaskResult> FollowAsync(CreateTaskResult created, CancellationToken stopping)
    {
        var taskId = created.TaskId;
        var wait = Clamp(created.PollIntervalMs);
        var failures = 0;
        var rounds = 0;
        HashSet<string>? answered = null;

        while (true)
        {
            await Task.Delay(wait, _context.TimeProvider, stopping).ConfigureAwait(false);

            GetTaskResult? state = null;

            try
            {
                state = await SendAsync(token => _client.GetTaskAsync(taskId, token), stopping).ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, stopping))
            {
                ThrowIfConnectionClosed();
                failures++;

                _context.Logger.LogWarning(
                    "tasks/get for task {TaskId} of MCP server '{ServerName}' failed ({Failures} of {Limit} in a row): {Error}",
                    taskId,
                    _context.ServerName,
                    failures,
                    MaxConsecutiveFailedPolls,
                    Brief(exception));
            }

            if (state is null)
            {
                if (failures >= MaxConsecutiveFailedPolls)
                {
                    throw new TraconException(
                        $"MCP server '{_context.ServerName}' did not report the task of '{Name}': " +
                        $"{MaxConsecutiveFailedPolls} tasks/get requests in a row failed.");
                }

                continue;
            }

            failures = 0;

            if (state.PollIntervalMs is { } suggested)
            {
                wait = Clamp(suggested);
            }

            switch (state)
            {
                case CompletedTaskResult or FailedTaskResult or CancelledTaskResult:
                    return state;

                case InputRequiredTaskResult input:
                    var open = input.InputRequests?
                        .Where(request => answered?.Contains(request.Key) != true)
                        .ToDictionary(static request => request.Key, static request => request.Value, StringComparer.Ordinal);

                    if (open is not { Count: > 0 })
                    {
                        break;
                    }

                    if (++rounds > MaxInputRounds)
                    {
                        throw new TraconException(
                            $"The task of '{Name}' on MCP server '{_context.ServerName}' asked for input more than {MaxInputRounds} times.");
                    }

                    // The connection's elicitation handler answers, in this call's own flow: it reads the call
                    // scope McpElicitingTool opened, and suspends the call when the user has not answered yet.
                    var responses = await _client.ResolveInputRequestsAsync(open, stopping).ConfigureAwait(false);
                    await SendInputAsync(taskId, responses, stopping).ConfigureAwait(false);

                    answered ??= new HashSet<string>(StringComparer.Ordinal);
                    answered.UnionWith(responses.Keys);

                    break;

                case WorkingTaskResult:
                    break;

                default:
                    throw new TraconException(
                        $"MCP server '{_context.ServerName}' reported a task state Tracon does not know for '{Name}'.");
            }
        }
    }

    private async Task SendInputAsync(string taskId, IDictionary<string, InputResponse> responses, CancellationToken stopping)
    {
        var update = new UpdateTaskRequestParams { TaskId = taskId, InputResponses = responses };

        try
        {
            await SendAsync(token => _client.UpdateTaskAsync(update, token), stopping).ConfigureAwait(false);

            return;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, stopping))
        {
            ThrowIfConnectionClosed();

            _context.Logger.LogWarning(
                "tasks/update for task {TaskId} of MCP server '{ServerName}' failed: {Error}",
                taskId,
                _context.ServerName,
                Brief(exception));
        }

        // Not sent again: the answer is used once, and asking the handler a second time would decline it.
        throw new TraconException(
            $"The input for the task of '{Name}' could not be sent to MCP server '{_context.ServerName}'.");
    }

    // One request about an open task, held to the connection timeout.
    private async Task<T> SendAsync<T>(Func<CancellationToken, ValueTask<T>> send, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(_context.RequestTimeout, _context.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        return await send(linked.Token).ConfigureAwait(false);
    }

    // Best effort, and never awaited by the call: the server is told the result will not be read, and a server that
    // does not answer cannot hold up the caller's own cancellation. The connection waits for it before it closes.
    private async Task CancelAsync(string taskId)
    {
        try
        {
            await SendAsync(token => _client.CancelTaskAsync(taskId, token), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _context.Logger.LogWarning(
                "MCP server '{ServerName}' did not cancel task {TaskId}; it may keep running until its time-to-live ends: {Error}",
                _context.ServerName,
                taskId,
                Brief(exception));
        }
    }

    private TimeSpan Clamp(long? suggestedMilliseconds)
    {
        if (suggestedMilliseconds is not > 0)
        {
            return _context.MinPollInterval;
        }

        // Compared before the conversion: a server may suggest more than a TimeSpan can hold.
        if (suggestedMilliseconds.Value >= _context.MaxPollInterval.TotalMilliseconds)
        {
            return _context.MaxPollInterval;
        }

        var suggested = TimeSpan.FromMilliseconds(suggestedMilliseconds.Value);

        return suggested < _context.MinPollInterval ? _context.MinPollInterval : suggested;
    }

    private void ThrowIfConnectionClosed()
    {
        if (_context.Calls.Closing.IsCancellationRequested)
        {
            throw ConnectionClosed();
        }
    }

    private TraconException ConnectionClosed()
        => new(
            $"The connection to MCP server '{_context.ServerName}' was closed while Tracon waited for the task of " +
            $"'{Name}', so its result was not read. A changed, disabled or removed server, or a stopping host, closes it.");
}

/// <summary>What <see cref="McpTaskTool"/> needs from its connection.</summary>
/// <param name="ServerName">The server's configured name.</param>
/// <param name="CreationTimeout">The longest the request that opens a task may take: the tool timeout.</param>
/// <param name="RequestTimeout">The longest one request about an open task may take: the connection timeout.</param>
/// <param name="MinPollInterval">The shortest wait between two polls.</param>
/// <param name="MaxPollInterval">The longest wait between two polls.</param>
/// <param name="TimeProvider">The host's clock.</param>
/// <param name="Calls">The connection's calls; a closing connection stops them and waits for them.</param>
/// <param name="Logger">The connection's logger.</param>
internal sealed record McpTaskContext(
    string ServerName,
    TimeSpan CreationTimeout,
    TimeSpan RequestTimeout,
    TimeSpan MinPollInterval,
    TimeSpan MaxPollInterval,
    TimeProvider TimeProvider,
    McpOpenCalls Calls,
    ILogger Logger);
