using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A real MCP server on loopback that runs every <c>tools/call</c> of a task-aware client as a task, on the SDK's own
/// task store, and records what it was asked about the tasks.
/// </summary>
/// <remarks>
/// <c>ask_name</c> asks for a name while the task runs (the SDK turns the request into an <c>input_required</c> task) and
/// answers <c>hello {name}</c>, or <c>declined</c>. <c>hold</c> answers only when the test calls <see cref="Release"/>,
/// or ends when the task is cancelled. <see cref="Override"/> makes <c>tasks/get</c> report another state, which the
/// SDK's own tools cannot reach (a tool that throws ends a task as completed with an error result).
/// </remarks>
internal sealed class TaskMcpServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly TaskCompletionSource _release;

    private TaskMcpServer(WebApplication app, Uri endpoint, RecordingTaskStore store, TaskCompletionSource release)
    {
        _app = app;
        Endpoint = endpoint;
        Store = store;
        _release = release;
    }

    /// <summary>The MCP endpoint address.</summary>
    public Uri Endpoint { get; }

    /// <summary>What the server was asked about its tasks.</summary>
    public RecordingTaskStore Store { get; }

    /// <summary>Lets every held call answer.</summary>
    public void Release() => _release.TrySetResult();

    /// <summary>Starts a server.</summary>
    /// <returns>The running server.</returns>
    public static async Task<TaskMcpServer> StartAsync()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new RecordingTaskStore(new InMemoryMcpTaskStore { DefaultPollIntervalMs = 1000 });

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools(
            [
                McpServerTool.Create(
                    [Description("Greets the user by the name they give when asked.")] async (McpServer server, CancellationToken cancellationToken) =>
                    {
                        var answer = await server.ElicitAsync(
                            new ElicitRequestParams
                            {
                                Message = "What is your name?",
                                RequestedSchema = new ElicitRequestParams.RequestSchema
                                {
                                    Properties = { ["name"] = new ElicitRequestParams.StringSchema { Title = "name" } },
                                },
                            },
                            cancellationToken);

                        return answer.IsAccepted ? $"hello {answer.Content?["name"].GetString()}" : "declined";
                    },
                    new McpServerToolCreateOptions { Name = "ask_name" }),
                McpServerTool.Create(
                    [Description("Answers when the test lets it.")] async (CancellationToken cancellationToken) =>
                    {
                        await release.Task.WaitAsync(cancellationToken);

                        return "released";
                    },
                    new McpServerToolCreateOptions { Name = "hold" }),
            ])
            .WithTasks(store, options => options.ExecutionModeSelector = _ => McpTaskExecutionMode.Optional);

        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.MapMcp("/mcp");
        await app.StartAsync();

        return new TaskMcpServer(app, new Uri(app.Urls.First().TrimEnd('/') + "/mcp"), store, release);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>The SDK's in-memory task store, counting what reaches it.</summary>
    internal sealed class RecordingTaskStore(IMcpTaskStore inner) : IMcpTaskStore
    {
        private readonly ConcurrentQueue<string> _created = new();
        private readonly ConcurrentQueue<string> _cancelled = new();
        private int _gets;
        private int _updates;

        public event Action<InputResponseReceivedEventArgs>? InputResponseReceived
        {
            add => inner.InputResponseReceived += value;
            remove => inner.InputResponseReceived -= value;
        }

        /// <summary>Rewrites what <c>tasks/get</c> reports; <see langword="null"/> reports the store's own state.</summary>
        public Func<McpTaskInfo, McpTaskInfo>? Override { get; set; }

        /// <summary>The ids of the tasks created, in order.</summary>
        public IReadOnlyList<string> Created => [.. _created];

        /// <summary>
        /// The ids of the tasks a client asked to cancel. The SDK writes the cancel again when the task's own call ends,
        /// so each id is listed once.
        /// </summary>
        public IReadOnlyList<string> Cancelled => [.. _cancelled.Distinct(StringComparer.Ordinal)];

        public int Gets => Volatile.Read(ref _gets);

        public int Updates => Volatile.Read(ref _updates);

        public async Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken = default)
        {
            var task = await inner.CreateTaskAsync(cancellationToken);
            _created.Enqueue(task.TaskId);

            return task;
        }

        public async Task<McpTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _gets);
            var task = await inner.GetTaskAsync(taskId, cancellationToken);

            return task is not null && Override is { } rewrite ? rewrite(task) : task;
        }

        public Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken = default)
            => inner.SetCompletedAsync(taskId, result, cancellationToken);

        public Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken = default)
            => inner.SetFailedAsync(taskId, error, cancellationToken);

        public Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken = default)
        {
            _cancelled.Enqueue(taskId);

            return inner.SetCancelledAsync(taskId, cancellationToken);
        }

        public Task ResolveInputRequestsAsync(string taskId, IDictionary<string, InputResponse> inputResponses, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _updates);

            return inner.ResolveInputRequestsAsync(taskId, inputResponses, cancellationToken);
        }

        public Task SetInputRequestsAsync(string taskId, IDictionary<string, InputRequest> inputRequests, CancellationToken cancellationToken = default)
            => inner.SetInputRequestsAsync(taskId, inputRequests, cancellationToken);
    }
}
