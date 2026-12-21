using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
// Same rationale as AgentExtensionRunTests.cs: the package's Tracon.Testing.TraconTestHost and
// this project's own TraconTestHost share a name.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

// MAAI001: AgentFileStore and FileAccessProvider are marked "evaluation purposes only" - the same
// rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The continuation of an interrupted run of an agent with a session workspace: a file call the interrupted run recorded
/// is answered from the record and asks no one again; a file call it did not record runs live and asks for approval.
/// </summary>
/// <remarks>
/// The crashed run is seeded (a <c>Running</c> row with a stale start, its input and its recorded calls), as in
/// <see cref="RunContinuationTests"/>; the reconciler, the job queue, the compiled agent, the approval mailbox and the
/// file store all run for real. The file store counts its writes: a played-back call never reaches it.
/// </remarks>
public sealed class RunContinuationWorkspaceTests
{
    private const string AgentName = "drafter";
    private const string ProviderName = "continued-files-model";
    private const string SessionId = "session-under-test";
    private const string FileName = "notes.md";
    private const string RecordedContent = "the draft the interrupted run wrote";
    private const string ChangedContent = "changed after the crash";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workspace_write_that_completed_before_the_crash_is_played_back_not_repeated_and_asks_no_approval(bool harness)
    {
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = FileName, content = RecordedContent })
            .RespondsWith("Saved.");
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host, WriteRecord(RecordedContent), harness: harness);

        // The file changed after the crash: a write that ran again would put the recorded content back.
        await store.Inner.WriteAsync(FilePath(), ChangedContent);
        var writesBefore = store.Writes;

        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        continuation.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);
        store.Writes.ShouldBe(writesBefore, "the recorded write ran again");
        (await store.Inner.ReadAsync(FilePath())).ShouldBe(ChangedContent);

        (await PendingAsync(host)).ShouldBeEmpty("a played-back call asked a person to approve it");
        (await host.Services.GetRequiredService<IAuditLog>()
            .QueryAsync(new AuditQuery { Action = "approval.decision" }, TestContext.Current.CancellationToken))
            .ShouldBeEmpty("a played-back call wrote an approval decision");

        ToolResults(provider).ShouldContain("recorded: written");
    }

    [Fact]
    public async Task A_workspace_write_without_a_record_asks_for_approval_again_and_runs_once_after_it()
    {
        // Also the empty ledger: the interrupted run recorded no call at all, and every write of the continuation is live.
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = FileName, content = RecordedContent })
            .RespondsWith("Saved.")
            .EchoesUserMessage();
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host);

        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        continuation.Status.ShouldBe(RunStatus.AwaitingApproval, continuation.Error?.Message);
        store.Writes.ShouldBe(0);

        var pending = (await PendingAsync(host)).ShouldHaveSingleItem();
        pending.GetProperty("toolName").GetString().ShouldBe("file_access_write");
        pending.GetProperty("runId").GetGuid().ShouldBe(continuation.Id);

        await SessionWorkspaceApprovalTests.DecideAsync(host, pending, approved: true);
        await WaitForRunAfterAsync(host, sourceRunId, continuation.Id);

        store.Writes.ShouldBe(1);
        (await store.Inner.ReadAsync(FilePath())).ShouldBe(RecordedContent);
    }

    [Fact]
    public async Task A_write_whose_arguments_differ_from_the_record_asks_for_approval()
    {
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = FileName, content = "another draft" })
            .RespondsWith("Saved.");
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host, WriteRecord(RecordedContent));

        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        continuation.Status.ShouldBe(RunStatus.AwaitingApproval, continuation.Error?.Message);
        (await PendingAsync(host)).ShouldHaveSingleItem().GetProperty("toolName").GetString().ShouldBe("file_access_write");
        store.Writes.ShouldBe(0);
        (await store.Inner.ReadAsync(FilePath())).ShouldBeNull();
    }

    [Fact]
    public async Task Another_runs_record_does_not_approve_this_runs_write()
    {
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = FileName, content = RecordedContent })
            .RespondsWith("Saved.");
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var runs = host.Services.GetRequiredService<IRunStore>();
        var tenantId = host.Services.GetRequiredService<ITenantContext>().TenantId;

        // Another run of the same agent, in another session, made exactly this call and recorded it.
        var otherRunId = TraconId.NewId();

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = otherRunId,
            AgentName = AgentName,
            Status = RunStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = tenantId,
            SessionId = "another-session",
            ModelId = "files-1",
        });
        await runs.RecordToolInvocationAsync(WriteRecord(RecordedContent) with { RunId = otherRunId });
        await runs.CompleteRunAsync(new RunCompletion { RunId = otherRunId, Status = RunStatus.Completed, CompletedAt = DateTimeOffset.UtcNow });

        var sourceRunId = await SeedCrashedRunAsync(host);
        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        continuation.Status.ShouldBe(RunStatus.AwaitingApproval, continuation.Error?.Message);
        (await PendingAsync(host)).ShouldHaveSingleItem().GetProperty("toolName").GetString().ShouldBe("file_access_write");
        store.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task Two_identical_writes_with_one_record_never_run_one_without_approval()
    {
        // One record, two identical calls in one turn. The approval rule only looks, so both pass it; the first is answered
        // from the record and the second finds none left. It must not run: no one approved it.
        var call = ("file_access_write", (object?)new { fileName = FileName, content = RecordedContent });
        var provider = new FakeModelProvider(ProviderName)
            .CallsTools(call, call)
            .CallsTool("file_access_write", new { fileName = FileName, content = RecordedContent })
            .RespondsWith("Saved.");
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host, WriteRecord(RecordedContent));

        await store.Inner.WriteAsync(FilePath(), ChangedContent);
        var writesBefore = store.Writes;

        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        // The call the model makes again in its next turn has a new identity and no record: it asks for approval.
        continuation.Status.ShouldBe(RunStatus.AwaitingApproval, continuation.Error?.Message);
        (await PendingAsync(host)).ShouldHaveSingleItem().GetProperty("toolName").GetString().ShouldBe("file_access_write");

        store.Writes.ShouldBe(writesBefore, "a call ran without approval");
        (await store.Inner.ReadAsync(FilePath())).ShouldBe(ChangedContent);

        var results = ToolResults(provider);
        results.ShouldContain("recorded: written");
        results.ShouldContain("no recorded result is left for it, so it did not run");
    }

    [Fact]
    public async Task A_recorded_write_approved_by_the_rule_in_a_batch_that_also_waits_for_a_person_does_not_run_in_the_run_that_carries_out_the_decision()
    {
        // The approval agent holds a call a rule approved until every request of its batch is answered, and the run that
        // carries out the decision is compiled without the player. The recorded write must not run there either.
        var provider = new FakeModelProvider(ProviderName)
            .CallsTools(
                ("file_access_write", new { fileName = FileName, content = RecordedContent }),
                ("file_access_write", new { fileName = "other.md", content = "new" }))
            .RespondsWith("Saved.")
            .EchoesUserMessage();
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host, WriteRecord(RecordedContent));

        await store.Inner.WriteAsync(FilePath(), ChangedContent);
        var writesBefore = store.Writes;

        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        continuation.Status.ShouldBe(RunStatus.AwaitingApproval, continuation.Error?.Message);

        var pending = (await PendingAsync(host)).ShouldHaveSingleItem();
        pending.GetProperty("toolName").GetString().ShouldBe("file_access_write");

        await SessionWorkspaceApprovalTests.DecideAsync(host, pending, approved: true);
        await WaitForRunAfterAsync(host, sourceRunId, continuation.Id);

        store.Writes.ShouldBe(writesBefore + 1, "only the approved write without a record runs");
        (await store.Inner.ReadAsync(FilePath())).ShouldBe(ChangedContent, "the recorded write ran again");
        (await store.Inner.ReadAsync(FilePath("other.md"))).ShouldBe("new");

        // The model is told the write already happened, not that it is missing, so it does not ask for it again.
        var results = ToolResults(provider);
        results.ShouldContain("already ran in the interrupted run");
        results.ShouldNotContain("no recorded result is left");
    }

    [Fact]
    public async Task A_workspace_read_is_played_back_from_the_record()
    {
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_read", new { fileName = FileName })
            .EchoesLastToolResult("Read: ");
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(
            host,
            Record("file_access_read", $"fileName={FileName}", result: "what the file held at the time"));

        await store.Inner.WriteAsync(FilePath(), ChangedContent);
        var readsBefore = store.Reads;

        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        continuation.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);
        store.Reads.ShouldBe(readsBefore, "the recorded read ran again");
        (await PendingAsync(host)).ShouldBeEmpty();

        var results = ToolResults(provider);
        results.ShouldContain("what the file held at the time");
        results.ShouldNotContain(ChangedContent);
    }

    [Fact]
    public async Task A_recorded_write_that_failed_is_played_back_as_a_failure()
    {
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = FileName, content = RecordedContent })
            .RespondsWith("Noted.");
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host, WriteRecord(RecordedContent) with { Result = null, Error = "the workspace is full" });

        var continuation = await WaitForSettledContinuationAsync(host, sourceRunId);

        continuation.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);
        store.Writes.ShouldBe(0);
        (await PendingAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_recorded_workspace_delete_blocks_continuation()
    {
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(new FakeModelProvider(ProviderName).RespondsWith("Done."), store);
        var sourceRunId = await SeedCrashedRunAsync(host, Record("file_access_delete", $"fileName={FileName}", result: "deleted"));

        var blocked = await WaitForBlockedEventAsync(host, sourceRunId);

        blocked.ShouldContain("file_access_delete", Case.Sensitive);
        await AssertNoContinuationOpenedAsync(host);
    }

    [Fact]
    public async Task An_unknown_file_tool_in_the_record_blocks_continuation()
    {
        // A name a later framework version might offer: its effect cannot be read, so it is not safe to repeat.
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(new FakeModelProvider(ProviderName).RespondsWith("Done."), store);
        var sourceRunId = await SeedCrashedRunAsync(host, Record("file_access_move", $"fileName={FileName}", result: "moved"));

        var blocked = await WaitForBlockedEventAsync(host, sourceRunId);

        blocked.ShouldContain("file_access_move", Case.Sensitive);
        await AssertNoContinuationOpenedAsync(host);
    }

    [Fact]
    public async Task A_normal_run_after_a_continuation_writes_for_real()
    {
        // The player belongs to the continuation's own compile. The next normal run of the agent comes from the compiled
        // agent cache, which the continuation never reaches: its write asks for approval and then runs.
        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = FileName, content = RecordedContent })
            .RespondsWith("Saved.")
            .CallsTool("file_access_write", new { fileName = "next.md", content = "the next draft" })
            .RespondsWith("Saved again.")
            .EchoesUserMessage();
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host, WriteRecord(RecordedContent));

        await store.Inner.WriteAsync(FilePath(), ChangedContent);
        var writesBefore = store.Writes;

        (await WaitForSettledContinuationAsync(host, sourceRunId)).Status.ShouldBe(RunStatus.Completed);
        store.Writes.ShouldBe(writesBefore);

        var normalRunId = await SessionWorkspaceApprovalTests.QueueAsync(host, SessionId);
        (await host.WaitForRunStatusAsync(normalRunId, "AwaitingApproval")).ShouldBe("AwaitingApproval");

        await SessionWorkspaceApprovalTests.DecideAsync(host, (await PendingAsync(host)).ShouldHaveSingleItem(), approved: true);
        await WaitUntil.TrueAsync(() => Task.FromResult(store.Writes == writesBefore + 1), "the approved write of the normal run");

        (await store.Inner.ReadAsync(FilePath("next.md"))).ShouldBe("the next draft");
        (await store.Inner.ReadAsync(FilePath())).ShouldBe(ChangedContent);
    }

    [Fact]
    public async Task A_continued_workspace_agent_writes_to_its_own_tenants_workspace()
    {
        const string Tenant = "acme";

        var provider = new FakeModelProvider(ProviderName)
            .CallsTool("file_access_write", new { fileName = FileName, content = RecordedContent })
            .RespondsWith("Saved.")
            .EchoesUserMessage();
        var store = new CountingFileStore();

        await using var host = await StartHostAsync(provider, store);
        var sourceRunId = await SeedCrashedRunAsync(host, tenant: Tenant);

        var continuation = await WaitUntil.ValueAsync(
            async () =>
            {
                using (AmbientTenantScope.Begin(Tenant))
                {
                    return (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { SessionId = SessionId }))
                        .FirstOrDefault(record => record.Id != sourceRunId);
                }
            },
            static record => record is { Status: RunStatus.AwaitingApproval or RunStatus.Completed or RunStatus.Failed },
            "the other tenant's continuation to settle");

        continuation!.Status.ShouldBe(RunStatus.AwaitingApproval, continuation.Error?.Message);

        IReadOnlyList<PendingApproval> pending;

        using (AmbientTenantScope.Begin(Tenant))
        {
            pending = await host.Services.GetRequiredService<IPendingApprovalStore>().ListPendingAsync(TestContext.Current.CancellationToken);
        }

        pending.ShouldHaveSingleItem().ToolName.ShouldBe("file_access_write");
        (await PendingAsync(host)).ShouldBeEmpty("another tenant's request reached the default tenant's mailbox");
        store.Writes.ShouldBe(0);
    }

    private static ToolInvocationRecord WriteRecord(string content)
        => Record("file_access_write", $"fileName={FileName}, content={content}", result: "recorded: written");

    private static ToolInvocationRecord Record(string toolName, string arguments, string? result)
        => new()
        {
            Id = TraconId.NewId(),
            RunId = Guid.Empty,
            ToolName = toolName,
            ToolCallId = "call_" + Guid.NewGuid().ToString("N"),
            Arguments = arguments,
            Result = result,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static string FilePath(string fileName = FileName, string tenant = "default")
        => SessionWorkspacePaths.AgentRoot(tenant, SessionId, AgentName) + "/" + fileName;

    private static string ToolResults(FakeModelProvider provider)
        => string.Join(
            "\n",
            provider.Requests
                .SelectMany(static request => request.Messages)
                .SelectMany(static message => message.Contents)
                .OfType<FunctionResultContent>()
                .Select(static result => result.Result?.ToString()));

    private static async Task<List<JsonElement>> PendingAsync(TraconTestHost host)
    {
        using var response = await host.Client.GetAsync(new Uri("/tracon/api/approvals/pending", UriKind.Relative));

        return [.. (await TraconTestHost.ReadJsonAsync(response)).EnumerateArray().Select(static item => item.Clone())];
    }

    private static Task<TraconTestHost> StartHostAsync(FakeModelProvider provider, CountingFileStore store)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: services =>
            {
                services.AddSingleton<AgentFileStore>(store);
                services.Configure<RunReconciliationOptions>(static options =>
                {
                    options.Enabled = true;
                    options.ScanInterval = TimeSpan.FromMilliseconds(30);
                    options.OrphanThreshold = TimeSpan.FromMinutes(5);
                    options.HeartbeatInterval = TimeSpan.FromSeconds(30);
                });
                services.Configure<TraconRunContinuationOptions>(static options =>
                {
                    options.Enabled = true;
                    options.MaxAttempts = 1;
                });
            });

    private static async ValueTask<Guid> SeedCrashedRunAsync(
        TraconTestHost host,
        ToolInvocationRecord? record = null,
        string? tenant = null,
        bool harness = false)
    {
        var tenantId = tenant ?? host.Services.GetRequiredService<ITenantContext>().TenantId;
        var runs = host.Services.GetRequiredService<IRunStore>();
        var runId = TraconId.NewId();

        using var scope = AmbientTenantScope.Begin(tenantId);

        await host.Services.GetRequiredService<IAgentDefinitionStore>().SaveAsync(new AgentDefinition
        {
            Name = AgentName,
            Instructions = "Work with files.",
            Model = new ModelBinding { Provider = ProviderName, Model = "files-1" },
            Workspace = new WorkspaceSettings { Enabled = true },
            Harness = harness ? new HarnessSettings() : null,
        });

        await host.Services.GetRequiredService<IRunInputStore>().SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = tenantId,
            Messages = [new ChatMessage(ChatRole.User, "write the notes")],
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = AgentName,
            Status = RunStatus.Running,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            TenantId = tenantId,
            SessionId = SessionId,
            ModelId = "files-1",
        });

        // Right after the run row, as RunContinuationTests does: the store keeps a call only for a run it knows, and the
        // in-memory store completes both writes without yielding.
        if (record is not null)
        {
            await runs.RecordToolInvocationAsync(record with { RunId = runId });
        }

        return runId;
    }

    private static async Task<RunRecord> WaitForSettledContinuationAsync(TraconTestHost host, Guid sourceRunId)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();

        var continuation = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId }))
                .FirstOrDefault(record => record.ContinuedFromRunId == sourceRunId),
            static record => record is { Status: RunStatus.AwaitingApproval or RunStatus.Completed or RunStatus.Failed },
            $"a continuation of run '{sourceRunId}' to settle");

        return continuation!;
    }

    /// <summary>Waits for the run that carries out a decision on the continuation's request to end.</summary>
    private static async Task WaitForRunAfterAsync(TraconTestHost host, Guid sourceRunId, Guid continuationId)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();

        var resumed = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId }))
                .FirstOrDefault(record => record.Id != sourceRunId && record.Id != continuationId),
            static record => record is { Status: RunStatus.AwaitingApproval or RunStatus.Completed or RunStatus.Failed },
            "the run carrying out the decision to settle");

        resumed!.Status.ShouldBe(RunStatus.Completed, resumed.Error?.Message);
    }

    private static async Task<string> WaitForBlockedEventAsync(TraconTestHost host, Guid sourceRunId)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();

        var blocked = await WaitUntil.ValueAsync<RunEvent?>(
            async () =>
            {
                await foreach (var runEvent in runs.ReadEventsAsync(sourceRunId))
                {
                    if (runEvent.Type == RunEventType.RunContinuationBlocked)
                    {
                        return runEvent;
                    }
                }

                return null;
            },
            static runEvent => runEvent is not null,
            "a RunContinuationBlocked event on the source run");

        return blocked.ShouldNotBeNull().Text.ShouldNotBeNull();
    }

    private static async Task AssertNoContinuationOpenedAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { SessionId = SessionId, OnlyRootRuns = false })).Count.ShouldBe(1);

    /// <summary>An in-memory file store that counts the writes and the reads that reach it.</summary>
    private sealed class CountingFileStore : AgentFileStore
    {
        private int _writes;
        private int _reads;

        public InMemoryAgentFileStore Inner { get; } = new();

        public int Writes => Volatile.Read(ref _writes);

        public int Reads => Volatile.Read(ref _reads);

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writes);

            return Inner.WriteAsync(path, content, cancellationToken);
        }

        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);

            return Inner.ReadAsync(path, cancellationToken);
        }

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
            => Inner.DeleteAsync(path, cancellationToken);

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
            => Inner.FileExistsAsync(path, cancellationToken);

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
            => Inner.CreateDirectoryAsync(path, cancellationToken);

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
            => Inner.ListChildrenAsync(directory, cancellationToken);

        public override Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
            => Inner.SearchAsync(directory, regexPattern, globPattern, recursive, cancellationToken);
    }
}
