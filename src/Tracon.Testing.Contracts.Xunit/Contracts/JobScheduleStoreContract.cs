
namespace Tracon.Testing.Contracts.Storage;

/// <summary>Behavior tests for the <see cref="IJobScheduleStore"/> contract.</summary>
public abstract class JobScheduleStoreContract : TenantIsolationContract<IJobScheduleStore>
{
    /// <inheritdoc />
    protected override async ValueTask<object> SeedAsync(string tenantId, string name, CancellationToken cancellationToken)
    {
        await Store.SaveAsync(TestData.Schedule(tenantId, name), cancellationToken);
        return name;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> ExistsAsync(string tenantId, object key)
        => await Store.GetAsync(tenantId, (string)key) is not null;

    /// <inheritdoc />
    protected override async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken)
        => (await Store.ListAsync(tenantId, cancellationToken)).Count;

    /// <inheritdoc />
    protected override async ValueTask<bool?> TryDeleteAsync(string tenantId, object key)
        => await Store.DeleteAsync(tenantId, (string)key);

    /// <summary>
    /// The name is the client's: names that differ only in letter case are two records. A store that folds
    /// case merges them, and the second save replaces the first without a sign.
    /// </summary>
    [Fact]
    public Task Names_that_differ_only_in_case_are_two_schedules()
        => AssertNamesThatDifferOnlyInCaseAreSeparateRecordsAsync();

    [Fact]
    public async Task SaveAsync_assigns_an_id_to_a_new_schedule()
    {
        var saved = await Store.SaveAsync(TestData.Schedule());

        saved.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task SaveAsync_keeps_the_id_and_updates_for_the_same_name()
    {
        var first = await Store.SaveAsync(TestData.Schedule());
        var second = await Store.SaveAsync(TestData.Schedule() with { TargetName = "new-target" });

        second.Id.ShouldBe(first.Id);

        var fetched = await Store.GetAsync("default", "night-report");
        fetched!.TargetName.ShouldBe("new-target");
    }

    /// <summary>
    /// What <c>SaveAsync</c> hands back is the schedule as the store holds it: the same record <c>GetAsync</c> reports
    /// an instant later, not the one the caller passed in.
    /// </summary>
    /// <remarks>
    /// A SQL store writes U+0000 as U+FFFD, PostgreSQL keeps microseconds, and a <c>jsonb</c> payload loses its
    /// spaces. A return value built from the call would carry the caller's text, the caller's ticks and the caller's
    /// spaces, and the response of a <c>PUT</c> would differ from the <c>GET</c> that follows it.
    /// </remarks>
    [Fact]
    public async Task The_saved_schedule_is_the_schedule_a_read_reports()
    {
        var instant = new DateTimeOffset(2026, 11, 4, 9, 30, 15, TimeSpan.Zero).AddTicks(7);

        var saved = await Store.SaveAsync(TestData.Schedule() with
        {
            TargetName = "agent\0name",
            Payload = TestData.State("{ \"key\" :  \"value\" }"),
            NextRunAt = instant,
            LastRunAt = instant,
            UpdatedAt = instant,
        });
        var read = (await Store.GetAsync("default", "night-report")).ShouldNotBeNull();

        saved.Id.ShouldBe(read.Id);
        saved.TargetName.ShouldBe(read.TargetName);
        saved.Payload.GetRawText().ShouldBe(read.Payload.GetRawText());
        saved.NextRunAt.ShouldBe(read.NextRunAt);
        saved.LastRunAt.ShouldBe(read.LastRunAt);
        saved.CreatedAt.ShouldBe(read.CreatedAt);
        saved.UpdatedAt.ShouldBe(read.UpdatedAt);
        saved.CreatedBy.ShouldBe(read.CreatedBy);
        saved.Lane.ShouldBe(read.Lane);
        saved.UserId.ShouldBe(read.UserId);
    }

    /// <summary>
    /// The user a schedule's runs are attributed to survives the store, is replaced by the next save with the payload of
    /// that same save, and is read back as no user when none is set. It sits last among the columns a SQL store reads, so
    /// a reader that miscounts the ordinals reads the lane or the user wrong.
    /// </summary>
    [Fact]
    public async Task The_user_a_schedule_runs_as_round_trips_and_follows_the_last_save()
    {
        var first = await Store.SaveAsync(TestData.Schedule() with { UserId = "ada", Lane = "nightly" });

        first.UserId.ShouldBe("ada");
        first.Lane.ShouldBe("nightly");

        var second = await Store.SaveAsync(TestData.Schedule() with { UserId = "cem", Payload = TestData.State("[\"edited\"]") });
        var read = (await Store.GetAsync("default", "night-report")).ShouldNotBeNull();

        second.Id.ShouldBe(first.Id);
        read.UserId.ShouldBe("cem");
        read.Payload.EnumerateArray().Single().GetString().ShouldBe("edited", "the user and the payload come from the same save");
        read.Lane.ShouldBe(JobLanes.Default);

        var cleared = await Store.SaveAsync(TestData.Schedule() with { UserId = null, NextRunAt = DateTimeOffset.UtcNow.AddMinutes(-1) });

        cleared.UserId.ShouldBeNull();
        (await Store.GetAsync("default", "night-report")).ShouldNotBeNull().UserId.ShouldBeNull();

        // The worker reads due schedules through its own query; it sees the same user.
        await Store.SaveAsync(TestData.Schedule() with { UserId = "ada", NextRunAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        (await Store.ListDueAsync(DateTimeOffset.UtcNow)).Single(schedule => schedule.Id == first.Id).UserId.ShouldBe("ada");
    }

    /// <summary>A user longer than a run's user may be is refused, in every store: the SQL Server column holds 200 characters.</summary>
    [Fact]
    public async Task A_user_longer_than_a_runs_user_is_refused()
    {
        await Should.ThrowAsync<ArgumentException>(
            async () => await Store.SaveAsync(TestData.Schedule() with { UserId = new string('u', RunLabels.MaxUserIdLength + 1) }));

        (await Store.GetAsync("default", "night-report")).ShouldBeNull();
    }

    /// <summary>The user a schedule records is the tenant's: another tenant reads neither the schedule nor its user.</summary>
    [Fact]
    public async Task The_user_a_schedule_runs_as_stays_in_its_tenant()
    {
        await Store.SaveAsync(TestData.Schedule(tenantId: "tenant-a") with { UserId = "ada" });

        (await Store.GetAsync("tenant-b", "night-report")).ShouldBeNull();
        (await Store.ListAsync("tenant-b")).ShouldBeEmpty();
        (await Store.GetAsync("tenant-a", "night-report")).ShouldNotBeNull().UserId.ShouldBe("ada");
    }

    /// <summary>
    /// A schedule saved with no payload round-trips through every provider.
    /// </summary>
    /// <remarks>
    /// An unset payload used to be written as the literal
    /// <c>null</c>, which SQL Server's <c>CHECK (ISJSON(payload) = 1)</c>
    /// rejects, while Postgres and SQLite accepted it - a provider divergence
    /// no in-memory test could see. The empty array satisfies all three, and
    /// the read-back has to agree with what was written.
    /// </remarks>
    [Fact]
    public async Task SaveAsync_round_trips_a_schedule_that_carries_no_payload()
    {
        var saved = await Store.SaveAsync(TestData.Schedule() with { Payload = default });

        saved.Payload.ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Array);
        saved.Payload.GetArrayLength().ShouldBe(0);

        var fetched = await Store.GetAsync("default", "night-report");
        fetched!.Payload.ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Array);
        fetched.Payload.GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task GetAsync_returns_null_for_another_tenant()
    {
        await Store.SaveAsync(TestData.Schedule(tenantId: "tenant-a"));

        (await Store.GetAsync("tenant-b", "night-report")).ShouldBeNull();
    }

    [Fact]
    public async Task DeleteAsync_removes_an_existing_schedule()
    {
        await Store.SaveAsync(TestData.Schedule());

        (await Store.DeleteAsync("default", "night-report")).ShouldBeTrue();
        (await Store.GetAsync("default", "night-report")).ShouldBeNull();
    }

    [Fact]
    public async Task ListAsync_returns_only_that_tenant()
    {
        await Store.SaveAsync(TestData.Schedule(tenantId: "tenant-a", name: "s1"));
        await Store.SaveAsync(TestData.Schedule(tenantId: "tenant-b", name: "s2"));

        var list = await Store.ListAsync("tenant-a");

        list.ShouldHaveSingleItem();
        list[0].Name.ShouldBe("s1");
    }

    [Fact]
    public async Task ListDueAsync_returns_only_enabled_and_due_schedules()
    {
        var now = PrecisionSafeUtcNow();

        await Store.SaveAsync(TestData.Schedule(name: "due") with { NextRunAt = now.AddMinutes(-1) });
        await Store.SaveAsync(TestData.Schedule(name: "not-due") with { NextRunAt = now.AddMinutes(5) });
        await Store.SaveAsync(TestData.Schedule(name: "disabled") with { NextRunAt = now.AddMinutes(-1), Enabled = false });

        var due = await Store.ListDueAsync(now);

        due.ShouldHaveSingleItem();
        due[0].Name.ShouldBe("due");
    }

    [Fact]
    public async Task TryClaimNextRunAsync_fails_when_the_expected_value_does_not_match()
    {
        var now = PrecisionSafeUtcNow();
        var saved = await Store.SaveAsync(TestData.Schedule() with { NextRunAt = now });

        var claimed = await Store.TryClaimNextRunAsync(saved.Id, now.AddMinutes(-1), now.AddHours(1), now);

        claimed.ShouldBeFalse();
        (await Store.GetAsync("default", "night-report"))!.NextRunAt.ShouldBe(now);
    }

    [Fact]
    public async Task TryClaimNextRunAsync_a_second_claim_prevents_the_conflict()
    {
        var now = PrecisionSafeUtcNow();
        var saved = await Store.SaveAsync(TestData.Schedule() with { NextRunAt = now });

        var first = await Store.TryClaimNextRunAsync(saved.Id, now, now.AddDays(1), now);
        var second = await Store.TryClaimNextRunAsync(saved.Id, now, now.AddDays(2), now);

        first.ShouldBeTrue();
        second.ShouldBeFalse();
    }

    private static DateTimeOffset PrecisionSafeUtcNow()
        => DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>
    /// A NUL character in a schedule's payload does not fail the save.
    /// </summary>
    /// <remarks>
    /// PostgreSQL cannot hold the escape <c>\u0000</c> in a <c>jsonb</c> value. A store may keep
    /// it or write U+FFFD in its place; it must not refuse the schedule.
    /// </remarks>
    [Fact]
    public async Task A_schedule_whose_payload_holds_a_NUL_character_is_stored()
    {
        await Store.SaveAsync(TestData.Schedule() with { Payload = TestData.State("[\"before\\u0000after\"]") });

        var kept = (await Store.GetAsync("default", "night-report")).ShouldNotBeNull();
        kept.Payload.EnumerateArray().Single().GetString().ShouldBeOneOf("before\0after", "before\uFFFDafter");
    }
}
