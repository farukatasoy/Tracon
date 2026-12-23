using Microsoft.Extensions.Logging.Abstractions;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// One audit line an hour for the same refusal of a remote skill: the window itself, and what the audit of a
/// refusal does with it when the line is not written.
/// </summary>
public sealed class McpSkillRejectionWindowTests
{
    private static readonly McpSkillRejectionKey Pin = new("default", "remote", "refunds", "the digest of SKILL.md is not the pinned one");

    [Fact]
    public void The_same_refusal_is_admitted_once_an_hour()
    {
        var clock = new ManualClock();
        var window = new McpSkillRejectionWindow(clock);

        window.Admit(Pin).ShouldBe(McpSkillRejectionAdmission.Reserved);
        window.Written(Pin);

        clock.Advance(McpSkillRejectionWindow.Length - TimeSpan.FromSeconds(1));
        window.Admit(Pin).ShouldBe(McpSkillRejectionAdmission.Suppressed);

        clock.Advance(TimeSpan.FromSeconds(1));
        window.Admit(Pin).ShouldBe(McpSkillRejectionAdmission.Reserved);
    }

    [Theory]
    [InlineData("acme", "remote", "refunds", "the digest of SKILL.md is not the pinned one")]
    [InlineData("default", "other", "refunds", "the digest of SKILL.md is not the pinned one")]
    [InlineData("default", "remote", "shipping", "the digest of SKILL.md is not the pinned one")]
    [InlineData("default", "remote", "refunds", "the skill is dynamic: it declares no digest to verify it against")]
    public void Another_tenant_server_skill_or_reason_is_another_refusal(string tenant, string server, string skill, string reason)
    {
        var window = new McpSkillRejectionWindow(new ManualClock());
        window.Admit(Pin).ShouldBe(McpSkillRejectionAdmission.Reserved);
        window.Written(Pin);

        window.Admit(new McpSkillRejectionKey(tenant, server, skill, reason)).ShouldBe(McpSkillRejectionAdmission.Reserved);
    }

    [Fact]
    public void A_full_window_writes_the_line_of_a_refusal_it_cannot_keep()
    {
        var clock = new ManualClock();
        var window = new McpSkillRejectionWindow(clock);

        for (var index = 0; index < McpSkillRejectionWindow.MaxKeys; index++)
        {
            var key = Pin with { Skill = $"skill-{index}" };
            window.Admit(key).ShouldBe(McpSkillRejectionAdmission.Reserved);
            window.Written(key);
        }

        window.Admit(Pin).ShouldBe(McpSkillRejectionAdmission.Untracked);
        window.Admit(Pin).ShouldBe(McpSkillRejectionAdmission.Untracked, "a refusal the window does not keep is never left out");
        window.Admit(Pin with { Skill = "skill-0" }).ShouldBe(McpSkillRejectionAdmission.Suppressed);
        window.Count.ShouldBe(McpSkillRejectionWindow.MaxKeys);

        // The ended windows make room again.
        clock.Advance(McpSkillRejectionWindow.Length);

        window.Admit(Pin).ShouldBe(McpSkillRejectionAdmission.Reserved);
        window.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Two_runs_that_refuse_a_skill_at_once_write_one_line()
    {
        var log = new HeldAuditLog { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var audit = Audit(log, new ManualClock());

        var first = RejectAsync(audit);
        await log.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await RejectAsync(audit);
        log.Hold.SetResult();
        await first;

        log.Written.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_line_the_audit_store_rejected_starts_no_window()
    {
        var log = new HeldAuditLog { Fails = true };
        var audit = Audit(log, new ManualClock());

        // Best effort: the refusal goes on although nothing could be written.
        await RejectAsync(audit);

        log.Fails = false;
        await RejectAsync(audit);
        await RejectAsync(audit);

        log.Attempts.ShouldBe(2);
        log.Written.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_line_whose_write_was_cancelled_starts_no_window()
    {
        var log = new HeldAuditLog { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var audit = Audit(log, new ManualClock());
        using var cancel = new CancellationTokenSource();

        var first = RejectAsync(audit, cancel.Token);
        await log.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await first);

        log.Hold = null;
        await RejectAsync(audit);

        log.Written.ShouldHaveSingleItem();
    }

    private static McpSkillAudit Audit(IAuditLog log, TimeProvider clock)
        => new(log, new NoActor(), NullLogger.Instance, timeProvider: clock);

    private static async Task RejectAsync(McpSkillAudit audit, CancellationToken? cancellationToken = null)
        => await audit.RejectAsync(
            Pin.TenantId,
            Pin.Server,
            Pin.Skill,
            Pin.Reason,
            cancellationToken ?? TestContext.Current.CancellationToken);

    private sealed class HeldAuditLog : IAuditLog
    {
        private readonly List<AuditEntry> _written = [];
        private int _attempts;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, a write waits for it.</summary>
        public TaskCompletionSource? Hold { get; set; }

        public bool Fails { get; set; }

        public int Attempts => Volatile.Read(ref _attempts);

        public IReadOnlyList<AuditEntry> Written
        {
            get
            {
                lock (_written)
                {
                    return [.. _written];
                }
            }
        }

        public async ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            Entered.TrySetResult();

            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            if (Fails)
            {
                throw new TraconException("The audit store is down.");
            }

            lock (_written)
            {
                _written.Add(entry);
            }
        }

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoActor : IAuditActorResolver
    {
        public string? Resolve() => null;
    }
}
