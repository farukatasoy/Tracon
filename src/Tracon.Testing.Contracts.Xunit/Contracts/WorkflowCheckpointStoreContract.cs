using System.Globalization;
using System.Text.Json;
using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// Behavior tests for the <see cref="IWorkflowCheckpointStore"/> contract.
/// </summary>
/// <remarks>
/// The most critical scenario is reading back a <em>polymorphic payload
/// without corruption</em>: the Microsoft Agent Framework checkpoint JSON
/// carries a <c>$type</c> discriminator that must be the first property of
/// the object it appears in. A store that reorders object keys on write can
/// silently take the discriminator out of first place, so a compliant
/// implementation must preserve key order.
/// </remarks>
public abstract class WorkflowCheckpointStoreContract : TenantIsolationContract<IWorkflowCheckpointStore>
{
    /// <inheritdoc />
    protected override async ValueTask<object> SeedAsync(string tenantId, string name, CancellationToken cancellationToken)
    {
        await Store.CreateAsync(Record(tenantId, name, "c-1") with { RunId = IsolationRunId }, cancellationToken);
        return name;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> ExistsAsync(string tenantId, object key)
    {
        var sessionId = (string)key;
        var state = await Store.ReadAsync(tenantId, sessionId, "c-1");

        var byRun = await Store.ListByRunAsync(tenantId, IsolationRunId);
        (byRun.Count > 0).ShouldBe(state is not null);

        return state is not null;
    }

    /// <inheritdoc />
    protected override async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken)
        => (await Store.ListAsync(tenantId, "secret", cancellationToken)).Count + (await Store.ListAsync(tenantId, "shared-name", cancellationToken)).Count;

    /// <inheritdoc />
    // 🚨 NOT the inherited CountAsync. That one is pinned to the two session
    // ids the isolation scenarios seed, and the cancellation write targets a
    // third -- so it could never see the row it is asked about.
    protected override async ValueTask<bool> WroteAnythingAsync()
        => (await Store.ListAsync(TenantA, "cancelled")).Count > 0;

    /// <inheritdoc />
    protected override async ValueTask<bool?> TryDeleteAsync(string tenantId, object key)
        => await Store.DeleteAsync(tenantId, (string)key) > 0;

    private static readonly Guid IsolationRunId = TraconId.NewId();

    /// <summary>
    /// Gets the longest checkpoint id, in UTF-16 code units, the store under test holds; <see langword="null"/> when it holds
    /// one of any length.
    /// </summary>
    /// <remarks>
    /// A run resumes from a checkpoint by its id and follows its parents by theirs, so the id is a key handed back to
    /// Microsoft Agent Framework. A store that cannot hold a longer one refuses it with an <see cref="ArgumentException"/> that
    /// names the column and the limit; it never shortens it, because a shortened id would resume from no checkpoint, or
    /// from another one.
    /// </remarks>
    protected virtual int? ExternalKeyLimit => null;

    [Fact]
    public async Task A_long_checkpoint_id_and_parent_are_resumed_listed_and_deleted_whole()
    {
        var parentId = LongIds.Of("parent-", LongIds.HeldEverywhere);
        var childId = LongIds.Of("child-", LongIds.HeldEverywhere);
        var runId = TraconId.NewId();

        await Store.CreateAsync(Record("tenant-a", "s-long", parentId) with { RunId = runId });
        await Store.CreateAsync(Record("tenant-a", "s-long", childId) with { RunId = runId, ParentCheckpointId = parentId });

        (await Store.ReadAsync("tenant-a", "s-long", parentId)).ShouldNotBeNull();
        (await Store.ReadAsync("tenant-a", "s-long", childId)).ShouldNotBeNull();

        var listed = await Store.ListAsync("tenant-a", "s-long");

        listed.Select(static record => record.CheckpointId).ShouldBe([parentId, childId], ignoreOrder: true);
        listed.Single(record => string.Equals(record.CheckpointId, childId, StringComparison.Ordinal))
            .ParentCheckpointId.ShouldBe(parentId);
        (await Store.ListByRunAsync("tenant-a", runId)).Count.ShouldBe(2);

        (await Store.DeleteAsync("tenant-a", "s-long")).ShouldBe(2);
        (await Store.ReadAsync("tenant-a", "s-long", childId)).ShouldBeNull();
    }

    [Fact]
    public async Task The_same_long_checkpoint_id_in_two_tenants_and_in_another_letter_case_are_three_checkpoints()
    {
        var checkpointId = LongIds.Of("checkpoint-", LongIds.HeldEverywhere);

        await Store.CreateAsync(Record("tenant-a", "s-long", checkpointId));
        await Store.CreateAsync(Record("tenant-a", "s-long", checkpointId.ToUpperInvariant()));
        await Store.CreateAsync(Record("tenant-b", "s-long", checkpointId));

        (await Store.ListAsync("tenant-a", "s-long")).Select(static record => record.CheckpointId)
            .ShouldBe([checkpointId, checkpointId.ToUpperInvariant()], ignoreOrder: true);
        (await Store.ListAsync("tenant-b", "s-long")).ShouldHaveSingleItem().CheckpointId.ShouldBe(checkpointId);

        (await Store.DeleteAsync("tenant-b", "s-long")).ShouldBe(1);
        (await Store.ReadAsync("tenant-a", "s-long", checkpointId)).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_checkpoint_or_parent_id_over_the_stores_limit_is_refused_by_name_and_never_shortened()
    {
        var tooLong = LongIds.Of("checkpoint-", (ExternalKeyLimit ?? LongIds.OverAnyDeclaredLimit - 1) + 1);
        var asId = Record("tenant-a", "s-too-long", tooLong);
        var asParent = Record("tenant-a", "s-too-long", "c-1") with { ParentCheckpointId = tooLong };

        if (ExternalKeyLimit is not { } limit)
        {
            await Store.CreateAsync(asId);
            await Store.CreateAsync(asParent);

            (await Store.ReadAsync("tenant-a", "s-too-long", tooLong)).ShouldNotBeNull();
            (await Store.ListAsync("tenant-a", "s-too-long")).Count.ShouldBe(2);

            return;
        }

        foreach (var (record, column) in new[] { (asId, "checkpoint_id"), (asParent, "parent_id") })
        {
            var refusal = await Should.ThrowAsync<ArgumentException>(async () => await Store.CreateAsync(record));

            refusal.Message.ShouldContain(column, Case.Sensitive);
            refusal.Message.ShouldContain(limit.ToString(CultureInfo.InvariantCulture), Case.Sensitive);
            refusal.Message.ShouldNotContain(tooLong, Case.Sensitive);
        }

        (await Store.ListAsync("tenant-a", "s-too-long")).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_lookup_by_a_checkpoint_id_over_any_limit_finds_nothing_and_does_not_fail()
    {
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1"));

        (await Store.ReadAsync("tenant-a", "s-1", LongIds.Of("c-1", LongIds.OverAnyDeclaredLimit))).ShouldBeNull();
    }

    [Fact]
    public async Task Written_checkpoint_is_read_back()
    {
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1"));

        var state = await Store.ReadAsync("tenant-a", "s-1", "c-1");

        state.ShouldNotBeNull();
        state.Value.GetProperty("stepNumber").GetInt32().ShouldBe(3);
    }

    /// <summary>
    /// The session id and the checkpoint id are the caller's. Ids that differ only in letter case are other
    /// checkpoints of other sessions; a store that folds case reads one back for the other.
    /// </summary>
    [Fact]
    public async Task Session_and_checkpoint_ids_that_differ_only_in_case_name_other_checkpoints()
    {
        await Store.CreateAsync(Record("tenant-a", "Session-1", "Checkpoint-1"));
        await Store.CreateAsync(Record("tenant-a", "session-1", "Checkpoint-1"));
        await Store.CreateAsync(Record("tenant-a", "Session-1", "checkpoint-1"));

        (await Store.ListAsync("tenant-a", "Session-1")).Count.ShouldBe(2);
        (await Store.ListAsync("tenant-a", "session-1")).Count.ShouldBe(1);
        (await Store.ListAsync("tenant-a", "SESSION-1")).ShouldBeEmpty();

        (await Store.ReadAsync("tenant-a", "session-1", "checkpoint-1")).ShouldBeNull();
        (await Store.ReadAsync("tenant-a", "Session-1", "checkpoint-1")).ShouldNotBeNull();

        (await Store.DeleteAsync("tenant-a", "Session-1")).ShouldBe(2);
        (await Store.ListAsync("tenant-a", "session-1")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Polymorphic_payload_is_read_back_with_KEY_ORDER_PRESERVED()
    {
        // 🚨 This is the whole reason the test exists: `jsonb` reorders keys
        // first by length, then by byte value. System.Text.Json requires its
        // `$type` discriminator to be the FIRST property of the object it
        // appears in; if the order is disturbed, reading blows up with "The
        // metadata property ... is not the first property". This is why the
        // column is `json`.
        //
        // The discriminator is kept inside a nested object because that is
        // how MAF's real payload is shaped too (measured: a
        // 7,537-byte checkpoint contains `{"$type":0,...}`).
        const string Payload = """
            {"stepNumber":0,"edges":{"writer":[{"$type":0,"hasCondition":false,"kind":0}]},"zzzz":"last"}
            """;

        using var document = JsonDocument.Parse(Payload);

        await Store.CreateAsync(Record("tenant-a", "s-poly", "c-poly") with
        {
            State = document.RootElement.Clone(),
        });

        var state = await Store.ReadAsync("tenant-a", "s-poly", "c-poly");

        state.ShouldNotBeNull();

        var edge = state.Value
            .GetProperty("edges")
            .GetProperty("writer")[0];

        // The first property must still be `$type`.
        var firstProperty = edge.EnumerateObject().First();

        firstProperty.Name.ShouldBe("$type");
        firstProperty.Value.GetInt32().ShouldBe(0);

        // The order is preserved at the root too: "stepNumber" (10
        // characters) would fall after "edges" (5 characters) and "zzzz" (4
        // characters) under `jsonb`.
        state.Value.EnumerateObject().Select(static property => property.Name)
            .ShouldBe(["stepNumber", "edges", "zzzz"]);
    }

    [Fact]
    public async Task Another_tenants_checkpoint_is_NOT_FOUND()
    {
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1"));

        // Not "unauthorized" -- "not found". A checkpoint carries the entire
        // execution state; even knowledge of its existence must not leak.
        (await Store.ReadAsync("tenant-b", "s-1", "c-1")).ShouldBeNull();
        (await Store.ListAsync("tenant-b", "s-1")).ShouldBeEmpty();
        (await Store.DeleteAsync("tenant-b", "s-1")).ShouldBe(0);

        (await Store.ReadAsync("tenant-a", "s-1", "c-1")).ShouldNotBeNull();
    }

    [Fact]
    public async Task Listing_preserves_creation_order()
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);

        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1") with { CreatedAt = start });
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-2") with
        {
            CreatedAt = start.AddSeconds(1),
            ParentCheckpointId = "c-1",
        });
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-3") with
        {
            CreatedAt = start.AddSeconds(2),
            ParentCheckpointId = "c-2",
        });

        var list = await Store.ListAsync("tenant-a", "s-1");

        list.Select(static record => record.CheckpointId).ShouldBe(["c-1", "c-2", "c-3"]);
        list[1].ParentCheckpointId.ShouldBe("c-1");
    }

    [Fact]
    public async Task Listing_does_NOT_CARRY_the_state_payload()
    {
        // A checkpoint carries kilobytes of opaque JSON; including it in the
        // list would make the checkpoint screen in the UI unusable.
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1"));

        var list = await Store.ListAsync("tenant-a", "s-1");

        var state = list[0].State;
        state.ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Object);
        state.EnumerateObject().ShouldBeEmpty();
    }

    [Fact]
    public async Task Listing_by_run_filters_correctly()
    {
        var runA = TraconId.NewId();
        var runB = TraconId.NewId();
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);

        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1") with { RunId = runA, CreatedAt = start });
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-2") with
        {
            RunId = runB,
            CreatedAt = start.AddSeconds(1),
        });
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-3") with
        {
            RunId = runA,
            CreatedAt = start.AddSeconds(2),
        });

        var list = await Store.ListByRunAsync("tenant-a", runA);

        list.Select(static record => record.CheckpointId).ShouldBe(["c-1", "c-3"]);
    }

    [Fact]
    public async Task Delete_clears_the_entire_session()
    {
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1"));
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-2"));
        await Store.CreateAsync(Record("tenant-a", "s-2", "c-3"));

        (await Store.DeleteAsync("tenant-a", "s-1")).ShouldBe(2);
        (await Store.ListAsync("tenant-a", "s-1")).ShouldBeEmpty();
        (await Store.ListAsync("tenant-a", "s-2")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Nonexistent_checkpoint_returns_null()
        => (await Store.ReadAsync("tenant-a", "s-1", "missing")).ShouldBeNull();

    [Fact]
    public async Task StateSchemaVersion_and_StateMafVersion_round_trip_through_listing_metadata()
    {
        // These are metadata fields carried through verbatim, the
        // same as ParentCheckpointId or RunId — the store does not compute or
        // validate them. Only listing metadata carries them (State is
        // omitted there); Store.ReadAsync's contract is JsonElement only.
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1") with
        {
            StateSchemaVersion = 2,
            StateMafVersion = "1.2.3",
        });

        var listed = (await Store.ListAsync("tenant-a", "s-1")).ShouldHaveSingleItem();

        listed.StateSchemaVersion.ShouldBe(2);
        listed.StateMafVersion.ShouldBe("1.2.3");
    }

    [Fact]
    public async Task A_checkpoint_written_without_version_stamps_lists_back_null()
    {
        // Simulates a row written before these columns existed: nothing sets
        // them, so both must round-trip as null.
        await Store.CreateAsync(Record("tenant-a", "s-1", "c-1"));

        var listed = (await Store.ListAsync("tenant-a", "s-1")).ShouldHaveSingleItem();

        listed.StateSchemaVersion.ShouldBeNull();
        listed.StateMafVersion.ShouldBeNull();
    }

    private static WorkflowCheckpointRecord Record(string tenantId, string sessionId, string checkpointId)
        => new()
        {
            Id = TraconId.NewId(),
            TenantId = tenantId,
            SessionId = sessionId,
            CheckpointId = checkpointId,
            CreatedAt = DateTimeOffset.UtcNow,
            State = DefaultState,
        };

    private static JsonElement DefaultState { get; } =
        JsonDocument.Parse("""{"stepNumber":3,"executors":["writer","editor"]}""").RootElement.Clone();
}
