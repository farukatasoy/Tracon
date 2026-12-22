using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// A connection with a call that follows a task sends <c>tasks/cancel</c> when it closes, and a server that never answers
/// holds it to its connection limit. That wait is the connection's own: the pass that let the connection go publishes the
/// tool list and returns, neither another tenant nor the next pass waits for it, and disposing the catalog costs one
/// limit however many connections it closes.
/// </summary>
/// <remarks>
/// Every wait runs on a clock the test moves: a close whose server says nothing stays open until the test moves the clock.
/// </remarks>
public sealed class McpConnectionClosingTests
{
    private const string CancelDone = "{\"resultType\":\"complete\"}";

    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MinPoll = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData("deleted")]
    [InlineData("changed")]
    public async Task A_pass_publishes_without_waiting_for_the_connections_it_lets_go(string what)
    {
        await using var world = await World.StartAsync();
        await world.FollowATaskOnEachSilentServerAsync();
        await world.LetGoOfTheSilentServersAsync(what);
        world.Healthy.Tools = ["echo", "added"];

        await world.RefreshAsync();

        world.Catalog.ForTenant("beta").TryGet("srv_added", out _)
            .ShouldBeTrue("the other tenant's new list is published while the two servers stay silent");
        world.Catalog.ForTenant("default").TryGet("one_echo", out _).ShouldBe(string.Equals(what, "changed", StringComparison.Ordinal));

        await WaitUntil.TrueAsync(() => world.One.Cancels == 1 && world.Two.Cancels == 1, "both servers to be told");

        // The two closes are still open; the next pass does not wait for them either.
        world.Healthy.Tools = ["echo", "added", "later"];
        await world.RefreshAsync();

        world.Catalog.ForTenant("beta").TryGet("srv_later", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task Disposing_the_catalog_closes_the_connections_side_by_side()
    {
        await using var world = await World.StartAsync();
        await world.FollowATaskOnEachSilentServerAsync();

        var disposing = world.Catalog.DisposeAsync().AsTask();

        // Both servers are told while neither has answered.
        await WaitUntil.TrueAsync(
            () => world.One.Cancels == 1 && world.Two.Cancels == 1 && world.Clock.Pending.Count(limit => limit == ConnectionTimeout) >= 2,
            "both cancels and their limits");
        disposing.IsCompleted.ShouldBeFalse("disposing waits for the closes");

        // One limit for two servers.
        world.Clock.Advance(ConnectionTimeout);

        await disposing.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_deleted_servers_token_stays_until_its_open_task_is_cancelled()
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var world = await World.StartAsync(cancelAnswer: answer.Task);
        await world.FollowATaskOnEachSilentServerAsync();
        await world.LetGoOfTheSilentServersAsync("deleted");
        var key = new McpTenantServerKey("default", "one");

        await world.RefreshAsync();

        world.Registry.Bindings.Select(static binding => binding.Key)
            .ShouldContain(key, "the tasks/cancel still on its way is sent with this token");

        answer.SetResult(CancelDone);

        await WaitUntil.TrueAsync(
            () => !world.Registry.Bindings.Any(binding => binding.Key == key), "the token to be forgotten once the connection closed");
    }

    [Fact]
    public async Task A_pass_that_is_cancelled_still_closes_what_it_let_go()
    {
        await using var world = await World.StartAsync();
        await world.FollowATaskOnEachSilentServerAsync();
        await world.LetGoOfTheSilentServersAsync("changed");

        // The new definitions never finish listing, so the pass cannot publish.
        world.One.ListSilent = true;
        world.Two.ListSilent = true;
        using var stop = new CancellationTokenSource();

        var pass = world.Catalog.RefreshAsync(stop.Token).AsTask();
        await WaitUntil.TrueAsync(() => world.One.Lists == 2 && world.Two.Lists == 2, "the new definitions to be listing");
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(
            () => pass.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));

        await WaitUntil.TrueAsync(() => world.One.Cancels == 1 && world.Two.Cancels == 1, "the old connections to close");
    }

    [Fact]
    public async Task A_close_that_fails_is_logged_and_does_not_stop_the_others()
    {
        var log = new Recorder();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = new Closable(static () => throw new InvalidOperationException("the transport broke"));
        var slow = new Closable(() => new ValueTask(held.Task));
        var quick = new Closable(static () => ValueTask.CompletedTask);
        var retired = new McpRetiredConnections(log);

        foreach (var (name, connection) in new[] { ("failing", failing), ("slow", slow), ("quick", quick) })
        {
            retired.Queue(new McpTenantServerKey("acme", name), connection, static () => false);
        }

        var disposing = retired.DisposeAsync().AsTask();

        await WaitUntil.TrueAsync(() => failing.Started && slow.Started && quick.Started, "every close to start");
        disposing.IsCompleted.ShouldBeFalse("a close is still running");

        held.SetResult();
        await disposing.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        var message = log.Messages.ShouldHaveSingleItem();
        message.ShouldContain("'failing'", Case.Sensitive);
        message.ShouldContain("the transport broke", Case.Sensitive);
    }

    /// <summary>A connection whose close the test decides.</summary>
    private sealed class Closable(Func<ValueTask> close) : IAsyncDisposable
    {
        private volatile bool _started;

        public bool Started => _started;

        public ValueTask DisposeAsync()
        {
            _started = true;

            return close();
        }
    }

    private sealed class Recorder : ILogger
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => [.. _messages];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _messages.Enqueue(formatter(state, exception));
    }

    /// <summary>A scripted server: one task that never ends, and the answer it gives to <c>tasks/cancel</c>.</summary>
    private sealed class Script(Task<string?>? cancelAnswer)
    {
        private const string Stamp = "\"createdAt\":\"2026-12-22T00:00:00Z\",\"lastUpdatedAt\":\"2026-12-22T00:00:00Z\"";

        private int _cancels;
        private int _lists;
        private volatile string[] _tools = ["echo"];
        private volatile bool _listSilent;

        public int Cancels => Volatile.Read(ref _cancels);

        public int Lists => Volatile.Read(ref _lists);

        /// <summary>Whether <c>tools/list</c> from here on gets no answer.</summary>
        public bool ListSilent
        {
            set => _listSilent = value;
        }

        public IReadOnlyList<string> Tools
        {
            set => _tools = [.. value];
        }

        public Task<string?> AnswerAsync(string method, CancellationToken cancellationToken)
        {
            switch (method)
            {
                case "tools/list":
                    Interlocked.Increment(ref _lists);

                    if (_listSilent)
                    {
                        return Task.FromResult<string?>(null);
                    }

                    var tools = string.Join(
                        ',', _tools.Select(static name => "{\"name\":\"" + name + "\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}"));

                    return Task.FromResult<string?>("{\"tools\":[" + tools + "]}");

                case "tools/call":
                    return Task.FromResult<string?>("{\"resultType\":\"task\",\"taskId\":\"t-1\",\"status\":\"working\"," + Stamp + "}");

                case "tasks/get":
                    return Task.FromResult<string?>("{\"taskId\":\"t-1\",\"status\":\"working\"," + Stamp + "}");

                case "tasks/cancel":
                    Interlocked.Increment(ref _cancels);

                    // No answer at all leaves the request open until the server stops.
                    return cancelAnswer?.WaitAsync(cancellationToken) ?? Task.FromResult<string?>(null);

                default:
                    return Task.FromResult<string?>("{}");
            }
        }
    }

    /// <summary>A catalog with two servers of the default tenant and one of the tenant <c>beta</c>.</summary>
    private sealed class World : IAsyncDisposable
    {
        private const string Capabilities = """{"tools":{},"extensions":{"io.modelcontextprotocol/tasks":{}}}""";

        private readonly List<ScriptedMcpServer> _servers = [];
        private readonly InMemoryMcpServerStore _store = new();

        private World(Task<string?>? cancelAnswer)
        {
            One = new Script(cancelAnswer);
            Two = new Script(cancelAnswer);
            Healthy = new Script(cancelAnswer: null);
        }

        public Script One { get; }

        public Script Two { get; }

        public Script Healthy { get; }

        public ManualClock Clock { get; } = new();

        public McpOAuthTokenCacheRegistry Registry { get; } = new();

        public McpToolCatalog Catalog { get; private set; } = null!;

        public static async Task<World> StartAsync(Task<string?>? cancelAnswer = null)
        {
            var world = new World(cancelAnswer);
            var tenants = new InMemoryTenantStore();
            await tenants.SaveAsync(
                new TenantDescriptor { Id = Guid.NewGuid(), Slug = "beta", DisplayName = "beta" }, TestContext.Current.CancellationToken);

            await world.AddServerAsync("default", "one", world.One);
            await world.AddServerAsync("default", "two", world.Two);
            await world.AddServerAsync("beta", "srv", world.Healthy);

            world.Catalog = new McpToolCatalog(
                world._store,
                tenants,
                new EmptyMcpConfiguration(),
                Options.Create(new TraconOptions()),
                Options.Create(new TraconMcpOptions
                {
                    ConnectionTimeout = ConnectionTimeout,
                    EnableTasks = true,
                    TaskMinPollInterval = MinPoll,
                }),
                NullLoggerFactory.Instance,
                world.Registry,
                new AllowAllToolAuthorizationHandler(),
                McpToolPolicyTestGates.Open(),
                McpToolPolicyTestGates.NoApprovalPolicies(),
                NoOpToolArgumentsValidator.Instance,
                attribution: null,
                egressGuard: new EgressSocketGuard(static () => new EgressAddressPolicy(AllowPrivateNetworkTargets: true, AllowLoopback: true)),
                timeProvider: world.Clock);

            await world.RefreshAsync();

            return world;
        }

        /// <summary>Runs one pass; it has to end without the clock moving.</summary>
        public Task<McpRefreshOutcome> RefreshAsync()
            => Catalog.RefreshAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

        /// <summary>Starts one call on each silent server and waits until both follow their task.</summary>
        public async Task FollowATaskOnEachSilentServerAsync()
        {
            foreach (var name in new[] { "one_echo", "two_echo" })
            {
                Catalog.ForTenant("default").TryGet(name, out var declaration).ShouldBeTrue();
                var function = (AIFunction)declaration;
                var cancellationToken = TestContext.Current.CancellationToken;

                _ = Task.Run(
                    async () => await function.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), cancellationToken),
                    CancellationToken.None);
            }

            await WaitUntil.TrueAsync(
                () => Clock.Pending.Count(wait => wait == MinPoll) == 2, "both calls to wait for their first poll");
        }

        /// <summary>Deletes or changes the two silent servers.</summary>
        public async Task LetGoOfTheSilentServersAsync(string what)
        {
            foreach (var name in new[] { "one", "two" })
            {
                if (string.Equals(what, "deleted", StringComparison.Ordinal))
                {
                    await _store.DeleteAsync("default", name, TestContext.Current.CancellationToken);

                    continue;
                }

                var definition = (await _store.GetAsync("default", name, TestContext.Current.CancellationToken)).ShouldNotBeNull();
                await _store.SaveAsync(
                    definition with { Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Changed"] = "1" } },
                    TestContext.Current.CancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            var disposing = Catalog.DisposeAsync().AsTask();
            await Clock.AdvanceUntilAsync(disposing, within: ConnectionTimeout);
            await disposing;

            foreach (var server in _servers)
            {
                await server.DisposeAsync();
            }
        }

        private async Task AddServerAsync(string tenantId, string name, Script script)
        {
            var server = ScriptedMcpServer.Start(
                (method, _, _, cancellationToken) => script.AnswerAsync(method, cancellationToken), Capabilities);
            _servers.Add(server);

            await _store.SaveAsync(
                new McpServerDefinition
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Name = name,
                    Endpoint = server.Endpoint,
                    RequiresApproval = false,
                },
                TestContext.Current.CancellationToken);
        }
    }
}
