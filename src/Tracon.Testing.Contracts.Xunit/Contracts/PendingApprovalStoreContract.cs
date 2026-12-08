using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// Behavior tests for the <see cref="IPendingApprovalStore"/> contract.
/// </summary>
/// <remarks>
/// A pending approval request is a <strong>security record</strong>: one
/// tenant's operator cannot see, and must NOT be able to decide, another
/// tenant's approval. The <see cref="TryDeleteAsync"/> hook is wired to the
/// mutation operation here — <see cref="IPendingApprovalStore.DecideAsync"/> —
/// its meaning is "decide", not "delete", but the two-way isolation check
/// needs the same shape.
/// </remarks>
public abstract class PendingApprovalStoreContract : TenantIsolationContract<IPendingApprovalStore>
{
    private readonly HashSet<Guid> _preparedRuns = [];

    /// <summary>
    /// Opens a run row at the given id before an approval request is written.
    /// </summary>
    /// <param name="runId">The run id.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <returns>The completion task.</returns>
    /// <remarks>
    /// In the SQL implementations, <c>pending_approvals.run_id</c> is a
    /// foreign key into the <c>runs</c> table (the SAME pattern as
    /// <c>RunInputStoreContract.PrepareRunAsync</c>); the in-memory
    /// implementation has no such link, and the hook does nothing.
    /// </remarks>
    protected virtual ValueTask PrepareRunAsync(Guid runId, string tenantId) => default;

    /// <summary>
    /// Gets the longest request id, in UTF-16 code units, the store under test holds; <see langword="null"/> when it holds one
    /// of any length.
    /// </summary>
    /// <remarks>
    /// The request id comes from the model provider's call id, and Microsoft Agent Framework finds the waiting call by it when
    /// the decision comes back. A store that cannot hold a longer one refuses it with an <see cref="ArgumentException"/> that
    /// names the column and the limit; it never shortens it, because a shortened id would match no call.
    /// </remarks>
    protected virtual int? ExternalKeyLimit => null;

    /// <inheritdoc />
    protected override async ValueTask<object> SeedAsync(string tenantId, string name, CancellationToken cancellationToken)
    {
        var approval = await ApprovalAsync(tenantId, name);

        await Store.CreateAsync(approval, cancellationToken);

        return approval.Id;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> ExistsAsync(string tenantId, object key)
    {
        AmbientTenant.TenantId = tenantId;

        return await Store.GetAsync((Guid)key) is not null;
    }

    /// <inheritdoc />
    protected override async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken)
    {
        AmbientTenant.TenantId = tenantId;

        return (await Store.ListPendingAsync(cancellationToken)).Count;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool?> TryDeleteAsync(string tenantId, object key)
    {
        AmbientTenant.TenantId = tenantId;

        return await Store.DecideAsync((Guid)key, approved: true, "operator@example", Now);
    }

    [Fact]
    public async Task Created_request_is_read_back()
    {
        var approval = await ApprovalAsync("tenant-a", "cancel-order");

        await Store.CreateAsync(approval);

        AmbientTenant.TenantId = "tenant-a";

        var loaded = await Store.GetAsync(approval.Id);

        loaded.ShouldNotBeNull();
        loaded.ToolName.ShouldBe("cancel_order");
        loaded.Status.ShouldBe(ApprovalStatus.Pending);
        loaded.SessionId.ShouldBe(approval.SessionId);
    }

    [Fact]
    public async Task Presentation_round_trips_through_create_and_get()
    {
        var approval = (await ApprovalAsync("tenant-a", "cancel-order")) with
        {
            Presentation = new ToolApprovalPresentation
            {
                EntityType = "order",
                EntityId = "42",
                EntityName = "Order #42",
                Message = "Cancel order #42 for customer Jane Doe.",
            },
        };

        await Store.CreateAsync(approval);

        AmbientTenant.TenantId = "tenant-a";

        var loaded = await Store.GetAsync(approval.Id);

        loaded.ShouldNotBeNull();
        loaded.Presentation.ShouldNotBeNull();
        loaded.Presentation!.EntityType.ShouldBe("order");
        loaded.Presentation.EntityId.ShouldBe("42");
        loaded.Presentation.EntityName.ShouldBe("Order #42");
        loaded.Presentation.Message.ShouldBe("Cancel order #42 for customer Jane Doe.");
    }

    [Fact]
    public async Task Absent_presentation_is_read_back_as_null()
    {
        var approval = await ApprovalAsync("tenant-a", "cancel-order");

        approval.Presentation.ShouldBeNull();

        await Store.CreateAsync(approval);

        AmbientTenant.TenantId = "tenant-a";

        (await Store.GetAsync(approval.Id))!.Presentation.ShouldBeNull();
    }

    [Fact]
    public async Task Listing_returns_only_pending_requests()
    {
        AmbientTenant.TenantId = "tenant-a";

        var pending = await ApprovalAsync("tenant-a", "pending");
        var decided = await ApprovalAsync("tenant-a", "decided");

        await Store.CreateAsync(pending);
        await Store.CreateAsync(decided);
        await Store.DecideAsync(decided.Id, approved: true, "operator@example", Now);

        var listed = (await Store.ListPendingAsync()).ShouldHaveSingleItem();

        listed.Id.ShouldBe(pending.Id);
    }

    [Fact]
    public async Task Deciding_updates_status_and_actor()
    {
        AmbientTenant.TenantId = "tenant-a";

        var approval = await ApprovalAsync("tenant-a", "cancel-order");
        await Store.CreateAsync(approval);

        var decidedAt = Now;
        var applied = await Store.DecideAsync(approval.Id, approved: true, "operator@example", decidedAt);

        applied.ShouldBeTrue();

        var loaded = await Store.GetAsync(approval.Id);

        loaded.ShouldNotBeNull();
        loaded.Status.ShouldBe(ApprovalStatus.Approved);
        loaded.DecidedBy.ShouldBe("operator@example");
        loaded.DecidedAt.ShouldBe(decidedAt);
    }

    [Fact]
    public async Task Second_decision_is_rejected()
    {
        AmbientTenant.TenantId = "tenant-a";

        var approval = await ApprovalAsync("tenant-a", "cancel-order");
        await Store.CreateAsync(approval);

        (await Store.DecideAsync(approval.Id, approved: true, "operator-1@example", Now)).ShouldBeTrue();
        (await Store.DecideAsync(approval.Id, approved: false, "operator-2@example", Now)).ShouldBeFalse();

        // The first decision is preserved; the second attempt does NOT overwrite it.
        (await Store.GetAsync(approval.Id))!.DecidedBy.ShouldBe("operator-1@example");
    }

    [Fact]
    public async Task Expired_request_is_closed_and_returned()
    {
        AmbientTenant.TenantId = "tenant-a";

        var expired = (await ApprovalAsync("tenant-a", "expired")) with { ExpiresAt = Now - TimeSpan.FromMinutes(1) };
        var fresh = (await ApprovalAsync("tenant-a", "fresh")) with { ExpiresAt = Now + TimeSpan.FromHours(1) };

        await Store.CreateAsync(expired);
        await Store.CreateAsync(fresh);

        var closed = (await Store.ExpireAsync(Now, max: 100)).ShouldHaveSingleItem();

        closed.Id.ShouldBe(expired.Id);
        closed.Status.ShouldBe(ApprovalStatus.Expired);

        (await Store.ListPendingAsync()).ShouldHaveSingleItem().Id.ShouldBe(fresh.Id);
    }

    [Fact]
    public async Task Expiry_scan_does_not_exceed_the_max_limit()
    {
        AmbientTenant.TenantId = "tenant-a";

        for (var i = 0; i < 3; i++)
        {
            var approval = (await ApprovalAsync("tenant-a", $"expired-{i}")) with
            {
                ExpiresAt = Now - TimeSpan.FromMinutes(1),
            };

            await Store.CreateAsync(approval);
        }

        (await Store.ExpireAsync(Now, max: 2)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Closing_a_run_closes_its_pending_requests_without_a_decision()
    {
        AmbientTenant.TenantId = "tenant-a";

        var runId = Guid.NewGuid();
        var first = await ApprovalOfRunAsync("tenant-a", "first", runId);
        var second = await ApprovalOfRunAsync("tenant-a", "second", runId);
        var other = await ApprovalAsync("tenant-a", "other-run");

        await Store.CreateAsync(first);
        await Store.CreateAsync(second);
        await Store.CreateAsync(other);

        (await Store.CloseByRunAsync(runId, Now)).ShouldBe(2);

        foreach (var id in new[] { first.Id, second.Id })
        {
            var closed = (await Store.GetAsync(id)).ShouldNotBeNull();

            closed.Status.ShouldBe(ApprovalStatus.Expired);
            closed.DecidedBy.ShouldBeNull();
            closed.DecidedAt.ShouldBeNull();
        }

        (await Store.ListPendingAsync()).ShouldHaveSingleItem().Id.ShouldBe(other.Id);

        // A second call changes nothing, and a decision on a closed request is refused like one on any request that is not pending.
        (await Store.CloseByRunAsync(runId, Now)).ShouldBe(0);
        (await Store.DecideAsync(first.Id, approved: true, "operator@example", Now)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_request_decided_first_is_not_closed_with_its_run()
    {
        AmbientTenant.TenantId = "tenant-a";

        var runId = Guid.NewGuid();
        var decided = await ApprovalOfRunAsync("tenant-a", "decided", runId);
        var waiting = await ApprovalOfRunAsync("tenant-a", "waiting", runId);

        await Store.CreateAsync(decided);
        await Store.CreateAsync(waiting);
        (await Store.DecideAsync(decided.Id, approved: true, "operator@example", Now)).ShouldBeTrue();

        (await Store.CloseByRunAsync(runId, Now)).ShouldBe(1);

        (await Store.GetAsync(decided.Id))!.Status.ShouldBe(ApprovalStatus.Approved);
        (await Store.GetAsync(waiting.Id))!.Status.ShouldBe(ApprovalStatus.Expired);
    }

    [Fact]
    public async Task Closing_a_run_does_not_reach_the_requests_of_another_tenant()
    {
        var runId = Guid.NewGuid();
        var approval = await ApprovalOfRunAsync("tenant-a", "tenant-a-request", runId);

        await Store.CreateAsync(approval);

        AmbientTenant.TenantId = "tenant-b";

        (await Store.CloseByRunAsync(runId, Now)).ShouldBe(0);

        AmbientTenant.TenantId = "tenant-a";

        (await Store.GetAsync(approval.Id))!.Status.ShouldBe(ApprovalStatus.Pending);
    }

    [Fact]
    public async Task The_requests_of_a_run_are_listed_in_any_status_and_only_in_the_callers_tenant()
    {
        AmbientTenant.TenantId = "tenant-a";

        var runId = Guid.NewGuid();
        var decided = await ApprovalOfRunAsync("tenant-a", "decided", runId);
        var waiting = await ApprovalOfRunAsync("tenant-a", "waiting", runId);
        var other = await ApprovalAsync("tenant-a", "other-run");

        await Store.CreateAsync(decided);
        await Store.CreateAsync(waiting);
        await Store.CreateAsync(other);
        (await Store.DecideAsync(decided.Id, approved: false, "operator@example", Now)).ShouldBeTrue();

        var listed = await Store.ListByRunAsync(runId);

        listed.Select(static approval => approval.Id).ShouldBe([decided.Id, waiting.Id], ignoreOrder: true);
        listed.Single(approval => approval.Id == decided.Id).Status.ShouldBe(ApprovalStatus.Rejected);
        listed.Single(approval => approval.Id == waiting.Id).Status.ShouldBe(ApprovalStatus.Pending);
        (await Store.ListByRunAsync(Guid.NewGuid())).ShouldBeEmpty();

        AmbientTenant.TenantId = "tenant-b";

        (await Store.ListByRunAsync(runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_long_request_id_is_written_listed_and_decided_whole()
    {
        var requestId = LongIds.Of("ficc_", LongIds.HeldEverywhere);
        var approval = (await ApprovalAsync("tenant-a", "long")) with { RequestId = requestId };

        await Store.CreateAsync(approval);

        AmbientTenant.TenantId = "tenant-a";

        (await Store.GetAsync(approval.Id)).ShouldNotBeNull().RequestId.ShouldBe(requestId);
        (await Store.ListPendingAsync()).ShouldHaveSingleItem().RequestId.ShouldBe(requestId);
        (await Store.DecideAsync(approval.Id, approved: true, "operator@example", Now)).ShouldBeTrue();

        var decided = (await Store.GetAsync(approval.Id)).ShouldNotBeNull();

        decided.RequestId.ShouldBe(requestId);
        decided.Status.ShouldBe(ApprovalStatus.Approved);
    }

    [Fact]
    public async Task The_same_long_request_id_in_two_tenants_and_in_another_letter_case_are_three_requests()
    {
        var requestId = LongIds.Of("ficc_", LongIds.HeldEverywhere);
        var first = (await ApprovalAsync("tenant-a", "first")) with { RequestId = requestId };
        var otherCase = (await ApprovalAsync("tenant-a", "other-case")) with { RequestId = requestId.ToUpperInvariant() };
        var otherTenant = (await ApprovalAsync("tenant-b", "other-tenant")) with { RequestId = requestId };

        await Store.CreateAsync(first);
        await Store.CreateAsync(otherCase);
        await Store.CreateAsync(otherTenant);

        AmbientTenant.TenantId = "tenant-a";

        (await Store.ListPendingAsync()).Select(static approval => approval.RequestId)
            .ShouldBe([requestId, requestId.ToUpperInvariant()], ignoreOrder: true);
        (await Store.GetAsync(otherTenant.Id)).ShouldBeNull();

        AmbientTenant.TenantId = "tenant-b";

        (await Store.ListPendingAsync()).ShouldHaveSingleItem().Id.ShouldBe(otherTenant.Id);
    }

    [Fact]
    public async Task A_request_id_over_the_stores_limit_is_refused_by_name_and_never_shortened()
    {
        var requestId = LongIds.Of("ficc_", (ExternalKeyLimit ?? LongIds.OverAnyDeclaredLimit - 1) + 1);
        var approval = (await ApprovalAsync("tenant-a", "too-long")) with { RequestId = requestId };

        AmbientTenant.TenantId = "tenant-a";

        if (ExternalKeyLimit is not { } limit)
        {
            await Store.CreateAsync(approval);

            (await Store.GetAsync(approval.Id)).ShouldNotBeNull().RequestId.ShouldBe(requestId);

            return;
        }

        var refusal = await Should.ThrowAsync<ArgumentException>(async () => await Store.CreateAsync(approval));

        refusal.Message.ShouldContain("request_id", Case.Sensitive);
        refusal.Message.ShouldContain(limit.ToString(System.Globalization.CultureInfo.InvariantCulture), Case.Sensitive);
        refusal.Message.ShouldNotContain(requestId, Case.Sensitive);
        (await Store.GetAsync(approval.Id)).ShouldBeNull();
        (await Store.ListPendingAsync()).ShouldBeEmpty();
    }

    private static DateTimeOffset Now => new(2026, 8, 9, 12, 0, 0, TimeSpan.Zero);

    private async ValueTask<PendingApproval> ApprovalAsync(string tenantId, string name)
        => await ApprovalOfRunAsync(tenantId, name, Guid.NewGuid());

    private async ValueTask<PendingApproval> ApprovalOfRunAsync(string tenantId, string name, Guid runId)
    {
        // A run row is opened once however many requests name it.
        if (!_preparedRuns.Contains(runId))
        {
            await PrepareRunAsync(runId, tenantId);
            _preparedRuns.Add(runId);
        }

        return new PendingApproval
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            RunId = runId,
            SessionId = $"session-{name}",
            RequestId = $"request-{name}",
            ToolName = "cancel_order",
            Status = ApprovalStatus.Pending,
            ExpiresAt = Now + TimeSpan.FromHours(24),
            CreatedAt = Now,
        };
    }
}
