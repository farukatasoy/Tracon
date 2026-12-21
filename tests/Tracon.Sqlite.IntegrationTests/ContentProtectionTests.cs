using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Tracon.Sqlite.IntegrationTests.Infrastructure;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.Sqlite.IntegrationTests;

/// <summary>
/// Proves at-rest content protection against a real SQLite database: the
/// stored bytes, not just the round trip through the store.
/// </summary>
/// <remarks>
/// Each test builds its own <see cref="SqlStoreContext"/> from an isolated,
/// migrated schema (<see cref="SqliteTestContext"/>) and swaps in a
/// content protector — <see cref="SqliteTestContext"/> itself always uses
/// the no-op default, so protection is layered on top here rather than
/// changed in the shared fixture every other contract test also relies on.
/// </remarks>
#pragma warning disable MAAI001 // AgentFileStore is "evaluation purposes only" — same rationale as the product code.
public sealed class ContentProtectionTests(SqliteFixture fixture)
{
    private static readonly string TestKey = ProtectingStoreContext.TestKey;

    [Fact]
    public async Task Session_state_is_encrypted_at_rest_when_protection_is_on()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.SessionState });
        var sessions = new SqlSessionStore(protectingContext, baseContext.TenantContext);

        await sessions.SaveAsync(TestData.Session("s1", TestData.State("""{"turn":"secret-value"}""")));

        var raw = await baseContext.ScalarAsync<string>($"SELECT state FROM {baseContext.TablePrefix}sessions WHERE id = 's1';");
        raw.ShouldNotBeNull();
        raw.ShouldContain("$apEnc");
        raw.ShouldNotContain("secret-value");

        var loaded = await sessions.GetAsync("s1");
        loaded.ShouldNotBeNull();
        loaded.State.GetProperty("turn").GetString().ShouldBe("secret-value");
    }

    /// <summary>
    /// A data subject export reads protected columns back as plaintext,
    /// the way every store read does. It wrote the stored envelope, so the
    /// subject received ciphertext exactly when protection was on.
    /// </summary>
    [Fact]
    public async Task Data_subject_export_returns_protected_columns_as_plaintext()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(
            baseContext,
            "k1",
            new HashSet<ProtectedColumn> { ProtectedColumn.SessionState, ProtectedColumn.RunInput, ProtectedColumn.RunInputParameters });
        var sessions = new SqlSessionStore(protectingContext, baseContext.TenantContext);
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runInputs = new SqlRunInputStore(protectingContext);
        var runId = Guid.NewGuid();

        await sessions.SaveAsync(TestData.Session("s1", TestData.State("""{"turn":"session-words"}""")));
        await runs.StartRunAsync(TestData.Run(runId));
        await runInputs.SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = baseContext.TenantContext.TenantId,
            Messages = [new ChatMessage(ChatRole.User, "input-words")],
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "parameter-words" },
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var export = await new SqlDataSubjectStore(protectingContext).ExportAsync(
            baseContext.TenantContext.TenantId,
            new DataSubjectScope { SessionIds = ["s1"], RunIds = [runId], ConversationIds = [] });

        export.Json.ShouldNotContain("$apEnc");
        export.Json.ShouldContain("session-words");
        export.Json.ShouldContain("input-words");
        export.Json.ShouldContain("parameter-words");
    }

    /// <summary>
    /// A workflow checkpoint carries the run's messages, like session state
    /// does. It was never protected; it is now a protected column, read back as
    /// plaintext with its <c>$type</c> discriminator still first.
    /// </summary>
    [Fact]
    public async Task Workflow_checkpoint_state_is_encrypted_at_rest_and_read_back_unchanged()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.WorkflowCheckpointState });
        var checkpoints = new SqlWorkflowCheckpointStore(protectingContext);
        const string State = """{"$type":0,"messages":["checkpoint-words"]}""";

        await checkpoints.CreateAsync(new WorkflowCheckpointRecord
        {
            Id = Guid.NewGuid(),
            TenantId = baseContext.TenantContext.TenantId,
            SessionId = "wf-1",
            CheckpointId = "cp-1",
            CreatedAt = DateTimeOffset.UtcNow,
            State = TestData.State(State),
        });

        var raw = await baseContext.ScalarAsync<string>($"SELECT state FROM {baseContext.TablePrefix}workflow_checkpoints WHERE checkpoint_id = 'cp-1';");
        raw.ShouldNotBeNull();
        raw.ShouldContain("$apEnc");
        raw.ShouldNotContain("checkpoint-words");

        var loaded = await checkpoints.ReadAsync(baseContext.TenantContext.TenantId, "wf-1", "cp-1");
        loaded.ShouldNotBeNull().GetRawText().ShouldBe(State);

        var export = await new SqlDataSubjectStore(protectingContext).ExportAsync(
            baseContext.TenantContext.TenantId,
            new DataSubjectScope { SessionIds = ["wf-1"], RunIds = [], ConversationIds = [] });

        export.Json.ShouldNotContain("$apEnc");
        export.Json.ShouldContain("checkpoint-words");
    }

    /// <summary>
    /// A retention archive hands rows to the consumer's <c>IArchiveSink</c>, and
    /// "your own code never sees ciphertext". The archive wrote the stored envelope,
    /// which only Tracon's internal protector can open; it now reads a protected column
    /// back as plaintext, as the data subject export does.
    /// </summary>
    [Fact]
    public async Task A_retention_archive_hands_protected_columns_to_the_sink_as_plaintext()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(
            baseContext,
            "k1",
            new HashSet<ProtectedColumn> { ProtectedColumn.SessionState, ProtectedColumn.RunInput, ProtectedColumn.RunInputParameters });
        var sessions = new SqlSessionStore(protectingContext, baseContext.TenantContext);
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runInputs = new SqlRunInputStore(protectingContext);
        var retention = new SqlRetentionStore(protectingContext);
        var runId = Guid.NewGuid();
        var tenant = baseContext.TenantContext.TenantId;
        var cutoff = DateTimeOffset.UtcNow.AddYears(1);

        await sessions.SaveAsync(TestData.Session("s1", TestData.State("""{"turn":"archived-session-words"}""")));
        await runs.StartRunAsync(TestData.Run(runId));
        await runInputs.SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = tenant,
            Messages = [new ChatMessage(ChatRole.User, "archived-input-words")],
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "archived-parameter-words" },
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var archived = new List<string>();

        foreach (var target in new[] { RetentionTargets.Sessions, RetentionTargets.RunInputs })
        {
            await retention.ArchiveBatchAsync(
                target,
                tenant,
                cutoff,
                batchSize: 10,
                (rows, _) =>
                {
                    archived.AddRange(rows.Select(static row => row.Json));

                    return ValueTask.CompletedTask;
                });
        }

        var all = string.Join("\n", archived);

        all.ShouldNotContain("$apEnc");
        all.ShouldContain("archived-session-words");
        all.ShouldContain("archived-input-words");
        all.ShouldContain("archived-parameter-words");
    }

    [Fact]
    public async Task Session_state_stays_plaintext_when_protection_is_off()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var sessions = new SqlSessionStore(baseContext.StoreContext, baseContext.TenantContext);

        await sessions.SaveAsync(TestData.Session("s1", TestData.State("""{"turn":"visible-value"}""")));

        var raw = await baseContext.ScalarAsync<string>($"SELECT state FROM {baseContext.TablePrefix}sessions WHERE id = 's1';");
        raw.ShouldNotBeNull();
        raw.ShouldContain("visible-value");
        raw.ShouldNotContain("$apEnc");
    }

    [Fact]
    public async Task A_row_written_before_protection_was_turned_on_stays_readable_after()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var unprotectedSessions = new SqlSessionStore(baseContext.StoreContext, baseContext.TenantContext);
        await unprotectedSessions.SaveAsync(TestData.Session("legacy", TestData.State("""{"turn":"old-value"}""")));

        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.SessionState });
        var protectedSessions = new SqlSessionStore(protectingContext, baseContext.TenantContext);

        var loaded = await protectedSessions.GetAsync("legacy");

        loaded.ShouldNotBeNull();
        loaded.State.GetProperty("turn").GetString().ShouldBe("old-value");
    }

    [Fact]
    public async Task A_column_left_out_of_the_protected_set_stays_plaintext_while_another_column_is_encrypted()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);

        // Protection is ON overall, but Columns only names SessionState -
        // RunInput must be written as plaintext even though the same
        // protector instance is active.
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.SessionState });

        var sessions = new SqlSessionStore(protectingContext, baseContext.TenantContext);
        var runInputs = new SqlRunInputStore(protectingContext);
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);

        await sessions.SaveAsync(TestData.Session("s1", TestData.State("""{"turn":"session-secret"}""")));

        var runId = Guid.NewGuid();
        await runs.StartRunAsync(TestData.Run(runId));
        await runInputs.SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = baseContext.TenantContext.TenantId,
            Messages = [new ChatMessage(ChatRole.User, "run-input-not-secret")],
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var rawSession = await baseContext.ScalarAsync<string>($"SELECT state FROM {baseContext.TablePrefix}sessions WHERE id = 's1';");
        var rawRunInput = await baseContext.ScalarAsync<string>($"SELECT messages FROM {baseContext.TablePrefix}run_inputs WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");

        rawSession.ShouldNotBeNull();
        rawSession.ShouldContain("$apEnc");

        rawRunInput.ShouldNotBeNull();
        rawRunInput.ShouldContain("run-input-not-secret");
        rawRunInput.ShouldNotContain("$apEnc");
    }

    [Fact]
    public async Task Run_input_messages_are_encrypted_at_rest()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.RunInput });
        var runInputs = new SqlRunInputStore(protectingContext);
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runId = Guid.NewGuid();

        await runs.StartRunAsync(TestData.Run(runId));
        await runInputs.SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = baseContext.TenantContext.TenantId,
            Messages = [new ChatMessage(ChatRole.User, "credit card 4111 1111 1111 1111")],
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var raw = await baseContext.ScalarAsync<string>($"SELECT messages FROM {baseContext.TablePrefix}run_inputs WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");
        raw.ShouldNotBeNull();
        raw.ShouldContain("$apEnc");
        // Each marker holds a space. The ciphertext is base64 and Shouldly compares
        // case-insensitively, so a marker inside the base64 alphabet ("Ada") can
        // match the random ciphertext by chance; a space cannot.
        raw.ShouldNotContain("4111 1111");

        var loaded = await runInputs.GetAsync(baseContext.TenantContext.TenantId, runId);
        loaded.ShouldNotBeNull();
        loaded.Messages.ShouldHaveSingleItem().Text.ShouldBe("credit card 4111 1111 1111 1111");
    }

    [Fact]
    public async Task Run_input_parameters_are_encrypted_at_rest()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);

        // Only the parameters column is in scope: the messages beside it stay
        // plain, which proves the column is chosen on its own.
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.RunInputParameters });
        var runInputs = new SqlRunInputStore(protectingContext);
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runId = Guid.NewGuid();

        await runs.StartRunAsync(TestData.Run(runId));
        await runInputs.SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = baseContext.TenantContext.TenantId,
            Messages = [new ChatMessage(ChatRole.User, "hello")],
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Ada Lovelace 4111 1111" },
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var rawParameters = await baseContext.ScalarAsync<string>($"SELECT parameters FROM {baseContext.TablePrefix}run_inputs WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");
        rawParameters.ShouldNotBeNull();
        rawParameters.ShouldContain("$apEnc");
        // Each marker holds a space. The ciphertext is base64 and Shouldly compares
        // case-insensitively, so a marker inside the base64 alphabet ("Ada") can
        // match the random ciphertext by chance; a space cannot.
        rawParameters.ShouldNotContain("Ada Lovelace");
        rawParameters.ShouldNotContain("4111 1111");

        var rawMessages = await baseContext.ScalarAsync<string>($"SELECT messages FROM {baseContext.TablePrefix}run_inputs WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");
        rawMessages.ShouldNotBeNull();
        rawMessages.ShouldContain("hello");
        rawMessages.ShouldNotContain("$apEnc");

        var loaded = await runInputs.GetAsync(baseContext.TenantContext.TenantId, runId);
        loaded.ShouldNotBeNull();
        loaded.Parameters.ShouldNotBeNull();
        loaded.Parameters["customer"].ShouldBe("Ada Lovelace 4111 1111");
    }

    [Fact]
    public async Task Run_injection_text_is_encrypted_at_rest()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.RunInjectionText });
        var injections = new SqlRunInjectionStore(protectingContext);
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runId = Guid.NewGuid();
        var injectionId = Guid.NewGuid();

        await runs.StartRunAsync(TestData.Run(runId));
        (await injections.EnqueueAsync(new RunInjection
        {
            Id = injectionId,
            RunId = runId,
            TenantId = baseContext.TenantContext.TenantId,
            Text = "Secret Steering Directive 42",
            CreatedAt = DateTimeOffset.UtcNow,
        })).ShouldBeTrue();

        var rawText = await baseContext.ScalarAsync<string>($"SELECT text FROM {baseContext.TablePrefix}run_injections WHERE id = '{injectionId.ToString().ToUpperInvariant()}';");
        rawText.ShouldNotBeNull();
        rawText.ShouldContain("$apEnc");
        rawText.ShouldNotContain("Secret Steering Directive");

        var loaded = await injections.ListAsync(baseContext.TenantContext.TenantId, runId);
        loaded.ShouldHaveSingleItem().Text.ShouldBe("Secret Steering Directive 42");
    }

    [Fact]
    public async Task Run_event_text_and_payload_are_encrypted_at_rest()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.RunEventText, ProtectedColumn.RunEventPayload });
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runId = Guid.NewGuid();

        await runs.StartRunAsync(TestData.Run(runId));
        await runs.AppendEventAsync(new RunEvent
        {
            RunId = runId,
            Sequence = 0,
            Type = RunEventType.MessageDelta,
            Text = "delta with secret-token",
            Payload = "{\"raw\":\"secret-payload\"}",
            Timestamp = DateTimeOffset.UtcNow,
        });

        var rawText = await baseContext.ScalarAsync<string>($"SELECT text FROM {baseContext.TablePrefix}run_events WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");
        var rawPayload = await baseContext.ScalarAsync<string>($"SELECT payload FROM {baseContext.TablePrefix}run_events WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");

        rawText.ShouldNotBeNull();
        rawText.ShouldContain("$apEnc");
        rawText.ShouldNotContain("secret-token");

        rawPayload.ShouldNotBeNull();
        rawPayload.ShouldContain("$apEnc");
        rawPayload.ShouldNotContain("secret-payload");

        var events = new List<RunEvent>();
        await foreach (var runEvent in runs.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        var loaded = events.ShouldHaveSingleItem();
        loaded.Text.ShouldBe("delta with secret-token");
        loaded.Payload.ShouldBe("{\"raw\":\"secret-payload\"}");
    }

    /// <summary>
    /// A group of events is protected the way a single event is: the text and the payload of every event in it are
    /// encrypted before they reach the one JSON document the group travels in, and read back as plaintext.
    /// </summary>
    [Fact]
    public async Task Run_event_text_and_payload_are_encrypted_at_rest_when_written_as_a_group()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.RunEventText, ProtectedColumn.RunEventPayload });
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runId = Guid.NewGuid();

        await runs.StartRunAsync(TestData.Run(runId));
        await runs.AppendEventsAsync(
        [
            new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.MessageDelta, Text = "first with secret-token", Timestamp = DateTimeOffset.UtcNow },
            new RunEvent { RunId = runId, Sequence = 1, Type = RunEventType.MessageDelta, Text = "second with secret-token", Payload = "{\"raw\":\"secret-payload\"}", Timestamp = DateTimeOffset.UtcNow },
        ]);

        var rawTexts = await baseContext.ScalarAsync<long>($"SELECT COUNT(*) FROM {baseContext.TablePrefix}run_events WHERE run_id = '{runId.ToString().ToUpperInvariant()}' AND text LIKE '%$apEnc%' AND text NOT LIKE '%secret-token%';");
        var rawPayloads = await baseContext.ScalarAsync<long>($"SELECT COUNT(*) FROM {baseContext.TablePrefix}run_events WHERE run_id = '{runId.ToString().ToUpperInvariant()}' AND payload LIKE '%$apEnc%' AND payload NOT LIKE '%secret-payload%';");

        rawTexts.ShouldBe(2, "both texts are stored as envelopes that do not hold the plaintext");
        rawPayloads.ShouldBe(1, "the payload that was written is stored as an envelope that does not hold the plaintext");

        var events = await runs.ReadEventsAsync(runId).ToListAsync();
        events.Select(static e => e.Text).ShouldBe(["first with secret-token", "second with secret-token"], StringComparer.Ordinal);
        events[1].Payload.ShouldBe("{\"raw\":\"secret-payload\"}");
    }

    [Fact]
    public async Task Tool_arguments_and_result_are_encrypted_at_rest()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.ToolArguments, ProtectedColumn.ToolResult });
        var runs = new SqlRunStore(protectingContext, baseContext.TenantContext);
        var runId = Guid.NewGuid();

        await runs.StartRunAsync(TestData.Run(runId));
        await runs.RecordToolInvocationAsync(new ToolInvocationRecord
        {
            Id = Guid.NewGuid(),
            RunId = runId,
            ToolName = "lookup_customer",
            Arguments = "{\"ssn\":\"111-22-3333\"}",
            Result = "{\"name\":\"secret-customer-name\"}",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var rawArguments = await baseContext.ScalarAsync<string>($"SELECT arguments FROM {baseContext.TablePrefix}tool_invocations WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");
        var rawResult = await baseContext.ScalarAsync<string>($"SELECT result FROM {baseContext.TablePrefix}tool_invocations WHERE run_id = '{runId.ToString().ToUpperInvariant()}';");

        rawArguments.ShouldNotBeNull();
        rawArguments.ShouldContain("$apEnc");
        rawArguments.ShouldNotContain("111-22-3333");

        rawResult.ShouldNotBeNull();
        rawResult.ShouldContain("$apEnc");
        rawResult.ShouldNotContain("secret-customer-name");

        var stored = (await runs.ListToolInvocationsAsync(runId)).ShouldHaveSingleItem();
        stored.Arguments.ShouldBe("{\"ssn\":\"111-22-3333\"}");
        stored.Result.ShouldBe("{\"name\":\"secret-customer-name\"}");
    }

    [Fact]
    public async Task The_size_of_a_protected_agent_file_is_the_UTF8_bytes_of_its_text_not_of_the_ciphertext()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.AgentFileContent });
        var agentFiles = new SqlAgentFileStore(protectingContext, baseContext.TenantContext);
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = "cp-test-agent" });

        try
        {
            await agentFiles.WriteAsync("/notes/plan.md", "A\u011Fa\u00E7 \U0001F642");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }

        var raw = await baseContext.ScalarAsync<string>(
            $"SELECT content FROM {baseContext.TablePrefix}agent_files WHERE agent_name = 'cp-test-agent' AND path = '/notes/plan.md';");
        raw.ShouldNotBeNull().ShouldContain("$apEnc");

        // 1 + 2 + 1 + 2 + 1 + 4 bytes of text (two two-byte letters and a four-byte emoji): the envelope is many times longer.
        (await agentFiles.MeasureAsync(baseContext.TenantContext.TenantId, "notes", CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(1, 11));
    }

    [Fact]
    public async Task Agent_file_content_is_encrypted_at_rest_and_search_still_finds_matches()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.AgentFileContent });
        var agentFiles = new SqlAgentFileStore(protectingContext, baseContext.TenantContext);

        TraconRunContext.SetCurrent(new AgentRunScope
        {
            RunId = Guid.NewGuid(),
            RootRunId = Guid.NewGuid(),
            AgentName = "cp-test-agent",
        });

        try
        {
            await agentFiles.WriteAsync("/notes.md", "line one\nsecret-marker line\nline three");

            var raw = await baseContext.ScalarAsync<string>(
                $"SELECT content FROM {baseContext.TablePrefix}agent_files WHERE agent_name = 'cp-test-agent' AND path = '/notes.md';");
            raw.ShouldNotBeNull();
            raw.ShouldContain("$apEnc");
            raw.ShouldNotContain("secret-marker");

            var results = await agentFiles.SearchAsync("/", "secret-marker");
            results.ShouldHaveSingleItem().FileName.ShouldBe("/notes.md");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    [Fact]
    public async Task The_size_of_an_agent_file_is_the_size_of_the_text_a_read_gives_back_even_with_a_NUL_in_it()
    {
        // A text column keeps a NUL as U+FFFD (3 bytes in UTF-8); protected content keeps the NUL itself (1 byte).
        // Either way the size matches what a read returns, so a later sizing of the same row finds the same number.
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var tenant = baseContext.TenantContext.TenantId;
        var plain = new SqlAgentFileStore(baseContext.StoreContext, baseContext.TenantContext);
        var protectedStore = new SqlAgentFileStore(
            BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.AgentFileContent }),
            baseContext.TenantContext);
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = "drafter" });

        try
        {
            await plain.WriteAsync("/plain/a.md", "a\0b");
            await protectedStore.WriteAsync("/protected/a.md", "a\0b");

            (await plain.ReadAsync("/plain/a.md")).ShouldBe("a\uFFFDb");
            (await protectedStore.ReadAsync("/protected/a.md")).ShouldBe("a\0b");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }

        (await plain.MeasureAsync(tenant, "plain", CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(1, 1 + 3 + 1));
        (await protectedStore.MeasureAsync(tenant, "protected", CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(1, 3));

        // The sizing of a row that has none reads the same text back and finds the same numbers.
        await baseContext.ExecuteAsync($"UPDATE {baseContext.TablePrefix}agent_files SET content_bytes = NULL;");
        (await plain.MeasureAsync(tenant, "plain", CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(1, 5));
        (await protectedStore.MeasureAsync(tenant, "protected", CancellationToken.None)).ShouldBe(new AgentFileTreeUsage(1, 3));
    }

    [Fact]
    public async Task A_protected_file_with_no_size_and_no_key_fails_a_measure_and_a_write_but_not_a_count_or_a_delete()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var tenant = baseContext.TenantContext.TenantId;
        var root = SessionWorkspacePaths.SessionRoot(tenant, "s1");
        var writer = new SqlAgentFileStore(
            BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.AgentFileContent }),
            baseContext.TenantContext);
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = "drafter" });

        try
        {
            await writer.WriteAsync(root + "/drafter/notes.md", "kept secret");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }

        // A row written before the size column existed, read by a process that has no key.
        await baseContext.ExecuteAsync($"UPDATE {baseContext.TablePrefix}agent_files SET content_bytes = NULL;");
        var keyless = new SqlAgentFileStore(ProtectingStoreContext.Keyless(baseContext), baseContext.TenantContext);

        await Should.ThrowAsync<TraconException>(async () => await keyless.MeasureAsync(tenant, root, CancellationToken.None));

        var options = new StaticWorkspaceOptions(new TraconWorkspaceOptions { MaxFileBytes = 1000, MaxSessionBytes = 100_000, MaxTenantBytes = 1_000_000 });
        var workspace = new SessionWorkspaceFileStore(keyless, keyless, tenant, "drafter", options);
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = "drafter", TenantId = tenant, SessionId = "s1" });

        try
        {
            await Should.ThrowAsync<TraconException>(async () => await workspace.WriteAsync("other.md", "more"));
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }

        // The preview and the erasure of the session still work: neither reads the content.
        (await keyless.CountAsync(tenant, root, CancellationToken.None)).ShouldBe(1);
        (await keyless.DeleteAsync(tenant, root, CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task Attachment_content_is_encrypted_at_rest_and_the_hash_still_matches_plaintext()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var protectingContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.AttachmentContent });
        var attachments = new SqlAttachmentStore(protectingContext);
        var plaintext = "attachment body with secret-content"u8.ToArray();

        var descriptor = await attachments.SaveAsync(new AttachmentContent
        {
            TenantId = baseContext.TenantContext.TenantId,
            FileName = "note.txt",
            MediaType = "text/plain",
            Data = plaintext,
        });

        var expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(plaintext));
        descriptor.Sha256.ShouldBe(expectedHash);

        var rawBytes = await baseContext.ScalarAsync<byte[]>(
            $"SELECT content FROM {baseContext.TablePrefix}attachments WHERE id = '{descriptor.Id.ToString().ToUpperInvariant()}';");
        rawBytes.ShouldNotBeNull();
        System.Text.Encoding.UTF8.GetString(rawBytes).ShouldNotContain("secret-content");

        await using var stream = await attachments.OpenReadAsync(baseContext.TenantContext.TenantId, descriptor.Id);
        stream.ShouldNotBeNull();
        using var reader = new StreamReader(stream);
        (await reader.ReadToEndAsync()).ShouldBe("attachment body with secret-content");
    }

    [Fact]
    public async Task Reading_with_an_unconfigured_key_id_throws_naming_the_key_id()
    {
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);
        var writerContext = BuildProtectingContext(baseContext, "k1", new HashSet<ProtectedColumn> { ProtectedColumn.SessionState });
        var writer = new SqlSessionStore(writerContext, baseContext.TenantContext);
        await writer.SaveAsync(TestData.Session("s1", TestData.State("""{"turn":"x"}""")));

        var readerContext = BuildProtectingContext(baseContext, "k2", new HashSet<ProtectedColumn> { ProtectedColumn.SessionState });
        var reader = new SqlSessionStore(readerContext, baseContext.TenantContext);

        (await Should.ThrowAsync<TraconException>(async () => await reader.GetAsync("s1"))).Message.ShouldContain("k1");
    }

    [Fact]
    public async Task A_row_written_while_protection_was_on_stays_readable_after_it_is_turned_off()
    {
        // The mirror of the previous test. Realistic "turned off": the SAME
        // AesGcmContentProtector/Keys stay registered (only Enabled flips to
        // false), because that is what AddContentProtection(...) + Enabled:
        // false looks like in production - not a swapped-out protector.
        // Unprotect looks at the value's own $apEnc tag, never at IsEnabled,
        // so a row written while on must not strand once it is turned off.
        await using var baseContext = await SqliteTestContext.CreateAsync(fixture);

        var options = new TraconContentProtectionOptions { Enabled = true, ActiveKeyId = "k1" };
        options.Keys["k1"] = "Keys:k1";
        var protector = ProtectingStoreContext.CreateProtector(options);

        var onContext = new SqlStoreContext
        {
            DataSource = baseContext.StoreContext.DataSource,
            Dialect = baseContext.StoreContext.Dialect,
            CommandTimeoutSeconds = baseContext.StoreContext.CommandTimeoutSeconds,
            ProviderName = baseContext.StoreContext.ProviderName,
            ContentProtector = protector,
            ProtectedColumns = new HashSet<ProtectedColumn> { ProtectedColumn.SessionState },
        };
        var protectedSessions = new SqlSessionStore(onContext, baseContext.TenantContext);
        await protectedSessions.SaveAsync(TestData.Session("turned-off", TestData.State("""{"turn":"still-readable"}""")));

        var rawWhileOn = await baseContext.ScalarAsync<string>($"SELECT state FROM {baseContext.TablePrefix}sessions WHERE id = 'turned-off';");
        rawWhileOn.ShouldNotBeNull();
        rawWhileOn.ShouldContain("$apEnc");

        options.Enabled = false;

        var offContext = new SqlStoreContext
        {
            DataSource = baseContext.StoreContext.DataSource,
            Dialect = baseContext.StoreContext.Dialect,
            CommandTimeoutSeconds = baseContext.StoreContext.CommandTimeoutSeconds,
            ProviderName = baseContext.StoreContext.ProviderName,
            ContentProtector = protector,
            ProtectedColumns = System.Collections.Immutable.ImmutableHashSet<ProtectedColumn>.Empty,
        };
        var unprotectedSessions = new SqlSessionStore(offContext, baseContext.TenantContext);
        var loaded = await unprotectedSessions.GetAsync("turned-off");

        loaded.ShouldNotBeNull();
        loaded.State.GetProperty("turn").GetString().ShouldBe("still-readable");
    }


    private sealed class StaticWorkspaceOptions(TraconWorkspaceOptions value) : IOptionsMonitor<TraconWorkspaceOptions>
    {
        public TraconWorkspaceOptions CurrentValue => value;

        public TraconWorkspaceOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<TraconWorkspaceOptions, string?> listener) => null;
    }

    private static SqlStoreContext BuildProtectingContext(SqliteTestContext baseContext, string activeKeyId, IReadOnlySet<ProtectedColumn> columns)
        => ProtectingStoreContext.Build(baseContext, activeKeyId, columns);
}
#pragma warning restore MAAI001
