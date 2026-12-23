using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// Behavior tests for the <see cref="IWebhookStore"/> contract.
/// </summary>
/// <remarks>
/// This contract has no <strong>secret field</strong>. The store only carries
/// the name of the configuration key the secret is read from; tests
/// verify this.
/// </remarks>
public abstract class WebhookStoreContract : TenantIsolationContract<IWebhookStore>
{
    /// <inheritdoc />
    protected override async ValueTask<object> SeedAsync(string tenantId, string name, CancellationToken cancellationToken)
    {
        var subscription = await Store.SaveSubscriptionAsync(
            Subscription(name) with { Id = Guid.NewGuid(), TenantId = tenantId }, cancellationToken);

        await Store.CreateDeliveryAsync(Delivery(subscription.Id) with { TenantId = tenantId }, cancellationToken);

        return name;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> ExistsAsync(string tenantId, object key)
    {
        var subscription = await Store.GetSubscriptionAsync(tenantId, (string)key);

        // Event matching is also locked to the tenant; otherwise one tenant's event
        // would be delivered to another tenant's endpoint.
        var matches = await Store.FindForEventAsync(tenantId, "run.completed");
        matches.Any(item => item.Id == subscription?.Id).ShouldBe(subscription is not null);

        return subscription is not null;
    }

    /// <inheritdoc />
    protected override async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken)
    {
        var deliveries = await Store.QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = tenantId }, cancellationToken);
        var subscriptions = await Store.ListSubscriptionsAsync(tenantId, cancellationToken);

        // Delivery history must also respect the same tenant boundary as the subscription.
        deliveries.Count.ShouldBe(subscriptions.Count);

        return subscriptions.Count;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool?> TryDeleteAsync(string tenantId, object key)
        => await Store.DeleteSubscriptionAsync(tenantId, (string)key);

    private const string Tenant = "test";

    /// <summary>
    /// The name is the client's: names that differ only in letter case are two records. A store that folds
    /// case merges them, and the second save replaces the first without a sign.
    /// </summary>
    [Fact]
    public Task Names_that_differ_only_in_case_are_two_subscriptions()
        => AssertNamesThatDifferOnlyInCaseAreSeparateRecordsAsync();

    [Fact]
    public async Task Saved_subscription_is_read_back()
    {
        await Store.SaveSubscriptionAsync(Subscription(
            events: ["run.completed", "run.failed"],
            secretKey: "Tracon:WebhookSecrets:orders"));

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");

        loaded.ShouldNotBeNull();
        loaded.Url.ShouldBe("https://example.com/hook");
        loaded.Events.ShouldBe(["run.completed", "run.failed"]);
        loaded.SecretConfigurationKey.ShouldBe("Tracon:WebhookSecrets:orders");
        loaded.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task Headers_are_preserved()
    {
        await Store.SaveSubscriptionAsync(Subscription(
            headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Team"] = "platform",
                ["X-Env"] = "prod",
            }));

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");

        loaded.ShouldNotBeNull();
        loaded.Headers.Count.ShouldBe(2);
        loaded.Headers["X-Team"].ShouldBe("platform");
        loaded.Headers["X-Env"].ShouldBe("prod");
    }

    [Fact]
    public async Task Header_configuration_keys_are_preserved()
    {
        // The SAVED record is checked as well as the one read back: a store
        // that returns the written row from its own column list (SQL Server's
        // OUTPUT clause) can drop the field there while a later read has it.
        var saved = await Store.SaveSubscriptionAsync(Subscription() with
        {
            HeaderConfigurationKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Api-Key"] = "Tracon:WebhookSecrets:OrdersKey",
                ["Cookie"] = "Tracon:WebhookSecrets:OrdersSession",
            },
        });

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");

        foreach (var subscription in new[] { saved, loaded.ShouldNotBeNull() })
        {
            subscription.HeaderConfigurationKeys.Count.ShouldBe(2);
            subscription.HeaderConfigurationKeys["X-Api-Key"].ShouldBe("Tracon:WebhookSecrets:OrdersKey");
            subscription.HeaderConfigurationKeys["Cookie"].ShouldBe("Tracon:WebhookSecrets:OrdersSession");
        }

        // Event matching reads the same column list as a plain read.
        (await Store.FindForEventAsync(Tenant, "run.completed")).ShouldHaveSingleItem()
            .HeaderConfigurationKeys["X-Api-Key"].ShouldBe("Tracon:WebhookSecrets:OrdersKey");

        // An update replaces the map; an upsert that leaves the column out of
        // its UPDATE list keeps the old names.
        await Store.SaveSubscriptionAsync(loaded with { HeaderConfigurationKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) });

        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.HeaderConfigurationKeys.ShouldBeEmpty();
    }

    [Fact]
    public async Task Header_names_that_differ_only_in_case_do_not_fail_the_save()
    {
        // A header name is case-insensitive, but a caller's dictionary may be
        // case-sensitive. A store that folds the names must not throw on the
        // pair: the save answered 500 when it did.
        var saved = await Store.SaveSubscriptionAsync(Subscription(
            headers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["X-Team"] = "one",
                ["x-team"] = "two",
            }));

        saved.Headers.Count.ShouldBeInRange(1, 2);
        (await Store.GetSubscriptionAsync(Tenant, "orders")).ShouldNotBeNull();
    }

    [Fact]
    public async Task Saving_the_same_name_a_second_time_overwrites_it()
    {
        await Store.SaveSubscriptionAsync(Subscription(url: "https://one.example.com/hook"));
        await Store.SaveSubscriptionAsync(Subscription(url: "https://two.example.com/hook"));

        var all = await Store.ListSubscriptionsAsync(Tenant);

        all.Count.ShouldBe(1);
        all[0].Url.ShouldBe("https://two.example.com/hook");
    }

    /// <summary>
    /// A subscription saved over the one that holds its name keeps the identifier and the creation time of the one it
    /// replaces; everything else is the new one's.
    /// </summary>
    /// <remarks>
    /// The identifier is what the deliveries of the subscription name, and the creation time says when the name first got
    /// a subscription. A store that takes the new record's identifier orphans the history, and one that takes its creation
    /// time moves it forward every time an administrator edits the subscription.
    /// </remarks>
    [Fact]
    public async Task Saving_over_a_subscription_keeps_its_identifier_and_its_creation_time()
    {
        var first = await Store.SaveSubscriptionAsync(Subscription(url: "https://one.example.com/hook"));
        var later = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.Zero);

        var second = await Store.SaveSubscriptionAsync(Subscription(url: "https://two.example.com/hook") with { CreatedAt = later, UpdatedAt = later });

        second.Id.ShouldBe(first.Id);
        second.CreatedAt.ShouldBe(first.CreatedAt);
        second.UpdatedAt.ShouldBe(later);
        second.Url.ShouldBe("https://two.example.com/hook");

        var read = (await Store.GetSubscriptionAsync(Tenant, "orders")).ShouldNotBeNull();

        read.Id.ShouldBe(first.Id);
        read.CreatedAt.ShouldBe(first.CreatedAt);
    }

    /// <summary>
    /// Writers that save the same name at the same time leave one subscription: the name is unique whoever wins.
    /// </summary>
    /// <remarks>
    /// Two nodes that apply one configuration, or an administrator console that saves twice, race on one name. A store
    /// that looks for the subscription and then adds one lets both writers add.
    /// </remarks>
    [Fact]
    public async Task Writers_that_save_one_name_at_the_same_time_leave_one_subscription()
    {
        // The writers start on threads of their own, released together, at a name of their own each round: saves started one
        // after the other on one thread never overlap, and a task that waits on a gate may be resumed one after the other by
        // the thread that opens it.
        const int Writers = 8;
        const int Rounds = 20;

        for (var round = 0; round < Rounds; round++)
        {
            var name = "racing-" + round;

            var subscriptions = Enumerable.Range(0, Writers).Select(index => Subscription(name: name, url: "https://example.com/" + index)).ToArray();

            var saved = SimultaneousCalls.Run(
                Writers,
                index => Store.SaveSubscriptionAsync(subscriptions[index]).AsTask().GetAwaiter().GetResult());

            (await Store.ListSubscriptionsAsync(Tenant)).Count(subscription => string.Equals(subscription.Name, name, StringComparison.Ordinal)).ShouldBe(1, $"round {round}: two subscriptions hold one name");
            saved.Select(static subscription => subscription.Id).Distinct().Count().ShouldBe(1, $"round {round}: the writers were handed different subscriptions");
        }
    }

    [Fact]
    public async Task Subscribers_for_an_event_are_found()
    {
        await Store.SaveSubscriptionAsync(Subscription(name: "a", events: ["run.completed"]));
        await Store.SaveSubscriptionAsync(Subscription(name: "b", events: ["run.failed"]));
        await Store.SaveSubscriptionAsync(
            Subscription(name: "c", events: ["run.completed", "quota.threshold"]));

        var matches = await Store.FindForEventAsync(Tenant, "run.completed");

        matches.Select(subscription => subscription.Name).ShouldBe(["a", "c"], ignoreOrder: true);
    }

    [Fact]
    public async Task Disabled_subscription_does_not_appear_in_event_search()
    {
        await Store.SaveSubscriptionAsync(
            Subscription(name: "a", events: ["run.completed"], enabled: false));

        (await Store.FindForEventAsync(Tenant, "run.completed")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Event_name_matches_exactly()
    {
        await Store.SaveSubscriptionAsync(Subscription(events: ["run.completed"]));

        // Searching for 'run.completed'; 'run.complete' or 'run.completed.v2'
        // must not match.
        (await Store.FindForEventAsync(Tenant, "run.complete")).ShouldBeEmpty();
        (await Store.FindForEventAsync(Tenant, "run.completed.v2")).ShouldBeEmpty();
        (await Store.FindForEventAsync(Tenant, "run.completed")).Count.ShouldBe(1);
    }

    /// <summary>
    /// An event name is matched by its characters: a subscription to <c>run.completed</c> is not found for
    /// <c>Run.Completed</c>.
    /// </summary>
    /// <remarks>
    /// The event names are fixed identifiers the product publishes. A store that compares them by the collation of its
    /// column finds a subscription for a spelling nobody publishes, on one engine and not on the others.
    /// </remarks>
    [Fact]
    public async Task Event_name_matches_by_its_characters_letter_case_included()
    {
        await Store.SaveSubscriptionAsync(Subscription(events: ["run.completed"]));

        (await Store.FindForEventAsync(Tenant, "Run.Completed")).ShouldBeEmpty();
        (await Store.FindForEventAsync(Tenant, "RUN.COMPLETED")).ShouldBeEmpty();
        (await Store.FindForEventAsync(Tenant, "run.completed")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Another_tenants_subscription_is_not_visible()
    {
        await Store.SaveSubscriptionAsync(Subscription());

        (await Store.GetSubscriptionAsync("other", "orders")).ShouldBeNull();
        (await Store.ListSubscriptionsAsync("other")).ShouldBeEmpty();
        (await Store.FindForEventAsync("other", "run.completed")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Deleted_subscription_is_not_read_back()
    {
        await Store.SaveSubscriptionAsync(Subscription());

        (await Store.DeleteSubscriptionAsync(Tenant, "orders")).ShouldBeTrue();
        (await Store.GetSubscriptionAsync(Tenant, "orders")).ShouldBeNull();
    }

    [Fact]
    public async Task Deleting_a_subscription_also_deletes_its_deliveries()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        await Store.CreateDeliveryAsync(Delivery(subscription.Id));

        await Store.DeleteSubscriptionAsync(Tenant, "orders");

        var deliveries = await Store.QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = Tenant });

        deliveries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Delivery_record_is_read_back()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var delivery = await Store.CreateDeliveryAsync(Delivery(subscription.Id));

        var loaded = await Store.GetDeliveryAsync(delivery.Id);

        loaded.ShouldNotBeNull();
        loaded.EventType.ShouldBe("run.completed");
        loaded.Status.ShouldBe(WebhookDeliveryStatus.Pending);
        loaded.Attempt.ShouldBe(0);
    }

    /// <summary>
    /// The records a call returns, and the ones a later read returns, carry the canonical tenant whichever spelling wrote
    /// them.
    /// </summary>
    /// <remarks>
    /// The caller compares a record's tenant with its own as ordinal text. A store that returns the spelling it was given
    /// makes the answer of the write differ from the answer of the next read.
    /// </remarks>
    [Fact]
    public async Task A_record_written_under_another_spelling_is_returned_and_read_under_the_canonical_tenant()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription() with { TenantId = "TEST" });

        subscription.TenantId.ShouldBe(Tenant);

        var created = await Store.CreateDeliveryAsync(Delivery(subscription.Id) with { TenantId = "Test" });

        created.TenantId.ShouldBe(Tenant);
        (await Store.GetDeliveryAsync(created.Id)).ShouldNotBeNull().TenantId.ShouldBe(Tenant);
        (await Store.QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = "tEST" })).ShouldHaveSingleItem().TenantId.ShouldBe(Tenant);
        (await Store.GetSubscriptionAsync("TEST", "orders")).ShouldNotBeNull().TenantId.ShouldBe(Tenant);
    }

    [Fact]
    public async Task Successful_delivery_result_is_recorded()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var delivery = await Store.CreateDeliveryAsync(Delivery(subscription.Id));
        var deliveredAt = new DateTimeOffset(2026, 8, 3, 12, 5, 0, TimeSpan.Zero);

        await Store.RecordDeliveryResultAsync(new WebhookDeliveryResult
        {
            DeliveryId = delivery.Id,
            Status = WebhookDeliveryStatus.Delivered,
            Attempt = 1,
            ResponseCode = 204,
            RecordedAt = deliveredAt,
        });

        var loaded = await Store.GetDeliveryAsync(delivery.Id);

        loaded.ShouldNotBeNull();
        loaded.Status.ShouldBe(WebhookDeliveryStatus.Delivered);
        loaded.ResponseCode.ShouldBe(204);
        loaded.Attempt.ShouldBe(1);
        loaded.DeliveredAt.ShouldBe(deliveredAt);
    }

    [Fact]
    public async Task Failed_delivery_does_not_record_a_delivery_time()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var delivery = await Store.CreateDeliveryAsync(Delivery(subscription.Id));

        await Store.RecordDeliveryResultAsync(new WebhookDeliveryResult
        {
            DeliveryId = delivery.Id,
            Status = WebhookDeliveryStatus.Failed,
            Attempt = 5,
            ResponseCode = 500,
            Error = "HTTP 500",
            RecordedAt = DateTimeOffset.UtcNow,
        });

        var loaded = await Store.GetDeliveryAsync(delivery.Id);

        loaded.ShouldNotBeNull();
        loaded.Status.ShouldBe(WebhookDeliveryStatus.Failed);
        loaded.Error.ShouldBe("HTTP 500");
        loaded.DeliveredAt.ShouldBeNull();
    }

    [Fact]
    public async Task Deliveries_are_filtered_by_status()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var first = await Store.CreateDeliveryAsync(Delivery(subscription.Id));
        await Store.CreateDeliveryAsync(Delivery(subscription.Id));

        await Store.RecordDeliveryResultAsync(new WebhookDeliveryResult
        {
            DeliveryId = first.Id,
            Status = WebhookDeliveryStatus.Delivered,
            Attempt = 1,
            RecordedAt = DateTimeOffset.UtcNow,
        });

        var delivered = await Store.QueryDeliveriesAsync(new WebhookDeliveryQuery
        {
            TenantId = Tenant,
            Status = WebhookDeliveryStatus.Delivered,
        });

        delivered.Count.ShouldBe(1);
        delivered[0].Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task Failure_counter_counts_every_concurrent_failure()
    {
        // Deliveries of one subscription run on several job slots at once. A counter that is read, raised and
        // written back in separate steps loses the increments of the writers that overlap. The writers start on threads
        // of their own, released together, and each reports many failures to a subscription of its own each round: the
        // window two overlapping reports need is a few instructions wide in a store that keeps its counter in memory.
        const int Writers = 8;
        const int PerWriter = 10;
        const int Rounds = 10;

        for (var round = 0; round < Rounds; round++)
        {
            var name = "counting-" + round;
            var subscription = await Store.SaveSubscriptionAsync(Subscription(name: name));
            var now = DateTimeOffset.UtcNow;

            SimultaneousCalls.Run(
                Writers,
                _ =>
                {
                    for (var index = 0; index < PerWriter; index++)
                    {
                        Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, int.MaxValue, now).AsTask().GetAwaiter().GetResult();
                    }
                });

            (await Store.GetSubscriptionAsync(Tenant, name))!.ConsecutiveFailures.ShouldBe(Writers * PerWriter, $"round {round}: a failure was not counted");
        }
    }

    [Fact]
    public async Task Failure_counter_increments_and_disables_the_subscription_at_the_threshold()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;

        // Threshold 3: the first two failures do not disable it.
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 3, now)).ShouldBeFalse();
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 3, now)).ShouldBeFalse();

        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.Enabled.ShouldBeTrue();

        // The third one disables it and reports that.
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 3, now)).ShouldBeTrue();

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");
        loaded.ShouldNotBeNull();
        loaded.Enabled.ShouldBeFalse();
        loaded.ConsecutiveFailures.ShouldBe(3);
    }

    [Fact]
    public async Task Successful_delivery_resets_the_counter()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;

        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 5, now);
        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 5, now);
        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), true, 5, now);

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");

        loaded.ShouldNotBeNull();
        loaded.ConsecutiveFailures.ShouldBe(0);
        loaded.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task Saving_a_subscription_again_writes_the_failure_counter_it_carries()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;

        // Threshold 2: the second failure disables the subscription.
        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 2, now);
        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 2, now);

        var disabled = await Store.GetSubscriptionAsync(Tenant, "orders");
        disabled.ShouldNotBeNull();
        disabled.Enabled.ShouldBeFalse();
        disabled.ConsecutiveFailures.ShouldBe(2);

        // The management API re-enables a subscription by saving it with the
        // counter at zero. A store that keeps the stored counter undoes that
        // reset without a trace: the next single failure disables it again.
        await Store.SaveSubscriptionAsync(disabled with { Enabled = true, ConsecutiveFailures = 0 });

        var saved = await Store.GetSubscriptionAsync(Tenant, "orders");
        saved.ShouldNotBeNull();
        saved.Enabled.ShouldBeTrue();
        saved.ConsecutiveFailures.ShouldBe(0);

        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 2, now)).ShouldBeFalse();
        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task The_created_delivery_is_the_delivery_a_read_reports()
    {
        // The text and the time the row holds, not those of the call: a SQL store writes U+0000 as U+FFFD and
        // PostgreSQL keeps microseconds.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());

        var created = await Store.CreateDeliveryAsync(Delivery(subscription.Id) with
        {
            EventType = "run\0completed",
            Payload = "{\"text\":\"a\\u0000b\"}\0",
            CreatedAt = new DateTimeOffset(2026, 11, 4, 9, 30, 15, TimeSpan.Zero).AddTicks(7),
        });
        var read = (await Store.GetDeliveryAsync(created.Id)).ShouldNotBeNull();

        created.EventType.ShouldBe(read.EventType);
        created.Payload.ShouldBe(read.Payload);
        created.CreatedAt.ShouldBe(read.CreatedAt);
        created.TenantId.ShouldBe(read.TenantId);
        created.Status.ShouldBe(read.Status);
    }

    [Fact]
    public async Task A_failure_recorded_on_a_subscription_that_is_already_off_does_not_report_a_disable()
    {
        // The answer is "did THIS call switch the subscription off". The delivery job logs a warning on true, so a
        // store that answers true for every failure of a subscription that is off logs "was disabled" again and
        // again for a subscription that stopped long ago.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;

        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 2, now)).ShouldBeFalse();
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 2, now)).ShouldBeTrue();

        // Off now: a further failure counts, and reports nothing.
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 2, now)).ShouldBeFalse();
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 2, now)).ShouldBeFalse();

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");
        loaded.ShouldNotBeNull();
        loaded.Enabled.ShouldBeFalse();
        loaded.ConsecutiveFailures.ShouldBe(4);

        // A subscription an administrator switched off is the same case.
        var switchedOff = await Store.SaveSubscriptionAsync(Subscription("paused", enabled: false));

        (await Store.RecordSubscriptionOutcomeAsync(switchedOff.Id, Guid.NewGuid(), false, 1, now)).ShouldBeFalse();
        (await Store.RecordSubscriptionOutcomeAsync(switchedOff.Id, Guid.NewGuid(), false, 100, now)).ShouldBeFalse();
    }

    [Fact]
    public async Task Exactly_one_of_several_concurrent_failures_at_the_threshold_reports_the_disable()
    {
        // Deliveries of one subscription fail on several job slots at once. The call that crosses the threshold
        // answers true; a store that reads "off" after its own update, or reads the old state without a lock, lets
        // two of them (or none) answer true. The writers start on threads of their own, released together, at a
        // subscription of their own each round.
        const int Writers = 16;
        const int Threshold = 5;
        const int Rounds = 10;

        for (var round = 0; round < Rounds; round++)
        {
            var name = "threshold-" + round;
            var subscription = await Store.SaveSubscriptionAsync(Subscription(name: name));
            var now = DateTimeOffset.UtcNow;

            var answers = SimultaneousCalls.Run(
                Writers,
                _ => Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, Threshold, now).AsTask().GetAwaiter().GetResult());

            answers.Count(answer => answer).ShouldBe(1, $"round {round}: the disable was reported by more than one call, or by none");

            var loaded = await Store.GetSubscriptionAsync(Tenant, name);
            loaded.ShouldNotBeNull();
            loaded.Enabled.ShouldBeFalse($"round {round}");
            loaded.ConsecutiveFailures.ShouldBe(Writers, $"round {round}");
        }
    }

    [Fact]
    public async Task A_success_on_an_off_subscription_resets_the_counter_and_reports_nothing()
    {
        // A success clears the counter whatever the state; it does not switch the subscription back on (only the
        // management API does that).
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;

        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 1, now);

        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), true, 1, now)).ShouldBeFalse();

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");
        loaded.ShouldNotBeNull();
        loaded.Enabled.ShouldBeFalse();
        loaded.ConsecutiveFailures.ShouldBe(0);
    }

    [Fact]
    public async Task A_canceled_token_stops_a_delivery_write_and_leaves_no_delivery()
    {
        // The subscription is saved first with a live token, so the canceled call is the delivery write itself and not
        // the seed of the contract.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await Store.CreateDeliveryAsync(Delivery(subscription.Id), source.Token));

        (await Store.QueryDeliveriesAsync(new WebhookDeliveryQuery { TenantId = Tenant })).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_canceled_token_stops_an_outcome_write_and_leaves_the_counter()
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        var deliveryId = Guid.NewGuid();

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await Store.RecordSubscriptionOutcomeAsync(subscription.Id, deliveryId, false, 1, DateTimeOffset.UtcNow, source.Token));

        var loaded = await Store.GetSubscriptionAsync(Tenant, "orders");
        loaded.ShouldNotBeNull();
        loaded.Enabled.ShouldBeTrue();
        loaded.ConsecutiveFailures.ShouldBe(0);

        // Nothing of the canceled call was written, the delivery it named included: the same failure, written again, is
        // the first one counted.
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, deliveryId, false, 100, DateTimeOffset.UtcNow)).ShouldBeFalse();
        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task An_unknown_subscription_reports_nothing()
    {
        var now = DateTimeOffset.UtcNow;

        (await Store.RecordSubscriptionOutcomeAsync(Guid.NewGuid(), Guid.NewGuid(), false, 1, now)).ShouldBeFalse();
        (await Store.RecordSubscriptionOutcomeAsync(Guid.NewGuid(), Guid.NewGuid(), true, 1, now)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_failure_repeated_for_the_same_delivery_is_counted_once()
    {
        // The delivery job writes a failure again when the answer to its first write was lost. The first write
        // committed; counted again, the subscription would reach its threshold one delivery early.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var deliveryId = Guid.NewGuid();
        var first = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, deliveryId, false, 20, first)).ShouldBeFalse();
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, deliveryId, false, 20, first.AddMinutes(1))).ShouldBeFalse();

        var loaded = (await Store.GetSubscriptionAsync(Tenant, "orders")).ShouldNotBeNull();
        loaded.ConsecutiveFailures.ShouldBe(1);
        loaded.Enabled.ShouldBeTrue();

        // The repeat changed nothing, not even the update time.
        loaded.UpdatedAt.ShouldBe(first);
    }

    [Fact]
    public async Task Failures_of_different_deliveries_are_each_counted()
    {
        // Only the delivery counted last is remembered. A failure repeated after another delivery's failure was counted
        // is counted again: D1, D2, D1 is three. That is the accepted limit: a repeat comes within the short window the
        // job retries its write in, and another delivery of the subscription must fail in that same window.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, first, false, 20, now);
        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, second, false, 20, now);
        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, first, false, 20, now);

        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.ConsecutiveFailures.ShouldBe(3);
    }

    [Fact]
    public async Task Concurrent_failures_of_the_same_delivery_are_counted_once()
    {
        // A write repeated after a lost answer can overlap the first one. A store that reads the remembered delivery
        // without the lock (or the compare-and-swap) that guards the counter lets both see the delivery as new and
        // counts it twice. The writers start on threads of their own, released together, at a subscription of their own
        // each round.
        const int Writers = 8;
        const int PerWriter = 5;
        const int Rounds = 10;

        for (var round = 0; round < Rounds; round++)
        {
            var name = "same-delivery-" + round;
            var subscription = await Store.SaveSubscriptionAsync(Subscription(name: name));
            var deliveryId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            var answers = SimultaneousCalls.Run(
                Writers,
                _ =>
                {
                    var disabled = false;

                    for (var index = 0; index < PerWriter; index++)
                    {
                        disabled |= Store.RecordSubscriptionOutcomeAsync(subscription.Id, deliveryId, false, 1, now).AsTask().GetAwaiter().GetResult();
                    }

                    return disabled;
                });

            answers.Count(answer => answer).ShouldBe(1, $"round {round}: the disable was reported by more than one call, or by none");

            var loaded = (await Store.GetSubscriptionAsync(Tenant, name)).ShouldNotBeNull();
            loaded.ConsecutiveFailures.ShouldBe(1, $"round {round}: one delivery's failure was counted more than once");
            loaded.Enabled.ShouldBeFalse($"round {round}");
        }
    }

    [Fact]
    public async Task A_repeated_failure_after_the_disable_reports_nothing_and_counts_nothing()
    {
        // The first write switched the subscription off and its answer was lost. The repeat must neither report the
        // disable a second time nor count past the threshold.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var deliveryId = Guid.NewGuid();
        var first = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, deliveryId, false, 1, first)).ShouldBeTrue();
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, deliveryId, false, 1, first.AddMinutes(1))).ShouldBeFalse();

        var loaded = (await Store.GetSubscriptionAsync(Tenant, "orders")).ShouldNotBeNull();
        loaded.Enabled.ShouldBeFalse();
        loaded.ConsecutiveFailures.ShouldBe(1);
        loaded.UpdatedAt.ShouldBe(first);

        // Another delivery's failure on the subscription that is off is still counted.
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 1, first)).ShouldBeFalse();
        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.ConsecutiveFailures.ShouldBe(2);
    }

    [Fact]
    public async Task A_success_between_a_failure_and_its_repeat_leaves_the_counter_at_zero()
    {
        // Deliveries of one subscription run at the same time: D1's failure is counted, D2 succeeds, and D1's write
        // comes again. A success that forgot D1 would let the repeat count it, and the counter would read one failure
        // after a success.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;
        var failed = Guid.NewGuid();

        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, failed, false, 20, now);
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), true, 20, now)).ShouldBeFalse();
        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, failed, false, 20, now)).ShouldBeFalse();

        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.ConsecutiveFailures.ShouldBe(0);
    }

    [Fact]
    public async Task Saving_a_subscription_again_keeps_the_delivery_its_counter_last_counted()
    {
        // The delivery counted last is the store's, not the subscription's: a save does not carry it and must not clear
        // it. The management API saves a subscription with the counter at zero to enable it again; a late repeat of the
        // failure counted before that is not a new failure, and a new delivery's failure is.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var now = DateTimeOffset.UtcNow;
        var counted = Guid.NewGuid();

        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, counted, false, 20, now);

        var stored = (await Store.GetSubscriptionAsync(Tenant, "orders")).ShouldNotBeNull();
        await Store.SaveSubscriptionAsync(stored with { ConsecutiveFailures = 0 });

        (await Store.RecordSubscriptionOutcomeAsync(subscription.Id, counted, false, 20, now)).ShouldBeFalse();
        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.ConsecutiveFailures.ShouldBe(0);

        await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.NewGuid(), false, 20, now);
        (await Store.GetSubscriptionAsync(Tenant, "orders"))!.ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task An_empty_delivery_id_is_rejected_and_counts_nothing()
    {
        // An empty identifier would make every delivery the same one, and the counter would quietly count too few.
        var subscription = await Store.SaveSubscriptionAsync(Subscription());

        await Should.ThrowAsync<ArgumentException>(
            async () => await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.Empty, false, 1, DateTimeOffset.UtcNow));
        await Should.ThrowAsync<ArgumentException>(
            async () => await Store.RecordSubscriptionOutcomeAsync(subscription.Id, Guid.Empty, true, 1, DateTimeOffset.UtcNow));

        var loaded = (await Store.GetSubscriptionAsync(Tenant, "orders")).ShouldNotBeNull();
        loaded.Enabled.ShouldBeTrue();
        loaded.ConsecutiveFailures.ShouldBe(0);
    }

    [Theory]
    [InlineData(WebhookDeliveryStatus.Failed)]
    [InlineData(WebhookDeliveryStatus.Dropped)]
    public async Task A_delivery_that_ended_without_success_is_reopened_as_pending(WebhookDeliveryStatus ended)
    {
        var delivery = await EndedDeliveryAsync(ended);

        (await Store.TryReopenDeliveryAsync(Tenant, delivery.Id)).ShouldBeTrue();

        // Only the status changes: the identifier and the payload are the recipient's, and the last attempt stays
        // readable until the next one records its own.
        (await Store.GetDeliveryAsync(delivery.Id)).ShouldBe(delivery with { Status = WebhookDeliveryStatus.Pending });

        // Pending now, so a second call has nothing to reopen.
        (await Store.TryReopenDeliveryAsync(Tenant, delivery.Id)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(WebhookDeliveryStatus.Pending)]
    [InlineData(WebhookDeliveryStatus.Delivered)]
    public async Task A_delivery_that_is_waiting_or_was_accepted_is_not_reopened(WebhookDeliveryStatus status)
    {
        var delivery = await EndedDeliveryAsync(status);

        (await Store.TryReopenDeliveryAsync(Tenant, delivery.Id)).ShouldBeFalse();

        (await Store.GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);
    }

    [Fact]
    public async Task A_delivery_is_reopened_only_for_its_own_tenant()
    {
        var delivery = await EndedDeliveryAsync(WebhookDeliveryStatus.Failed);

        (await Store.TryReopenDeliveryAsync("another-tenant", delivery.Id)).ShouldBeFalse();
        (await Store.TryReopenDeliveryAsync(Tenant, Guid.NewGuid())).ShouldBeFalse();

        (await Store.GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);

        // The tenant's own other spelling names the same tenant.
        (await Store.TryReopenDeliveryAsync("TEST", delivery.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task Concurrent_reopens_of_one_delivery_let_exactly_one_win()
    {
        // Each winner queues the delivery, so two winners send it twice. The writers start on threads of their own,
        // released together, at a delivery of their own each round.
        const int Writers = 8;
        const int Rounds = 20;

        var subscription = await Store.SaveSubscriptionAsync(Subscription());

        for (var round = 0; round < Rounds; round++)
        {
            var delivery = await Store.CreateDeliveryAsync(Delivery(subscription.Id) with
            {
                Status = round % 2 == 0 ? WebhookDeliveryStatus.Failed : WebhookDeliveryStatus.Dropped,
            });

            var answers = SimultaneousCalls.Run(
                Writers,
                _ => Store.TryReopenDeliveryAsync(Tenant, delivery.Id).AsTask().GetAwaiter().GetResult());

            answers.Count(answer => answer).ShouldBe(1, $"round {round}: the delivery was reopened by more than one call, or by none");
            (await Store.GetDeliveryAsync(delivery.Id)).ShouldNotBeNull().Status.ShouldBe(WebhookDeliveryStatus.Pending, $"round {round}");
        }
    }

    [Fact]
    public async Task A_canceled_token_stops_a_reopen_and_leaves_the_delivery()
    {
        var delivery = await EndedDeliveryAsync(WebhookDeliveryStatus.Failed);
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await Store.TryReopenDeliveryAsync(Tenant, delivery.Id, source.Token));

        (await Store.GetDeliveryAsync(delivery.Id)).ShouldBe(delivery);
    }

    /// <summary>A delivery of a new subscription whose one attempt left it in <paramref name="status"/>.</summary>
    private async Task<WebhookDelivery> EndedDeliveryAsync(WebhookDeliveryStatus status)
    {
        var subscription = await Store.SaveSubscriptionAsync(Subscription());
        var delivery = await Store.CreateDeliveryAsync(Delivery(subscription.Id));

        if (status != WebhookDeliveryStatus.Pending)
        {
            await Store.RecordDeliveryResultAsync(new WebhookDeliveryResult
            {
                DeliveryId = delivery.Id,
                Status = status,
                Attempt = 5,
                ResponseCode = status == WebhookDeliveryStatus.Delivered ? 204 : 500,
                Error = status == WebhookDeliveryStatus.Delivered ? null : "HTTP 500",
                RecordedAt = new DateTimeOffset(2026, 8, 3, 12, 5, 0, TimeSpan.Zero),
            });
        }

        return (await Store.GetDeliveryAsync(delivery.Id)).ShouldNotBeNull();
    }

    private static WebhookSubscription Subscription(
        string name = "orders",
        string url = "https://example.com/hook",
        IReadOnlyList<string>? events = null,
        string? secretKey = null,
        IReadOnlyDictionary<string, string>? headers = null,
        bool enabled = true)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            Name = name,
            Url = url,
            Events = events ?? ["run.completed"],
            SecretConfigurationKey = secretKey,
            Headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Enabled = enabled,
            CreatedAt = new DateTimeOffset(2026, 8, 3, 9, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 8, 3, 9, 0, 0, TimeSpan.Zero),
        };

    private static WebhookDelivery Delivery(Guid subscriptionId)
        => new()
        {
            Id = Guid.NewGuid(),
            SubscriptionId = subscriptionId,
            TenantId = Tenant,
            EventType = "run.completed",
            Payload = """{"event":"run.completed"}""",
            Status = WebhookDeliveryStatus.Pending,
            CreatedAt = new DateTimeOffset(2026, 8, 3, 12, 0, 0, TimeSpan.Zero),
        };
}
