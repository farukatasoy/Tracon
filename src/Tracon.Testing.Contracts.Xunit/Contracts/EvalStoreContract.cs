using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

/// <summary>Behavior tests for the <see cref="IEvalStore"/> contract.</summary>
public abstract class EvalStoreContract : TenantIsolationContract<IEvalStore>
{
    /// <inheritdoc />
    protected override async ValueTask<object> SeedAsync(string tenantId, string name, CancellationToken cancellationToken)
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite(tenantId, name), cancellationToken);
        await Store.CreateRunAsync(TestData.EvalRun(tenantId, suite.Id), cancellationToken);
        return name;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> ExistsAsync(string tenantId, object key)
        => await Store.GetSuiteAsync(tenantId, (string)key) is not null;

    /// <inheritdoc />
    protected override async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken)
        => (await Store.ListSuitesAsync(tenantId, cancellationToken)).Count;

    /// <inheritdoc />
    protected override async ValueTask<bool?> TryDeleteAsync(string tenantId, object key)
        => await Store.DeleteSuiteAsync(tenantId, (string)key);

    /// <summary>
    /// The name is the client's: names that differ only in letter case are two records. A store that folds
    /// case merges them, and the second save replaces the first without a sign.
    /// </summary>
    [Fact]
    public Task Names_that_differ_only_in_case_are_two_suites()
        => AssertNamesThatDifferOnlyInCaseAreSeparateRecordsAsync();

    [Fact]
    public async Task SaveSuiteAsync_assigns_an_id_to_a_new_suite()
    {
        var saved = await Store.SaveSuiteAsync(TestData.EvalSuite());

        saved.Id.ShouldNotBe(Guid.Empty);
        saved.CreatedAt.ShouldNotBe(default);
        saved.UpdatedAt.ShouldNotBe(default);
    }

    /// <summary>
    /// A suite saved with no checks round-trips through every provider.
    /// </summary>
    /// <remarks>
    /// The eval side of the same class as the schedule payload: the unset
    /// value used to reach the column as the literal <c>null</c>, which SQL
    /// Server's <c>CHECK (ISJSON(checks) = 1)</c> rejects.
    /// </remarks>
    [Fact]
    public async Task SaveSuiteAsync_round_trips_a_suite_that_carries_no_checks()
    {
        var saved = await Store.SaveSuiteAsync(TestData.EvalSuite() with { Checks = default });

        saved.Checks.ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Array);
        saved.Checks.GetArrayLength().ShouldBe(0);

        var fetched = await Store.GetSuiteAsync("default", saved.Name);
        fetched!.Checks.ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Array);
        fetched.Checks.GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task SaveSuiteAsync_keeps_the_id_for_the_same_name_and_updates()
    {
        var first = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var second = await Store.SaveSuiteAsync(TestData.EvalSuite() with { Description = "updated" });

        second.Id.ShouldBe(first.Id);

        var fetched = await Store.GetSuiteAsync("default", "customer-support-team");
        fetched!.Description.ShouldBe("updated");
    }

    [Fact]
    public async Task GetSuiteAsync_returns_null_for_another_tenant()
    {
        await Store.SaveSuiteAsync(TestData.EvalSuite(tenantId: "tenant-a"));

        (await Store.GetSuiteAsync("tenant-b", "customer-support-team")).ShouldBeNull();
    }

    [Fact]
    public async Task ListSuitesAsync_returns_only_that_tenant()
    {
        await Store.SaveSuiteAsync(TestData.EvalSuite(tenantId: "tenant-a", name: "s1"));
        await Store.SaveSuiteAsync(TestData.EvalSuite(tenantId: "tenant-b", name: "s2"));

        var list = await Store.ListSuitesAsync("tenant-a");

        list.ShouldHaveSingleItem();
        list[0].Name.ShouldBe("s1");
    }

    [Fact]
    public async Task DeleteSuiteAsync_also_deletes_its_cases_and_runs()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id)]);
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id));

        (await Store.DeleteSuiteAsync("default", "customer-support-team")).ShouldBeTrue();

        (await Store.ListCasesAsync(suite.Id)).ShouldBeEmpty();
        (await Store.GetRunAsync("default", run.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task ReplaceCasesAsync_assigns_sequence_numbers_and_replaces_previous_cases()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var saved = await Store.ReplaceCasesAsync(
            suite.Id,
            [TestData.EvalCase(suite.Id, "first"), TestData.EvalCase(suite.Id, "second")]);

        saved[0].Seq.ShouldBe(0);
        saved[1].Seq.ShouldBe(1);
        saved[0].SuiteId.ShouldBe(suite.Id);

        var replaced = await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id, "single")]);

        replaced.Count.ShouldBe(1);
        (await Store.ListCasesAsync(suite.Id)).Count.ShouldBe(1);
        (await Store.ListCasesAsync(suite.Id))[0].Query.ShouldBe("single");
    }

    [Fact]
    public async Task ReplaceCasesAsync_stores_expected_tool_calls_and_context()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var input = TestData.EvalCase(suite.Id) with
        {
            ExpectedOutput = "expected",
            ExpectedToolCalls =
            [
                new EvalExpectedToolCall { Name = "get_order_status" },
                new EvalExpectedToolCall { Name = "get_shipping_status" },
            ],
            Context = "extra context",
        };

        await Store.ReplaceCasesAsync(suite.Id, [input]);
        var loaded = (await Store.ListCasesAsync(suite.Id))[0];

        loaded.ExpectedOutput.ShouldBe("expected");
        ShouldHaveExpectedCalls(loaded, ("get_order_status", null), ("get_shipping_status", null));
        loaded.Context.ShouldBe("extra context");
    }

    /// <summary>
    /// An argument of every JSON kind survives the round trip, and a call
    /// without arguments stays distinct from one with an empty set.
    /// </summary>
    /// <returns>The test task.</returns>
    /// <remarks>
    /// The column is <c>jsonb</c> in PostgreSQL and text elsewhere. <c>jsonb</c>
    /// normalizes number spelling and object member order, so the comparison is
    /// by JSON meaning; an argument that comes back as a different KIND (a
    /// number as a string, a nested object as text) is the failure this guards.
    /// </remarks>
    [Fact]
    public async Task ReplaceCasesAsync_round_trips_an_expected_argument_of_every_json_kind()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var input = TestData.EvalCase(suite.Id) with
        {
            ExpectedToolCalls =
            [
                new EvalExpectedToolCall
                {
                    Name = "create_ticket",
                    Arguments = Arguments(
                        ("title", "\"Printer \\\"jam\\\" \u00fc\""),
                        ("priority", "2"),
                        ("ratio", "0.25"),
                        ("urgent", "true"),
                        ("resolved", "false"),
                        ("assignee", "null"),
                        ("tags", "[\"a\",[1,2],{\"k\":\"v\"}]"),
                        ("address", "{\"city\":\"Izmir\",\"geo\":{\"lat\":38.4,\"lon\":27.1}}")),
                },
                new EvalExpectedToolCall { Name = "close_ticket" },
                new EvalExpectedToolCall { Name = "ping", Arguments = Arguments() },
            ],
        };

        await Store.ReplaceCasesAsync(suite.Id, [input]);
        var calls = (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem().ExpectedToolCalls;

        calls.Select(static call => call.Name).ShouldBe(["create_ticket", "close_ticket", "ping"]);

        var arguments = calls[0].Arguments.ShouldNotBeNull();
        arguments.Keys.ShouldBe(
            ["title", "priority", "ratio", "urgent", "resolved", "assignee", "tags", "address"],
            ignoreOrder: true);
        arguments["title"].ValueKind.ShouldBe(System.Text.Json.JsonValueKind.String);
        arguments["title"].GetString().ShouldBe("Printer \"jam\" \u00fc");
        arguments["priority"].GetDecimal().ShouldBe(2m);
        arguments["ratio"].GetDecimal().ShouldBe(0.25m);
        arguments["urgent"].ValueKind.ShouldBe(System.Text.Json.JsonValueKind.True);
        arguments["resolved"].ValueKind.ShouldBe(System.Text.Json.JsonValueKind.False);
        arguments["assignee"].ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        arguments["tags"].GetArrayLength().ShouldBe(3);
        arguments["tags"][1][1].GetInt32().ShouldBe(2);
        arguments["tags"][2].GetProperty("k").GetString().ShouldBe("v");
        arguments["address"].GetProperty("city").GetString().ShouldBe("Izmir");
        arguments["address"].GetProperty("geo").GetProperty("lon").GetDecimal().ShouldBe(27.1m);

        calls[1].Arguments.ShouldBeNull();
        calls[2].Arguments.ShouldNotBeNull().ShouldBeEmpty();
    }

    /// <summary>A case that expects no tool call reads back an empty list, never <see langword="null"/>.</summary>
    /// <returns>The test task.</returns>
    [Fact]
    public async Task ReplaceCasesAsync_reads_back_an_empty_list_for_a_case_that_expects_no_tool_call()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id)]);

        (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem().ExpectedToolCalls.ShouldBeEmpty();
    }

    /// <summary>Whether this store's backing state can be written to directly (SQL providers only).</summary>
    protected virtual bool SupportsRawSql => false;

    /// <summary>Runs raw SQL against the backing store. Only called when <see cref="SupportsRawSql"/> is <see langword="true"/>.</summary>
    /// <param name="sql">The statement.</param>
    /// <returns>A task that completes when the statement has run.</returns>
    protected virtual ValueTask ExecuteRawAsync(string sql) => throw new NotSupportedException();

    /// <summary>The fully qualified <c>eval_cases</c> table reference this provider's raw SQL should use.</summary>
    protected virtual string QualifiedEvalCasesTable => throw new NotSupportedException();

    /// <summary>
    /// The fully qualified <c>eval_case_results</c> table reference this provider's raw SQL should use. The default
    /// is <see cref="QualifiedEvalCasesTable"/> with the table name replaced.
    /// </summary>
    protected virtual string QualifiedEvalCaseResultsTable
        => QualifiedEvalCasesTable.Replace("eval_cases", "eval_case_results", StringComparison.Ordinal);

    /// <summary>
    /// Formats an id for embedding in raw SQL. A provider that stores a
    /// <see cref="Guid"/> as text and compares case-sensitively (SQLite, in
    /// uppercase) must override the default (lowercase
    /// <see cref="Guid.ToString()"/>).
    /// </summary>
    /// <param name="id">The id.</param>
    /// <returns>The id as the provider spells it.</returns>
    protected virtual string FormatIdForRawSql(Guid id) => id.ToString();

    /// <summary>
    /// A row written before <c>expected_tool_calls</c> existed holds only the
    /// comma separated names of <c>expected_tools</c>; it reads back as calls
    /// without arguments.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact]
    public async Task A_row_written_before_expected_tool_calls_existed_reads_back_its_names()
    {
        if (!SupportsRawSql)
        {
            return;
        }

        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var saved = await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id)]);

        await ExecuteRawAsync(
            $"UPDATE {QualifiedEvalCasesTable} SET expected_tools = 'get_order_status, get_shipping_status', " +
            $"expected_tool_calls = NULL WHERE id = '{FormatIdForRawSql(saved[0].Id)}';");

        var legacy = (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem();

        ShouldHaveExpectedCalls(legacy, ("get_order_status", null), ("get_shipping_status", null));

        // Saving the case again writes the new column; the names survive in it.
        await Store.ReplaceCasesAsync(suite.Id, [legacy]);
        var rewritten = (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem();

        ShouldHaveExpectedCalls(rewritten, ("get_order_status", null), ("get_shipping_status", null));
    }

    [Fact]
    public async Task ReplaceCasesAsync_round_trips_the_follow_up_turns_in_order()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var input = TestData.EvalCase(suite.Id, "turn one") with { FollowUpTurns = FollowUpTurns() };

        var saved = await Store.ReplaceCasesAsync(suite.Id, [input, TestData.EvalCase(suite.Id, "single")]);
        var loaded = await Store.ListCasesAsync(suite.Id);

        ShouldHaveFollowUpTurns(saved[0].FollowUpTurns);
        loaded.Count.ShouldBe(2);
        ShouldHaveFollowUpTurns(loaded[0].FollowUpTurns);
        loaded[0].Query.ShouldBe("turn one");
        loaded[0].GetTurns().Select(static turn => turn.Query).ShouldBe(["turn one", "turn two", "turn three"]);

        loaded[1].FollowUpTurns.ShouldBeEmpty();
    }

    [Fact]
    public async Task AddCaseAsync_stores_the_follow_up_turns_of_a_draft()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var added = await Store.AddCaseAsync(
            suite.Id,
            TestData.EvalCaseDraft(query: "turn one") with { FollowUpTurns = FollowUpTurns() });

        ShouldHaveFollowUpTurns(added.Case.FollowUpTurns);
        ShouldHaveFollowUpTurns((await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem().FollowUpTurns);
    }

    [Fact]
    public async Task RecordCaseResultAsync_round_trips_the_turn_results()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id));
        var firstRunId = TraconId.NewId();

        await Store.RecordCaseResultAsync(new EvalCaseResult
        {
            EvalRunId = run.Id,
            CaseId = TraconId.NewId(),
            RunId = firstRunId,
            Passed = false,
            FailureReason = "turn 2: tool_call_args_match",
            TurnResults =
            [
                new EvalTurnResult
                {
                    Turn = 0,
                    RunId = firstRunId,
                    Passed = true,
                    Output = "answer \"one\" \u00fc",
                    Scores = TestData.State("""[{"name":"non_empty","passed":true}]"""),
                },
                new EvalTurnResult { Turn = 1, Passed = false, FailureReason = "no answer" },
            ],
        });

        var turns = (await Store.ListCaseResultsAsync("default", run.Id)).ShouldHaveSingleItem().TurnResults;

        turns.Count.ShouldBe(2);
        turns[0].Turn.ShouldBe(0);
        turns[0].RunId.ShouldBe(firstRunId);
        turns[0].Passed.ShouldBeTrue();
        turns[0].Output.ShouldBe("answer \"one\" \u00fc");
        turns[0].Scores[0].GetProperty("name").GetString().ShouldBe("non_empty");
        turns[0].FailureReason.ShouldBeNull();
        turns[1].Turn.ShouldBe(1);
        turns[1].RunId.ShouldBeNull();
        turns[1].Passed.ShouldBeFalse();
        turns[1].Output.ShouldBeNull();
        turns[1].Scores.GetArrayLength().ShouldBe(0);
        turns[1].FailureReason.ShouldBe("no answer");
    }

    [Fact]
    public async Task RecordCaseResultAsync_reads_back_no_turn_result_for_a_single_turn_result()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id));

        await Store.RecordCaseResultAsync(new EvalCaseResult { EvalRunId = run.Id, CaseId = TraconId.NewId(), Passed = true });

        (await Store.ListCaseResultsAsync("default", run.Id)).ShouldHaveSingleItem().TurnResults.ShouldBeEmpty();
    }

    /// <summary>
    /// A single-turn case and its result leave the multi-turn columns empty, so their rows look like the rows written
    /// before those columns existed.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact]
    public async Task A_single_turn_case_and_result_leave_the_turn_columns_empty()
    {
        if (!SupportsRawSql)
        {
            return;
        }

        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var saved = await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id)]);
        var added = await Store.AddCaseAsync(suite.Id, TestData.EvalCaseDraft(query: "added"));
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id));
        var resultId = TraconId.NewId();

        await Store.RecordCaseResultAsync(new EvalCaseResult { Id = resultId, EvalRunId = run.Id, CaseId = saved[0].Id, Passed = false });

        // Each update matches only a row whose column is NULL.
        foreach (var id in new[] { saved[0].Id, added.Case.Id })
        {
            await ExecuteRawAsync(
                $"UPDATE {QualifiedEvalCasesTable} SET query = 'column is empty' " +
                $"WHERE id = '{FormatIdForRawSql(id)}' AND follow_up_turns IS NULL;");
        }

        await ExecuteRawAsync(
            $"UPDATE {QualifiedEvalCaseResultsTable} SET failure_reason = 'column is empty' " +
            $"WHERE id = '{FormatIdForRawSql(resultId)}' AND turn_results IS NULL;");

        (await Store.ListCasesAsync(suite.Id)).Select(static evalCase => evalCase.Query).ShouldBe(["column is empty", "column is empty"]);
        (await Store.ListCaseResultsAsync("default", run.Id)).ShouldHaveSingleItem().FailureReason.ShouldBe("column is empty");
    }

    /// <summary>
    /// Follow-up turns that cannot be read never become a single-turn case: they read as a follow-up turn with no
    /// query, which the eval refuses to run.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact]
    public async Task Unreadable_follow_up_turns_do_not_read_as_a_single_turn_case()
    {
        if (!SupportsRawSql)
        {
            return;
        }

        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var saved = await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id) with { FollowUpTurns = FollowUpTurns() }]);

        await ExecuteRawAsync(
            $"UPDATE {QualifiedEvalCasesTable} SET follow_up_turns = '\"not a list\"' WHERE id = '{FormatIdForRawSql(saved[0].Id)}';");

        var turns = (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem().FollowUpTurns;

        turns.ShouldHaveSingleItem().Query.ShouldBeEmpty();
    }

    private static IReadOnlyList<EvalCaseTurn> FollowUpTurns()
        =>
        [
            new EvalCaseTurn
            {
                Query = "turn two",
                ExpectedOutput = "expected two",
                ExpectedToolCalls =
                [
                    new EvalExpectedToolCall { Name = "update_address", Arguments = Arguments(("city", "\"Ankara\"")) },
                ],
            },
            new EvalCaseTurn { Query = "turn three" },
        ];

    private static void ShouldHaveFollowUpTurns(IReadOnlyList<EvalCaseTurn> turns)
    {
        turns.Select(static turn => turn.Query).ShouldBe(["turn two", "turn three"]);
        turns[0].ExpectedOutput.ShouldBe("expected two");

        var call = turns[0].ExpectedToolCalls.ShouldHaveSingleItem();

        call.Name.ShouldBe("update_address");
        call.Arguments.ShouldNotBeNull()["city"].GetString().ShouldBe("Ankara");
        turns[1].ExpectedOutput.ShouldBeNull();
        turns[1].ExpectedToolCalls.ShouldBeEmpty();
    }

    private static Dictionary<string, System.Text.Json.JsonElement> Arguments(params (string Name, string Json)[] values)
        => values.ToDictionary(
            static value => value.Name,
            static value => System.Text.Json.JsonDocument.Parse(value.Json).RootElement.Clone(),
            StringComparer.Ordinal);

    /// <summary>Asserts the calls of <paramref name="evalCase"/>: the name and the arguments as compact JSON, or <see langword="null"/>.</summary>
    private static void ShouldHaveExpectedCalls(EvalCase evalCase, params (string Name, string? ArgumentsJson)[] expected)
    {
        evalCase.ExpectedToolCalls.Count.ShouldBe(expected.Length);

        for (var index = 0; index < expected.Length; index++)
        {
            var call = evalCase.ExpectedToolCalls[index];

            call.Name.ShouldBe(expected[index].Name);

            if (expected[index].ArgumentsJson is null)
            {
                call.Arguments.ShouldBeNull();
                continue;
            }

            using var wanted = System.Text.Json.JsonDocument.Parse(expected[index].ArgumentsJson!);
            var carried = call.Arguments.ShouldNotBeNull();

            carried.Count.ShouldBe(wanted.RootElement.EnumerateObject().Count());

            foreach (var property in wanted.RootElement.EnumerateObject())
            {
                carried[property.Name].GetRawText().ShouldBe(property.Value.GetRawText());
            }
        }
    }

    [Fact]
    public async Task ReplaceCasesAsync_stores_parameter_values_for_a_parameterized_agent()
    {
        // A parameterized agent cannot be evaluated without a value for each
        // placeholder its instructions reference; the case must round-trip
        // the exact map it was given.
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var input = TestData.EvalCase(suite.Id) with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["customer"] = "Acme",
                ["tone"] = "formal",
            },
        };

        await Store.ReplaceCasesAsync(suite.Id, [input]);
        var loaded = (await Store.ListCasesAsync(suite.Id))[0];

        loaded.Parameters.ShouldNotBeNull();
        loaded.Parameters!.Count.ShouldBe(2);
        loaded.Parameters["customer"].ShouldBe("Acme");
        loaded.Parameters["tone"].ShouldBe("formal");
    }

    [Fact]
    public async Task ReplaceCasesAsync_leaves_parameters_null_for_a_case_that_declares_none()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id)]);
        var loaded = (await Store.ListCasesAsync(suite.Id))[0];

        loaded.Parameters.ShouldBeNull();
    }

    [Fact]
    public async Task ReplaceCasesAsync_keeps_an_identifier_it_was_given()
    {
        // A case holds its identifier for life: the run-to-run diff behind
        // EvalRunDiffBuilder is matched on it, so a replace that reassigned
        // identifiers would read an unchanged case as one removed and another
        // added, and a real regression in the same window would be classed
        // "Removed" — which the --max-regressions gate deliberately ignores.
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var saved = await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id, "first")]);
        var original = saved[0].Id;

        original.ShouldNotBe(Guid.Empty);

        var replaced = await Store.ReplaceCasesAsync(
            suite.Id,
            [saved[0] with { Query = "first, revised" }, TestData.EvalCase(suite.Id, "second")]);

        replaced[0].Id.ShouldBe(original);
        replaced[0].Query.ShouldBe("first, revised");
        replaced[1].Id.ShouldNotBe(original);

        var loaded = await Store.ListCasesAsync(suite.Id);
        loaded[0].Id.ShouldBe(original);
    }

    [Fact]
    public async Task ReplaceCasesAsync_keeps_the_promotion_fields_it_was_given()
    {
        // A replace rewrites every row of the suite. Writing the case back
        // without its origin silently un-promoted it, and with the origin gone
        // the store's own duplicate guard stopped recognising the run — the
        // same run could be promoted a second time.
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var promoted = await Store.AddCaseAsync(
            suite.Id,
            new EvalCaseDraft
            {
                Query = "promoted",
                SourceRunId = Guid.NewGuid(),
                SourceKind = EvalCaseSource.FailedRun,
            });

        await Store.ReplaceCasesAsync(suite.Id, [promoted.Case]);
        var loaded = (await Store.ListCasesAsync(suite.Id))[0];

        loaded.SourceRunId.ShouldBe(promoted.Case.SourceRunId);
        loaded.SourceKind.ShouldBe(EvalCaseSource.FailedRun);
        loaded.PromotedAt.ShouldNotBeNull();

        // The guard still sees it, so the run is not promotable twice.
        var again = await Store.AddCaseAsync(
            suite.Id,
            new EvalCaseDraft
            {
                Query = "promoted",
                SourceRunId = promoted.Case.SourceRunId,
                SourceKind = EvalCaseSource.FailedRun,
            });

        again.Created.ShouldBeFalse();
        again.Case.Id.ShouldBe(loaded.Id);
    }

    [Fact]
    public async Task AddCaseAsync_assigns_seq_atomically()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var first = await Store.AddCaseAsync(suite.Id, TestData.EvalCaseDraft(TraconId.NewId(), "first"));
        var second = await Store.AddCaseAsync(suite.Id, TestData.EvalCaseDraft(TraconId.NewId(), "second"));

        first.Created.ShouldBeTrue();
        second.Created.ShouldBeTrue();
        first.Case.Seq.ShouldBe(0);
        second.Case.Seq.ShouldBe(1);
    }

    [Fact]
    public async Task AddCaseAsync_stores_source_fields_and_expected_fields()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var runId = TraconId.NewId();

        var added = await Store.AddCaseAsync(
            suite.Id,
            new EvalCaseDraft
            {
                Query = "question",
                ExpectedOutput = "expected",
                ExpectedToolCalls =
                [
                    new EvalExpectedToolCall { Name = "get_order_status", Arguments = Arguments(("orderId", "\"ORD-1\"")) },
                    new EvalExpectedToolCall { Name = "get_shipping_status" },
                ],
                Context = "context",
                SourceRunId = runId,
                SourceKind = EvalCaseSource.ReferenceRun,
            });

        added.Created.ShouldBeTrue();
        added.Case.Query.ShouldBe("question");
        added.Case.ExpectedOutput.ShouldBe("expected");
        ShouldHaveExpectedCalls(added.Case, ("get_order_status", "{\"orderId\":\"ORD-1\"}"), ("get_shipping_status", null));
        added.Case.Context.ShouldBe("context");
        added.Case.SourceRunId.ShouldBe(runId);
        added.Case.SourceKind.ShouldBe(EvalCaseSource.ReferenceRun);
        added.Case.PromotedAt.ShouldNotBeNull();

        // The row read back, not only the row the insert returned.
        var stored = (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem();
        ShouldHaveExpectedCalls(stored, ("get_order_status", "{\"orderId\":\"ORD-1\"}"), ("get_shipping_status", null));
    }

    /// <summary>
    /// A promoted case carries the parameter values its source run recorded, and
    /// they survive the read back.
    /// </summary>
    /// <returns>The test task.</returns>
    /// <remarks>
    /// Without them a promoted case of a parameterized agent fails on a missing
    /// value, or runs on a default the production run never used.
    /// </remarks>
    [Fact]
    public async Task AddCaseAsync_stores_the_parameter_values_of_a_promoted_run()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());

        var added = await Store.AddCaseAsync(
            suite.Id,
            new EvalCaseDraft
            {
                Query = "question",
                SourceRunId = TraconId.NewId(),
                SourceKind = EvalCaseSource.ReferenceRun,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Acme" },
            });

        added.Case.Parameters.ShouldNotBeNull();
        added.Case.Parameters["customer"].ShouldBe("Acme");

        var stored = (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem();

        stored.Parameters.ShouldNotBeNull();
        stored.Parameters.Count.ShouldBe(1);
        stored.Parameters["customer"].ShouldBe("Acme");
    }

    [Fact]
    public async Task AddCaseAsync_returns_the_existing_case_the_second_time_for_the_same_source_run_id()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var runId = TraconId.NewId();

        var first = await Store.AddCaseAsync(suite.Id, TestData.EvalCaseDraft(runId));
        var second = await Store.AddCaseAsync(suite.Id, TestData.EvalCaseDraft(runId, "different-question"));

        first.Created.ShouldBeTrue();
        second.Created.ShouldBeFalse();
        second.Case.Id.ShouldBe(first.Case.Id);
        second.Case.Query.ShouldBe(first.Case.Query);

        (await Store.ListCasesAsync(suite.Id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AddCaseAsync_does_not_separate_sourceless_cases_from_hand_written_ones()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        await Store.ReplaceCasesAsync(suite.Id, [TestData.EvalCase(suite.Id, "manual")]);

        var added = await Store.AddCaseAsync(suite.Id, TestData.EvalCaseDraft(TraconId.NewId(), "promoted"));

        added.Case.Seq.ShouldBe(1);

        var cases = await Store.ListCasesAsync(suite.Id);
        cases.Count.ShouldBe(2);
        cases[0].SourceRunId.ShouldBeNull();
        cases[1].SourceRunId.ShouldNotBeNull();
    }

    [Fact]
    public async Task AddCaseAsync_concurrent_promotions_produce_distinct_seq()
    {
        // The promotions start on threads of their own, released together, into a suite of their own each round: calls
        // started one after the other on one thread never overlap, and a store that reads the highest sequence number and
        // then writes the next passes a single round by luck.
        const int Promotions = 8;
        const int Rounds = 20;

        for (var round = 0; round < Rounds; round++)
        {
            var suite = await Store.SaveSuiteAsync(TestData.EvalSuite(name: $"promotions-{round}"));

            var drafts = Enumerable.Range(0, Promotions).Select(static _ => TestData.EvalCaseDraft(TraconId.NewId())).ToArray();

            var results = SimultaneousCalls.Run(
                Promotions,
                index => Store.AddCaseAsync(suite.Id, drafts[index]).AsTask().GetAwaiter().GetResult());

            results.ShouldAllBe(static result => result.Created, $"round {round}");
            results.Select(static result => result.Case.Seq).Distinct().Count().ShouldBe(results.Length, $"round {round}: two promotions were given one sequence number");
        }
    }

    [Fact]
    public async Task Run_lifecycle_transitions_from_running_to_completed()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var jobId = Guid.NewGuid();
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id) with { JobId = jobId });

        run.Status.ShouldBe(EvalRunStatus.Pending);

        await Store.MarkRunRunningAsync(run.Id, agentVersion: 4, modelId: "gpt-test");
        var running = await Store.GetRunAsync("default", run.Id);
        running!.Status.ShouldBe(EvalRunStatus.Running);
        running.AgentVersion.ShouldBe(4);
        running.ModelId.ShouldBe("gpt-test");

        var closed = await Store.CompleteRunAsync(new EvalRunCompletion
        {
            EvalRunId = run.Id,
            Status = EvalRunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Total = 3,
            Passed = 2,
            Failed = 1,
            InputTokens = 100,
            OutputTokens = 50,
        });

        closed.ShouldBeTrue("the close of a running run writes it");

        var completed = await Store.GetRunAsync("default", run.Id);
        completed!.Status.ShouldBe(EvalRunStatus.Completed);
        completed.Passed.ShouldBe(2);
        completed.Failed.ShouldBe(1);
        completed.InputTokens.ShouldBe(100);
        completed.OutputTokens.ShouldBe(50);
        completed.CompletedAt.ShouldNotBeNull();

        var byJob = await Store.GetRunByJobIdAsync("default", jobId);
        byJob!.Id.ShouldBe(run.Id);
    }

    /// <summary>
    /// A closed run is final: a close of a Completed, Failed or Cancelled run writes nothing and returns
    /// <see langword="false"/>, whatever status it asks for. A Failed run that took a Completed close read as a passed
    /// eval although it had failed.
    /// </summary>
    /// <param name="closedAs">The status the run was closed with.</param>
    /// <param name="askedFor">The status the second close asks for.</param>
    /// <returns>The test task.</returns>
    [Theory]
    [InlineData(EvalRunStatus.Completed, EvalRunStatus.Completed)]
    [InlineData(EvalRunStatus.Completed, EvalRunStatus.Failed)]
    [InlineData(EvalRunStatus.Completed, EvalRunStatus.Cancelled)]
    [InlineData(EvalRunStatus.Failed, EvalRunStatus.Completed)]
    [InlineData(EvalRunStatus.Failed, EvalRunStatus.Failed)]
    [InlineData(EvalRunStatus.Failed, EvalRunStatus.Cancelled)]
    [InlineData(EvalRunStatus.Cancelled, EvalRunStatus.Completed)]
    [InlineData(EvalRunStatus.Cancelled, EvalRunStatus.Failed)]
    [InlineData(EvalRunStatus.Cancelled, EvalRunStatus.Cancelled)]
    public async Task CompleteRunAsync_leaves_a_closed_run_as_it_is(EvalRunStatus closedAs, EvalRunStatus askedFor)
    {
        var run = await OpenRunAsync();
        var closedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        (await Store.CompleteRunAsync(Completion(run.Id, closedAs, closedAt, passed: 1, failed: 2))).ShouldBeTrue();

        var refused = await Store.CompleteRunAsync(Completion(run.Id, askedFor, closedAt.AddHours(1), passed: 3, failed: 0));

        refused.ShouldBeFalse("a closed run is final");

        var stored = (await Store.GetRunAsync("default", run.Id)).ShouldNotBeNull();

        stored.Status.ShouldBe(closedAs);
        stored.Passed.ShouldBe(1);
        stored.Failed.ShouldBe(2);
        stored.Total.ShouldBe(3);
        stored.InputTokens.ShouldBe(10);
        stored.CompletedAt.ShouldBe(closedAt);
    }

    /// <summary>
    /// A closed run is not opened again: marking it running leaves its status, agent version and model as they are.
    /// </summary>
    /// <param name="closedAs">The status the run was closed with.</param>
    /// <returns>The test task.</returns>
    [Theory]
    [InlineData(EvalRunStatus.Completed)]
    [InlineData(EvalRunStatus.Failed)]
    [InlineData(EvalRunStatus.Cancelled)]
    public async Task MarkRunRunningAsync_leaves_a_closed_run_as_it_is(EvalRunStatus closedAs)
    {
        var run = await OpenRunAsync();

        await Store.MarkRunRunningAsync(run.Id, agentVersion: 1, modelId: "first-model");
        (await Store.CompleteRunAsync(Completion(run.Id, closedAs, DateTimeOffset.UtcNow, passed: 0, failed: 3))).ShouldBeTrue();

        await Store.MarkRunRunningAsync(run.Id, agentVersion: 2, modelId: "second-model");

        var stored = (await Store.GetRunAsync("default", run.Id)).ShouldNotBeNull();

        stored.Status.ShouldBe(closedAs);
        stored.AgentVersion.ShouldBe(1);
        stored.ModelId.ShouldBe("first-model");
    }

    /// <summary>
    /// Every open status can be closed: a Pending run (cancelled before a worker took its job) and a Running run (its
    /// cases ran). A store whose condition names too few open statuses refuses these closes.
    /// </summary>
    /// <param name="running">Whether the run is marked running before its close.</param>
    /// <returns>The test task.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteRunAsync_closes_a_pending_run_and_a_running_run(bool running)
    {
        var run = await OpenRunAsync();

        if (running)
        {
            await Store.MarkRunRunningAsync(run.Id, agentVersion: null, modelId: null);

            // A retried attempt marks a running run again; that is still an open run.
            await Store.MarkRunRunningAsync(run.Id, agentVersion: 5, modelId: "retried-model");
            (await Store.GetRunAsync("default", run.Id)).ShouldNotBeNull().AgentVersion.ShouldBe(5);
        }

        (await Store.CompleteRunAsync(Completion(run.Id, EvalRunStatus.Cancelled, DateTimeOffset.UtcNow, passed: 0, failed: 0))).ShouldBeTrue();
        (await Store.GetRunAsync("default", run.Id)).ShouldNotBeNull().Status.ShouldBe(EvalRunStatus.Cancelled);
    }

    /// <summary>A close of a run that does not exist writes nothing and returns <see langword="false"/>; it does not throw.</summary>
    /// <returns>The test task.</returns>
    [Fact]
    public async Task CompleteRunAsync_returns_false_for_an_unknown_run()
        => (await Store.CompleteRunAsync(Completion(TraconId.NewId(), EvalRunStatus.Completed, DateTimeOffset.UtcNow, passed: 1, failed: 0)))
            .ShouldBeFalse();

    /// <summary>
    /// Of closes that race on one open run, exactly one writes, and the run carries that close's values. The handler, the
    /// worker and the cancel endpoint can each close the same run at the same moment.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact]
    public async Task Concurrent_closes_write_once()
    {
        const int Closers = 8;
        const int Rounds = 10;

        for (var round = 0; round < Rounds; round++)
        {
            var run = await OpenRunAsync();
            var closedAt = DateTimeOffset.UtcNow;

            var results = SimultaneousCalls.Run(
                Closers,
                index => Store.CompleteRunAsync(
                        Completion(run.Id, (EvalRunStatus)(2 + (index % 3)), closedAt, passed: index, failed: 0))
                    .AsTask().GetAwaiter().GetResult());

            var winners = Enumerable.Range(0, Closers).Where(index => results[index]).ToArray();

            winners.Length.ShouldBe(1, $"round {round}: exactly one close writes");

            var winner = winners[0];
            var stored = (await Store.GetRunAsync("default", run.Id)).ShouldNotBeNull();

            stored.Passed.ShouldBe(winner, $"round {round}: the run carries the winner's counters");
            stored.Status.ShouldBe((EvalRunStatus)(2 + (winner % 3)), $"round {round}: the run carries the winner's status");
        }
    }

    private async ValueTask<EvalRun> OpenRunAsync()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite(name: $"closing-{TraconId.NewId():N}"));

        return await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id) with { JobId = TraconId.NewId(), Total = 3 });
    }

    private static EvalRunCompletion Completion(Guid runId, EvalRunStatus status, DateTimeOffset closedAt, int passed, int failed)
        => new()
        {
            EvalRunId = runId,
            Status = status,
            CompletedAt = closedAt,
            Total = 3,
            Passed = passed,
            Failed = failed,
            InputTokens = 10,
            OutputTokens = 5,
        };

    [Fact]
    public async Task QueryRunsAsync_filters_by_suite_and_puts_the_newest_first()
    {
        var suiteA = await Store.SaveSuiteAsync(TestData.EvalSuite(name: "team-a"));
        var suiteB = await Store.SaveSuiteAsync(TestData.EvalSuite(name: "team-b"));

        var first = await Store.CreateRunAsync(TestData.EvalRun("default", suiteA.Id) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5) });
        var second = await Store.CreateRunAsync(TestData.EvalRun("default", suiteA.Id) with { StartedAt = DateTimeOffset.UtcNow });
        await Store.CreateRunAsync(TestData.EvalRun("default", suiteB.Id));

        var runs = await Store.QueryRunsAsync(new EvalRunQuery { TenantId = "default", SuiteId = suiteA.Id });

        runs.Count.ShouldBe(2);
        runs[0].Id.ShouldBe(second.Id);
        runs[1].Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task Case_result_is_recorded_and_filtered_by_tenant()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id));
        var runId = Guid.NewGuid();

        await Store.RecordCaseResultAsync(new EvalCaseResult
        {
            EvalRunId = run.Id,
            CaseId = Guid.NewGuid(),
            RunId = runId,
            Passed = false,
            Output = "output",
            Scores = TestData.State("""[{"name":"nonEmpty","passed":false}]"""),
            FailureReason = "too short",
        });

        var results = await Store.ListCaseResultsAsync("default", run.Id);

        results.ShouldHaveSingleItem();
        results[0].Passed.ShouldBeFalse();
        results[0].Output.ShouldBe("output");
        results[0].RunId.ShouldBe(runId);
        results[0].FailureReason.ShouldBe("too short");

        (await Store.ListCaseResultsAsync("other-tenant", run.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Run_reads_do_not_leak_across_tenants()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite("tenant-a", "team"));
        var jobId = TraconId.NewId();
        var run = await Store.CreateRunAsync(TestData.EvalRun("tenant-a", suite.Id) with { JobId = jobId });

        await Store.RecordCaseResultAsync(new EvalCaseResult
        {
            Id = TraconId.NewId(),
            EvalRunId = run.Id,
            CaseId = TraconId.NewId(),
            Passed = true,
        });

        (await Store.GetRunAsync("tenant-b", run.Id)).ShouldBeNull();
        (await Store.GetRunAsync("tenant-a", run.Id)).ShouldNotBeNull();

        (await Store.GetRunByJobIdAsync("tenant-b", jobId)).ShouldBeNull();
        (await Store.GetRunByJobIdAsync("tenant-a", jobId)).ShouldNotBeNull();

        (await Store.ListCaseResultsAsync("tenant-b", run.Id)).ShouldBeEmpty();
        (await Store.ListCaseResultsAsync("tenant-a", run.Id)).ShouldHaveSingleItem();

        (await Store.QueryRunsAsync(new EvalRunQuery { TenantId = "tenant-b" })).ShouldBeEmpty();
        (await Store.QueryRunsAsync(new EvalRunQuery { TenantId = "tenant-a" })).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task DiffRunsAsync_separates_the_six_buckets()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var unchanged = TraconId.NewId();
        var regressed = TraconId.NewId();
        var repaired = TraconId.NewId();
        var stillFailing = TraconId.NewId();
        var removed = TraconId.NewId();
        var added = TraconId.NewId();

        var baseline = await CompletedRunAsync(
            suite.Id,
            (unchanged, true),
            (regressed, true),
            (repaired, false),
            (stillFailing, false),
            (removed, true));

        var candidate = await CompletedRunAsync(
            suite.Id,
            (unchanged, true),
            (regressed, false),
            (repaired, true),
            (stillFailing, false),
            (added, false));

        var diff = await Store.DiffRunsAsync(new EvalRunDiffQuery
        {
            TenantId = "default",
            BaselineRunId = baseline,
            CandidateRunId = candidate,
        });

        diff.ShouldNotBeNull();
        diff!.Baseline.Id.ShouldBe(baseline);
        diff.Candidate.Id.ShouldBe(candidate);
        diff.TotalCases.ShouldBe(6);
        diff.UnchangedCount.ShouldBe(1);
        diff.RegressedCount.ShouldBe(1);
        diff.FixedCount.ShouldBe(1);
        diff.StillFailingCount.ShouldBe(1);
        diff.RemovedCount.ShouldBe(1);
        diff.AddedCount.ShouldBe(1);

        diff.Cases.Single(entry => entry.CaseId == regressed).Kind.ShouldBe(EvalCaseDiffKind.Regressed);
        diff.Cases.Single(entry => entry.CaseId == added).Kind.ShouldBe(EvalCaseDiffKind.Added);
        diff.Cases.Single(entry => entry.CaseId == removed).Kind.ShouldBe(EvalCaseDiffKind.Removed);
    }

    [Fact]
    public async Task DiffRunsAsync_throws_when_the_baseline_details_were_removed_by_retention()
    {
        // 🚨 An empty diff would read as "nothing changed" and turn a CI gate
        // green over a regression. The run keeps its summary; only the per-case
        // rows are a retention target.
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var trimmed = await CompletedRunAsync(suite.Id, caseCount: 3);
        var candidate = await CompletedRunAsync(suite.Id, (TraconId.NewId(), true));

        var error = await Should.ThrowAsync<EvalRunDiffUnavailableException>(async () =>
            await Store.DiffRunsAsync(new EvalRunDiffQuery
            {
                TenantId = "default",
                BaselineRunId = trimmed,
                CandidateRunId = candidate,
            }));

        error.Reason.ShouldBe(EvalRunDiffUnavailableReason.DetailsRemoved);
    }

    [Fact]
    public async Task DiffRunsAsync_throws_when_the_candidate_details_were_removed_by_retention()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var baseline = await CompletedRunAsync(suite.Id, (TraconId.NewId(), true));
        var trimmed = await CompletedRunAsync(suite.Id, caseCount: 3);

        var error = await Should.ThrowAsync<EvalRunDiffUnavailableException>(async () =>
            await Store.DiffRunsAsync(new EvalRunDiffQuery
            {
                TenantId = "default",
                BaselineRunId = baseline,
                CandidateRunId = trimmed,
            }));

        error.Reason.ShouldBe(EvalRunDiffUnavailableReason.DetailsRemoved);
    }

    [Fact]
    public async Task DiffRunsAsync_throws_when_retention_removed_only_SOME_of_the_results()
    {
        // Retention deletes in batches and the sweep can stop between them, so
        // "partly trimmed" is a real state. Diffing the survivors would report
        // the deleted cases as Removed and quietly shrink the regression count.
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var kept = TraconId.NewId();
        var partial = await CompletedRunAsync(suite.Id, summarisedCases: 5, (kept, true));
        var candidate = await CompletedRunAsync(suite.Id, (kept, true));

        var error = await Should.ThrowAsync<EvalRunDiffUnavailableException>(async () =>
            await Store.DiffRunsAsync(new EvalRunDiffQuery
            {
                TenantId = "default",
                BaselineRunId = partial,
                CandidateRunId = candidate,
            }));

        error.Reason.ShouldBe(EvalRunDiffUnavailableReason.DetailsRemoved);
    }

    [Fact]
    public async Task DiffRunsAsync_counts_a_case_recorded_twice_once()
    {
        // IJobHandler is at-least-once, so the same eval run can record
        // a case a second time. Alignment must not double count it.
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var caseId = TraconId.NewId();
        var baseline = await CompletedRunAsync(suite.Id, (caseId, true));
        var candidate = await CompletedRunAsync(suite.Id, (caseId, true), (caseId, true));

        var diff = await Store.DiffRunsAsync(new EvalRunDiffQuery
        {
            TenantId = "default",
            BaselineRunId = baseline,
            CandidateRunId = candidate,
        });

        diff!.TotalCases.ShouldBe(1);
        diff.Cases.ShouldHaveSingleItem().Kind.ShouldBe(EvalCaseDiffKind.Unchanged);
    }

    [Fact]
    public async Task DiffRunsAsync_returns_null_for_another_tenants_run()
    {
        var mine = await Store.SaveSuiteAsync(TestData.EvalSuite("tenant-a", "team"));
        var theirs = await Store.SaveSuiteAsync(TestData.EvalSuite("tenant-b", "team"));
        var caseId = TraconId.NewId();

        var baseline = await CompletedRunAsync(mine.Id, "tenant-a", (caseId, true));
        var foreign = await CompletedRunAsync(theirs.Id, "tenant-b", (caseId, true));

        (await Store.DiffRunsAsync(new EvalRunDiffQuery
        {
            TenantId = "tenant-a",
            BaselineRunId = foreign,
            CandidateRunId = baseline,
        })).ShouldBeNull();

        (await Store.DiffRunsAsync(new EvalRunDiffQuery
        {
            TenantId = "tenant-a",
            BaselineRunId = baseline,
            CandidateRunId = foreign,
        })).ShouldBeNull();
    }

    [Fact]
    public async Task DiffRunsAsync_returns_null_for_an_unknown_run()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var known = await CompletedRunAsync(suite.Id, (TraconId.NewId(), true));

        (await Store.DiffRunsAsync(new EvalRunDiffQuery
        {
            TenantId = "default",
            BaselineRunId = TraconId.NewId(),
            CandidateRunId = known,
        })).ShouldBeNull();
    }

    [Fact]
    public async Task DiffRunsAsync_refuses_an_unfinished_run()
    {
        var suite = await Store.SaveSuiteAsync(TestData.EvalSuite());
        var completed = await CompletedRunAsync(suite.Id, (TraconId.NewId(), true));
        var pending = await Store.CreateRunAsync(TestData.EvalRun("default", suite.Id));

        var error = await Should.ThrowAsync<EvalRunDiffUnavailableException>(async () =>
            await Store.DiffRunsAsync(new EvalRunDiffQuery
            {
                TenantId = "default",
                BaselineRunId = pending.Id,
                CandidateRunId = completed,
            }));

        error.Reason.ShouldBe(EvalRunDiffUnavailableReason.RunNotCompleted);
    }

    [Fact]
    public async Task DiffRunsAsync_refuses_two_runs_of_different_suites()
    {
        var first = await Store.SaveSuiteAsync(TestData.EvalSuite("default", "suite-one"));
        var second = await Store.SaveSuiteAsync(TestData.EvalSuite("default", "suite-two"));
        var caseId = TraconId.NewId();

        var baseline = await CompletedRunAsync(first.Id, (caseId, true));
        var candidate = await CompletedRunAsync(second.Id, (caseId, true));

        var error = await Should.ThrowAsync<EvalRunDiffUnavailableException>(async () =>
            await Store.DiffRunsAsync(new EvalRunDiffQuery
            {
                TenantId = "default",
                BaselineRunId = baseline,
                CandidateRunId = candidate,
            }));

        error.Reason.ShouldBe(EvalRunDiffUnavailableReason.DifferentSuites);
    }

    private ValueTask<Guid> CompletedRunAsync(Guid suiteId, params (Guid CaseId, bool Passed)[] results)
        => CompletedRunAsync(suiteId, "default", results);

    /// <summary>A run whose summary counts more cases than the rows it kept.</summary>
    private async ValueTask<Guid> CompletedRunAsync(
        Guid suiteId,
        int summarisedCases,
        params (Guid CaseId, bool Passed)[] results)
    {
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suiteId));

        foreach (var (caseId, passed) in results)
        {
            await Store.RecordCaseResultAsync(new EvalCaseResult
            {
                Id = TraconId.NewId(),
                EvalRunId = run.Id,
                CaseId = caseId,
                Passed = passed,
            });
        }

        await CompleteAsync(run.Id, summarisedCases, summarisedCases, 0);
        return run.Id;
    }

    private async ValueTask<Guid> CompletedRunAsync(Guid suiteId, int caseCount)
    {
        // A run that measured cases but keeps none of their rows - what
        // retention leaves behind.
        var run = await Store.CreateRunAsync(TestData.EvalRun("default", suiteId));
        await CompleteAsync(run.Id, caseCount, caseCount, 0);
        return run.Id;
    }

    private async ValueTask<Guid> CompletedRunAsync(
        Guid suiteId,
        string tenantId,
        params (Guid CaseId, bool Passed)[] results)
    {
        var run = await Store.CreateRunAsync(TestData.EvalRun(tenantId, suiteId));

        foreach (var (caseId, passed) in results)
        {
            await Store.RecordCaseResultAsync(new EvalCaseResult
            {
                Id = TraconId.NewId(),
                EvalRunId = run.Id,
                CaseId = caseId,
                RunId = TraconId.NewId(),
                Passed = passed,
                FailureReason = passed ? null : "check failed",
            });
        }

        var distinct = results.Select(static result => result.CaseId).Distinct().Count();
        var passedCount = results.Where(static result => result.Passed).Select(static result => result.CaseId).Distinct().Count();
        await CompleteAsync(run.Id, distinct, passedCount, distinct - passedCount);

        return run.Id;
    }

    private ValueTask<bool> CompleteAsync(Guid runId, int total, int passed, int failed)
        => Store.CompleteRunAsync(new EvalRunCompletion
        {
            EvalRunId = runId,
            Status = EvalRunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Total = total,
            Passed = passed,
            Failed = failed,
        });
}
