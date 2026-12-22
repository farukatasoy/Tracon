using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>A consumer's own <see cref="ChatHistoryProvider"/> in the container, for an agent that a definition describes.</summary>
public sealed partial class EscapeHatchAgentTests
{
    /// <summary>
    /// The consumer's registration wins over Tracon's default, made before or after <c>AddTracon</c> and with SQL
    /// storage too. A definition agent then writes its history there, in the tenant of the run.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_consumers_history_provider_holds_a_definition_agents_history(bool registeredAfter, bool sqlStorage)
    {
        using var database = new TempSqliteDatabase("escape-history");
        var history = new ConsumerHistory();
        var model = new FakeModelProvider(ProviderName).EchoesUserMessage();

        await using var host = await StartHistoryAsync(model, history, registeredAfter, sqlStorage ? database : null);

        await TurnAsync(host, "tenant-a", "first from a");
        await TurnAsync(host, "tenant-a", "second from a");
        await TurnAsync(host, "tenant-b", "first from b");

        host.Services.GetRequiredService<ChatHistoryProvider>().ShouldBeSameAs(history);

        history.Stored.ShouldBe(
        [
            ("tenant-a", "first from a | Echo: first from a"),
            ("tenant-a", "second from a | Echo: second from a"),
            ("tenant-b", "first from b | Echo: first from b"),
        ]);

        // The second turn of the session read the first one back from the consumer's provider; the other tenant's
        // session of the same id read nothing.
        model.Requests.Count.ShouldBe(3);
        RequestText(model.Requests[1]).ShouldContain("first from a");
        RequestText(model.Requests[2]).ShouldBe("first from b");

        foreach (var (tenant, runs) in new[] { ("tenant-a", 2), ("tenant-b", 1) })
        {
            using (AmbientTenantScope.Begin(tenant))
            {
                var recorded = await RunsAsync(host);
                recorded.Count.ShouldBe(runs);
                recorded.ShouldAllBe(run => run.TenantId == tenant && run.Status == RunStatus.Completed);
            }
        }
    }

    [Theory]
    [InlineData(HistoryFailure.Read)]
    [InlineData(HistoryFailure.Write)]
    public async Task A_failing_history_provider_fails_the_run(HistoryFailure failure)
    {
        var history = new ConsumerHistory { Failure = failure };
        var model = new FakeModelProvider(ProviderName).EchoesUserMessage();

        await using var host = await StartHistoryAsync(model, history, registeredAfter: false, database: null);

        using var response = await PostRunAsync(
            host,
            new AgentRunRequest { Message = "hi", SessionId = "history-session" },
            "tenant-a");

        response.IsSuccessStatusCode.ShouldBeFalse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests.Count.ShouldBe(failure == HistoryFailure.Read ? 0 : 1);

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            (await RunsAsync(host)).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Failed);
        }
    }

    private static Task<TraconTestHost> StartHistoryAsync(
        IModelProvider model,
        ConsumerHistory history,
        bool registeredAfter,
        TempSqliteDatabase? database)
        => StartAsync(
            model,
            builder =>
            {
                if (registeredAfter)
                {
                    builder.Services.AddSingleton<ChatHistoryProvider>(history);
                }

                if (database is not null)
                {
                    builder.UseSqlite(database.ConnectionString);
                }

                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });
                builder.AddAgent(Definition());
            },
            services =>
            {
                if (!registeredAfter)
                {
                    services.AddSingleton<ChatHistoryProvider>(history);
                }
            });

    private static async Task TurnAsync(TraconTestHost host, string tenant, string message)
    {
        using var response = await PostRunAsync(
            host,
            new AgentRunRequest { Message = message, SessionId = "history-session" },
            tenant);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static string RequestText(Tracon.Testing.FakeModelRequest request)
        => string.Join(" | ", request.Messages.Where(static m => m.Role != ChatRole.System).Select(static m => m.Text));

    public enum HistoryFailure
    {
        None,
        Read,
        Write,
    }

    /// <summary>
    /// A history provider of a consumer's own: it keeps the lines of a session in the session's state bag, as the
    /// framework's providers do, and records what each turn stored and in which tenant.
    /// </summary>
    private sealed class ConsumerHistory : ChatHistoryProvider
    {
        private readonly ProviderSessionState<HistoryState> _state = new(
            static _ => new HistoryState(),
            nameof(ConsumerHistory),
            JsonSerializerOptions.Web);

        private readonly ConcurrentQueue<(string? Tenant, string Turn)> _stored = new();

        public HistoryFailure Failure { get; init; }

        public IReadOnlyList<(string? Tenant, string Turn)> Stored => [.. _stored];

        public override IReadOnlyList<string> StateKeys => [_state.StateKey];

        protected override ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(
            InvokingContext context,
            CancellationToken cancellationToken = default)
        {
            if (Failure == HistoryFailure.Read)
            {
                throw new InvalidOperationException("The history store is down.");
            }

            return new(_state.GetOrInitializeState(context.Session).Lines
                .Select(static line => new ChatMessage(line.FromUser ? ChatRole.User : ChatRole.Assistant, line.Text))
                .ToList());
        }

        protected override ValueTask StoreChatHistoryAsync(InvokedContext context, CancellationToken cancellationToken = default)
        {
            if (Failure == HistoryFailure.Write)
            {
                throw new InvalidOperationException("The history store is down.");
            }

            var turn = context.RequestMessages.Concat(context.ResponseMessages ?? []).ToList();
            var state = _state.GetOrInitializeState(context.Session);
            state.Lines.AddRange(turn.Select(static m => new HistoryLine(m.Role == ChatRole.User, m.Text)));
            _state.SaveState(context.Session, state);
            _stored.Enqueue((TraconRunContext.Current?.TenantId, string.Join(" | ", turn.Select(static m => m.Text))));

            return default;
        }

        private sealed class HistoryState
        {
            public List<HistoryLine> Lines { get; set; } = [];
        }

        private sealed record HistoryLine(bool FromUser, string Text);
    }
}
