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
/// Tracon stops following before it ended gets <c>tasks/cancel</c>, sent without holding up the call that gave up.
/// </para>
/// <para>Every request goes through the connection's client, with its egress guard and response limit.</para>
/// </remarks>
internal sealed class McpTaskTool : DelegatingAIFunction
{
    /// <summary>How many times in a row <c>tasks/get</c> may fail before the call fails.</summary>
    internal const int MaxConsecutiveFailedPolls = 3;

    /// <summary>How many times a task may ask for input before the call fails.</summary>
    internal const int MaxInputRounds = 10;

    // The id is sent back in a header of every request about the task and written to the log.
    private const int MaxTaskIdLength = 1024;

    /// <summary>How much of a failed task's error text reaches the model and the run record.</summary>
    private const int MaxErrorBytes = 2048;

    private readonly McpClient _client;
    private readonly McpTaskContext _context;

    /// <summary>Wraps a discovered tool.</summary>
    /// <param name="remote">The tool as the MCP client discovered it, under its qualified name.</param>
    /// <param name="client">The connection's client.</param>
    /// <param name="context">The bounds and the services of the connection.</param>
    public McpTaskTool(McpClientTool remote, McpClient client, McpTaskContext context)
        : base(remote)
    {
        Remote = remote;
        _client = client;
        _context = context;
    }

    /// <summary>Gets the tool as the MCP client discovered it.</summary>
    public McpClientTool Remote { get; }

    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var outcome = await CreateAsync(arguments, cancellationToken).ConfigureAwait(false);

        if (!outcome.IsTask)
        {
            return ToToolResult(outcome.Result!);
        }

        var created = outcome.TaskCreated!;

        if (string.IsNullOrWhiteSpace(created.TaskId)
            || created.TaskId.Length > MaxTaskIdLength
            || created.TaskId.AsSpan().ContainsAnyInRange('\u0000', '\u001F'))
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
            ended = await FollowAsync(created, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Every other way out abandons a task that may still be running: the caller's cancellation or the task
            // timeout, a request for input nobody has answered, polls that fail, a closed connection.
            if (ended is null)
            {
                _context.Track(CancelAsync(created.TaskId));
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
            throw new TraconException(
                $"MCP server '{_context.ServerName}' completed the task of '{Name}' with a result that is not a tool result.",
                exception);
        }
    }

    private async ValueTask<ResultOrCreatedTask<CallToolResult>> CreateAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var request = new CallToolRequestParams { Name = Remote.ProtocolTool.Name, Arguments = ToArguments(arguments) };

        using var limit = new CancellationTokenSource(_context.CreationTimeout, _context.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        try
        {
            return await _client.CallToolAsTaskAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TraconToolTimeoutException(
                string.Create(CultureInfo.InvariantCulture, $"Tool '{Name}' did not complete within {_context.CreationTimeout.TotalSeconds:0.##}s."),
                exception)
            {
                ToolName = Name,
                Timeout = _context.CreationTimeout,
            };
        }
    }

    /// <summary>Polls an open task until it ends, answering the input it asks for.</summary>
    /// <returns>The terminal state: completed, failed or cancelled.</returns>
    private async Task<GetTaskResult> FollowAsync(CreateTaskResult created, CancellationToken cancellationToken)
    {
        var taskId = created.TaskId;
        var wait = Clamp(created.PollIntervalMs);
        var failures = 0;
        var rounds = 0;
        HashSet<string>? answered = null;

        while (true)
        {
            await Task.Delay(wait, _context.TimeProvider, cancellationToken).ConfigureAwait(false);
            ThrowIfConnectionClosed(cause: null);

            GetTaskResult state;

            try
            {
                state = await SendAsync(token => _client.GetTaskAsync(taskId, token), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
            {
                ThrowIfConnectionClosed(exception);

                if (++failures >= MaxConsecutiveFailedPolls)
                {
                    throw new TraconException(
                        $"MCP server '{_context.ServerName}' did not report the task of '{Name}': " +
                        $"{MaxConsecutiveFailedPolls} tasks/get requests in a row failed.",
                        exception);
                }

                _context.Logger.LogWarning(
                    exception,
                    "tasks/get for task {TaskId} of MCP server '{ServerName}' failed ({Failures} of {Limit} in a row).",
                    taskId,
                    _context.ServerName,
                    failures,
                    MaxConsecutiveFailedPolls);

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
                    var responses = await _client.ResolveInputRequestsAsync(open, cancellationToken).ConfigureAwait(false);
                    await SendInputAsync(taskId, responses, cancellationToken).ConfigureAwait(false);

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

    private async Task SendInputAsync(string taskId, IDictionary<string, InputResponse> responses, CancellationToken cancellationToken)
    {
        var update = new UpdateTaskRequestParams { TaskId = taskId, InputResponses = responses };

        try
        {
            await SendAsync(token => _client.UpdateTaskAsync(update, token), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // Not sent again: the answer is used once, and asking the handler a second time would decline it.
            ThrowIfConnectionClosed(exception);

            throw new TraconException(
                $"The input for the task of '{Name}' could not be sent to MCP server '{_context.ServerName}'.",
                exception);
        }
    }

    // One request about an open task, held to the connection timeout.
    private async Task<T> SendAsync<T>(Func<CancellationToken, ValueTask<T>> send, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(_context.RequestTimeout, _context.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        return await send(linked.Token).ConfigureAwait(false);
    }

    // Best effort, and never awaited by the call: the server is told the result will not be read, and a server that
    // does not answer cannot hold up the caller's own cancellation. The connection awaits it before it closes.
    private async Task CancelAsync(string taskId)
    {
        try
        {
            await SendAsync(token => _client.CancelTaskAsync(taskId, token), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _context.Logger.LogWarning(
                exception,
                "MCP server '{ServerName}' did not cancel task {TaskId}; it may keep running until its time-to-live ends.",
                _context.ServerName,
                taskId);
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

    private void ThrowIfConnectionClosed(Exception? cause)
    {
        if (_context.ConnectionClosed())
        {
            throw new TraconException(
                $"The connection to MCP server '{_context.ServerName}' was closed while Tracon waited for the task of " +
                $"'{Name}', so its result was not read. A refresh of the server list or a stopping host closed it.",
                cause);
        }
    }
}

/// <summary>What <see cref="McpTaskTool"/> needs from its connection.</summary>
/// <param name="ServerName">The server's configured name.</param>
/// <param name="CreationTimeout">The longest the request that opens a task may take: the tool timeout.</param>
/// <param name="RequestTimeout">The longest one request about an open task may take: the connection timeout.</param>
/// <param name="MinPollInterval">The shortest wait between two polls.</param>
/// <param name="MaxPollInterval">The longest wait between two polls.</param>
/// <param name="TimeProvider">The host's clock.</param>
/// <param name="ConnectionClosed">Tells whether the connection the tool calls through has been closed.</param>
/// <param name="Track">Hands the connection a cancel it must await before it closes.</param>
/// <param name="Logger">The connection's logger.</param>
internal sealed record McpTaskContext(
    string ServerName,
    TimeSpan CreationTimeout,
    TimeSpan RequestTimeout,
    TimeSpan MinPollInterval,
    TimeSpan MaxPollInterval,
    TimeProvider TimeProvider,
    Func<bool> ConnectionClosed,
    Action<Task> Track,
    ILogger Logger);
