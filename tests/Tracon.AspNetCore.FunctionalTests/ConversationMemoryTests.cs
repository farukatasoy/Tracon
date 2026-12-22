using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
// Same rationale as AgentExtensionRunTests.cs: the package's Tracon.Testing.TraconTestHost and
// this project's own TraconTestHost share a name.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Conversation memory through a real host — what a user said in one session
/// reaches the model in another, for that user, that agent and that tenant only, and goes when its
/// session goes.
/// </summary>
/// <remarks>
/// Each question crosses the DI boundary (the vector store is the host's registration), the HTTP boundary
/// (the user and the tenant come from the request), the tenant boundary, the stream (the run's scope is
/// an <c>AsyncLocal</c> the provider reads), the queue (a worker runs the turn) or the store boundary; a
/// provider unit test answers none of them.
/// </remarks>
public sealed class ConversationMemoryTests
{
    private const string Collection = "functional_memory";
    private const string UserHeader = "X-Test-User";
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string ProviderName = "memory-model";
    private const string Colour = "My favourite colour is teal.";
    private const string ColourQuestion = "What is my favourite colour?";

    [Fact]
    public async Task What_a_user_said_in_one_session_reaches_the_model_in_another_session_of_the_same_agent()
    {
        var (host, provider, _) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            await RunAsync(host, "ada", "session-2", ColourQuestion);

            ModelSaw(provider).ShouldContain("teal");
            ModelSaw(provider).ShouldContain("## Memories");
        }
    }

    [Fact]
    public async Task A_harness_agent_with_the_setting_on_reads_and_writes_the_memory_of_its_user_too()
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());
        var harnessAgent = MemoryAgent("harness-agent", new MemorySettings { EnableConversationMemory = true }) with
        {
            Harness = new HarnessSettings(),
        };

        var host = await StartHostAsync(
            new InMemoryVectorStore(),
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(harnessAgent);
            });

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour, agent: "harness-agent");
            await RunAsync(host, "ada", "session-2", ColourQuestion, agent: "harness-agent");

            ModelSaw(provider).ShouldContain("teal", Case.Sensitive, "the harness compiled without the memory provider and the setting did nothing");
            ModelSaw(provider).ShouldContain("## Memories");
        }
    }

    [Fact]
    public async Task The_run_record_counts_what_memory_added_apart_from_what_the_caller_sent()
    {
        // The context event's AIContextProvider count is the answer to "did memory add anything".
        // The real memory provider overrides a different method than a hand-made one (it hands the stamp
        // to the provider inside it), so only this provider shows that its message is counted as a
        // context provider's and not as the caller's own.
        var (host, provider, _) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            await RunAsync(host, "ada", "session-2", ColourQuestion);

            ModelSaw(provider).ShouldContain("teal");

            var runs = await host.Client.GetFromJsonAsync<List<RunRecord>>(
                new Uri("/tracon/api/runs", UriKind.Relative), TestContext.Current.CancellationToken);
            var second = runs!.OrderBy(static run => run.StartedAt).Last();
            await host.WaitForTerminalRunAsync(second.Id);

            var notice = (await OutputTruncationTests.EventsAsync(host, second.Id))
                .Where(static e => string.Equals(e.CustomType, RunEventCustomTypes.Context, StringComparison.Ordinal))
                .ShouldHaveSingleItem();

            using var payload = System.Text.Json.JsonDocument.Parse(notice.Payload!);
            var counts = payload.RootElement.GetProperty("sources").EnumerateArray()
                .GroupBy(static source => source.GetProperty("type").GetString()!, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.Sum(source => source.GetProperty("count").GetInt32()), StringComparer.Ordinal);

            counts.GetValueOrDefault("AIContextProvider").ShouldBeGreaterThan(0, "the memory message must not count as the caller's own");
            counts["External"].ShouldBe(1, "only the question the caller sent");
            notice.Payload!.ShouldNotContain("teal", Case.Sensitive);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_memory_the_history_replays_is_still_a_document_to_the_content_guards(bool harness)
    {
        var guard = new SourceRecordingGuard();
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());
        var agent = MemoryAgent("memory-agent", new MemorySettings { EnableConversationMemory = true }) with
        {
            Harness = harness ? new HarnessSettings() : null,
        };
        var host = await StartHostAsync(
            new InMemoryVectorStore(),
            builder => builder.AddModelProvider(provider).AddAgent(agent).AddContentGuard(guard));

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            await RunAsync(host, "ada", "session-2", ColourQuestion);
            guard.Seen.Clear();

            await RunAsync(host, "ada", "session-2", "Anything else?");

            // The memory of the earlier turn is back from history, which rewrote its source stamp.
            provider.Requests[^1].Messages.ShouldContain(static message => message.Text.Contains("## Memories", StringComparison.Ordinal)
                && message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.ChatHistory);
            // The echoed answer repeats the memory; only the memory message itself starts with its heading.
            var memories = guard.Seen.Where(static seen => seen.Text.StartsWith("## Memories", StringComparison.Ordinal)).ToList();
            memories.ShouldNotBeEmpty();
            memories.ShouldAllBe(static seen => seen.Source == ContentGuardSource.Document);
        }
    }

    [Fact]
    public async Task Another_user_does_not_get_it()
    {
        var (host, provider, _) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            await RunAsync(host, "grace", "session-2", ColourQuestion);

            ModelSaw(provider).ShouldNotContain("teal");
        }
    }

    [Fact]
    public async Task Another_agent_does_not_get_it()
    {
        var (host, provider, _) = await StartAsync(extraAgent: "other-agent");

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            await RunAsync(host, "ada", "session-2", ColourQuestion, agent: "other-agent");

            ModelSaw(provider).ShouldNotContain("teal");
        }
    }

    [Fact]
    public async Task Another_tenant_does_not_get_it_even_for_the_same_user_and_agent()
    {
        var (host, provider, _) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour, tenant: "tenant-a");
            await RunAsync(host, "ada", "session-2", ColourQuestion, tenant: "tenant-b");

            ModelSaw(provider).ShouldNotContain("teal");

            await RunAsync(host, "ada", "session-3", ColourQuestion, tenant: "tenant-a");

            ModelSaw(provider).ShouldContain("teal");
        }
    }

    // ---- A name is the agent's identity ----------------------------------------------------------------------------
    // Deleting a stored agent deletes its definition and nothing derived from it: the memory records carry the name, and
    // an agent created again under that name is the same agent to them. The records still go with their session, never
    // across a user or a tenant.

    [Fact]
    public async Task An_agent_deleted_and_created_again_under_the_same_name_reads_what_its_user_said_before()
    {
        var (host, provider, _) = await StartStoredAsync();

        await using (host)
        {
            await CreateStoredAgentAsync(host);
            await RunAsync(host, "ada", "session-1", Colour, agent: StoredAgent);

            await DeleteStoredAgentAsync(host);
            await CreateStoredAgentAsync(host);
            await RunAsync(host, "ada", "session-2", ColourQuestion, agent: StoredAgent);

            ModelSaw(provider).ShouldContain("teal", Case.Sensitive, "the records carry the name, and the delete left them in place");
        }
    }

    [Fact]
    public async Task An_agent_deleted_and_created_again_under_the_same_name_another_user_does_not_get_it()
    {
        var (host, provider, _) = await StartStoredAsync();

        await using (host)
        {
            await CreateStoredAgentAsync(host);
            await RunAsync(host, "ada", "session-1", Colour, agent: StoredAgent);

            await DeleteStoredAgentAsync(host);
            await CreateStoredAgentAsync(host);
            await RunAsync(host, "grace", "session-2", ColourQuestion, agent: StoredAgent);

            ModelSaw(provider).ShouldNotContain("teal");
        }
    }

    [Fact]
    public async Task An_agent_deleted_and_created_again_under_the_same_name_another_tenant_does_not_get_it()
    {
        var (host, provider, _) = await StartStoredAsync();

        await using (host)
        {
            await CreateStoredAgentAsync(host, "tenant-a");
            await RunAsync(host, "ada", "session-1", Colour, agent: StoredAgent, tenant: "tenant-a");

            await DeleteStoredAgentAsync(host, "tenant-a");
            await CreateStoredAgentAsync(host, "tenant-b");
            await RunAsync(host, "ada", "session-2", ColourQuestion, agent: StoredAgent, tenant: "tenant-b");

            ModelSaw(provider).ShouldNotContain("teal");

            // The control: the tenant that kept the records still reads them under the name.
            await CreateStoredAgentAsync(host, "tenant-a");
            await RunAsync(host, "ada", "session-3", ColourQuestion, agent: StoredAgent, tenant: "tenant-a");

            ModelSaw(provider).ShouldContain("teal");
        }
    }

    [Fact]
    public async Task A_run_with_no_user_reads_and_writes_nothing()
    {
        var (host, provider, store) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, user: null, "session-1", Colour);
            await RunAsync(host, user: null, "session-2", ColourQuestion);

            store.Records(Collection).ShouldBeEmpty();
            ModelSaw(provider).ShouldNotContain("teal");

            // The same text from a known user is stored, so the empty store above is the rule and not an accident.
            await RunAsync(host, "ada", "session-3", Colour);
            store.Records(Collection).ShouldNotBeEmpty();
        }
    }

    [Fact]
    public async Task A_run_that_names_no_session_is_not_remembered()
    {
        // Measured: a request that names no session opens none, and a record without a session
        // could not be erased with its session. The rule is "no session, no memory".
        var (host, _, store) = await StartAsync();

        await using (host)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents/memory-agent/run", UriKind.Relative))
            {
                Content = JsonContent.Create(new AgentRunRequest { Message = Colour }),
            };
            request.Headers.Add(UserHeader, "ada");

            using var response = await host.Client.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            await response.Content.ReadAsStringAsync();

            store.Records(Collection).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Two_users_that_name_the_same_session_id_each_keep_their_own_memory()
    {
        // Session ownership is off by default, so nothing stops grace from naming ada's session.
        var (host, provider, store) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "shared-session", Colour);
            await RunAsync(host, "grace", "shared-session", "My favourite colour is plum.");

            store.Records(Collection).Select(static record => (string?)record["UserId"]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .ShouldBe(["ada", "grace"]);

            await RunAsync(host, "grace", "session-9", ColourQuestion);

            ModelSaw(provider).ShouldContain("plum");
            ModelSaw(provider).ShouldNotContain("teal");
        }
    }

    [Fact]
    public async Task A_queued_run_remembers_for_the_user_who_queued_it()
    {
        // The worker, not the request, runs the turn: the user crosses the job payload.
        var (host, provider, store) = await StartAsync();

        await using (host)
        {
            await QueueAsync(host, "ada", "queued-session", Colour);

            var record = store.Records(Collection).First(static record => string.Equals((string?)record["Role"], "user", StringComparison.OrdinalIgnoreCase));
            record["UserId"].ShouldBe("ada");
            record["SessionId"].ShouldBe("queued-session");
            record["AgentId"].ShouldBe("memory-agent");

            await RunAsync(host, "ada", "session-2", ColourQuestion);

            ModelSaw(provider).ShouldContain("teal");
        }
    }

    [Fact]
    public async Task A_sub_agent_remembers_for_the_user_and_session_of_the_run_that_called_it()
    {
        var provider = new FakeModelProvider("routing")
            .ForModel("router-model", static cfg => cfg
                .CallsTool("background_agents_start_task", new { agentName = "helper", input = "My favourite colour is teal.", description = "remember" })
                .CallsTool("background_agents_wait_for_first_completion", new { taskIds = new[] { 1 } })
                .CallsTool("background_agents_get_task_results", new { taskId = 1 })
                .EchoesLastToolResult("Delegated: "))
            .ForModel("helper-model", static cfg => cfg.RespondsWith("Noted."));
        var store = new InMemoryVectorStore();

        await using var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(new AgentDefinition
                {
                    Name = "helper",
                    Instructions = "Help.",
                    Model = new ModelBinding { Provider = "routing", Model = "helper-model" },
                    Memory = new MemorySettings { EnableConversationMemory = true },
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.AddAgent(new AgentDefinition
                {
                    Name = "router",
                    Instructions = "Delegate.",
                    Model = new ModelBinding { Provider = "routing", Model = "router-model" },
                    CallableAgents = ["helper"],
                    Origin = AgentDefinitionOrigin.Code,
                });
            });

        await RunAsync(host, "ada", "router-session", "start", agent: "router");

        var records = store.Records(Collection);
        records.ShouldNotBeEmpty("the sub-agent's turn was not remembered: the user did not reach it");
        records.Select(static record => (string?)record["UserId"]).Distinct(StringComparer.Ordinal).ShouldBe(["ada"]);
        records.Select(static record => (string?)record["AgentId"]).Distinct(StringComparer.Ordinal).ShouldBe(["helper"]);
        records.Select(static record => (string?)record["SessionId"]).Distinct(StringComparer.Ordinal).ShouldBe(["router-session"]);

        store.Dispose();
    }

    [Fact]
    public async Task A_workflow_agent_step_recalls_what_its_user_said_in_an_agent_session()
    {
        var (host, provider, store) = await StartWorkflowAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "ada-session", Colour);

            await RunWorkflowAsync(host, "ada", "wf-1", ColourQuestion);

            ModelSaw(provider).ShouldContain("teal", Case.Insensitive, "the step did not recall what its user said in an agent session");
        }

        store.Dispose();
    }

    [Fact]
    public async Task A_workflow_agent_step_remembers_for_the_user_of_the_workflow()
    {
        // The step runs under the workflow's own session id. No session record carries it: the root workflow runs that do
        // anchor it, so session delete and the workflow session retention target reach what the step keeps.
        var (host, provider, store) = await StartWorkflowAsync();

        await using (host)
        {
            await RunWorkflowAsync(host, "ada", "wf-1", Colour);

            provider.Requests.ShouldNotBeEmpty();
            var records = store.Records(Collection);
            records.ShouldNotBeEmpty("the workflow step remembered nothing");
            records.Select(static record => (string?)record["UserId"]).Distinct(StringComparer.Ordinal).ShouldBe(["ada"]);
            records.Select(static record => (string?)record["SessionId"]).Distinct(StringComparer.Ordinal).ShouldBe(["wf-1"]);
            (await host.Services.GetRequiredService<ISessionStore>().GetAsync("wf-1"))
                .ShouldBeNull("a workflow step never writes a session record");

            // Another user's agent session does not recall it.
            await RunAsync(host, "grace", "grace-session", ColourQuestion);
            ModelSaw(provider).ShouldNotContain("teal", Case.Insensitive);
        }

        store.Dispose();
    }

    [Fact]
    public async Task An_erasure_of_the_data_subject_previews_and_deletes_the_memory_of_their_sessions_only()
    {
        var (host, _, store) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "ada-session", Colour);
            await RunAsync(host, "grace", "grace-session", "My favourite colour is plum.");
            var before = store.Records(Collection).Count;

            using (var preview = await host.Client.DeleteAsync(new Uri("/tracon/api/data-subjects/ada", UriKind.Relative)))
            {
                var body = await TraconTestHost.ReadJsonAsync(preview);
                body.GetProperty("rowsByTarget").GetProperty("conversation_memory").GetInt32().ShouldBeGreaterThan(0);
                store.Records(Collection).Count.ShouldBe(before);
            }

            using (var erase = await host.Client.DeleteAsync(new Uri("/tracon/api/data-subjects/ada?dryRun=false", UriKind.Relative)))
            {
                erase.StatusCode.ShouldBe(HttpStatusCode.OK);
            }

            var left = store.Records(Collection);
            left.ShouldNotBeEmpty();
            left.Select(static record => (string?)record["SessionId"]).Distinct(StringComparer.Ordinal).ShouldBe(["grace-session"]);
        }
    }

    [Fact]
    public async Task An_export_of_the_data_subject_lists_what_the_agent_remembers_of_them()
    {
        var (host, _, _) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "ada-session", Colour);

            using var export = await host.Client.GetAsync(new Uri("/tracon/api/data-subjects/ada/export", UriKind.Relative));

            export.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await export.Content.ReadAsStringAsync();
            body.ShouldContain("conversation_memory");
            body.ShouldContain("teal");
        }
    }

    [Fact]
    public async Task Deleting_a_session_deletes_the_memory_of_that_session_only()
    {
        var (host, _, store) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            await RunAsync(host, "ada", "session-2", "I live in Lisbon.");

            using var deleted = await host.Client.DeleteAsync(new Uri("/tracon/api/sessions/session-1", UriKind.Relative));
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);

            store.Records(Collection).Select(static record => (string?)record["SessionId"]).Distinct(StringComparer.Ordinal)
                .ShouldBe(["session-2"]);
        }
    }

    [Fact]
    public async Task A_store_that_cannot_delete_fails_the_session_delete_and_keeps_the_session_so_a_repeat_finishes_it()
    {
        var (host, _, store) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            store.FailOn = static operation => string.Equals(operation, "delete", StringComparison.Ordinal) ? new InvalidOperationException("store is down") : null;

            // The host's exception pipeline would answer 500; the test server hands the exception to the caller.
            await Should.ThrowAsync<InvalidOperationException>(
                async () => await host.Client.DeleteAsync(new Uri("/tracon/api/sessions/session-1", UriKind.Relative)));

            using (var stillThere = await host.Client.GetAsync(new Uri("/tracon/api/sessions/session-1", UriKind.Relative)))
            {
                stillThere.StatusCode.ShouldBe(HttpStatusCode.OK);
            }

            store.FailOn = null;

            using var repeated = await host.Client.DeleteAsync(new Uri("/tracon/api/sessions/session-1", UriKind.Relative));
            repeated.StatusCode.ShouldBe(HttpStatusCode.NoContent);
            store.Records(Collection).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task A_run_whose_session_record_another_request_wrote_first_keeps_no_memory_nothing_can_delete()
    {
        // The record of a session is written when the run ends, after the memory. A run that loses that write
        // (a second request opened the same session first) has already stored what the user said, under a
        // session no delete, retention policy or erasure of a data subject can find.
        var (host, _, store) = await StartAsync(
            configureServices: static services => services.AddSingleton<ISessionStore, SessionStoreThatRefusesTheFirstRecord>());

        await using (host)
        {
            using var response = await PostRunAsync(host, "ada", "session-1", Colour);
            _ = await response.Content.ReadAsStringAsync();

            store.Records(Collection).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task A_vector_store_that_is_down_costs_the_run_its_memory_and_not_its_answer()
    {
        var (host, provider, store) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);
            store.FailOn = static _ => new InvalidOperationException("store is down");

            var stream = await RunAsync(host, "ada", "session-2", ColourQuestion);

            stream.ShouldContain(ColourQuestion);
            ModelSaw(provider).ShouldNotContain("teal");
        }
    }

    [Fact]
    public async Task An_on_demand_agent_offers_the_search_tool_and_the_tool_reads_only_the_callers_memory()
    {
        // The scripted model calls the tool once, so the memory is seeded and one turn runs.
        var provider = new FakeModelProvider(ProviderName)
            .ForModel("memory-1", static cfg => cfg
                .CallsTool("search_conversation_memory", new { userQuestion = "favourite colour" })
                .EchoesLastToolResult("Found: "));
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "memory-agent", "ada", "ada-session", "My favourite colour is teal.");
        await SeedAsync(store, "tenant-a", "memory-agent", "grace", "grace-session", "My favourite colour is plum.");
        await SeedAsync(store, "tenant-b", "memory-agent", "ada", "ada-session", "My favourite colour is amber.");

        await using var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", new MemorySettings
                {
                    EnableConversationMemory = true,
                    ConversationMemorySearch = ConversationMemorySearch.OnDemand,
                }));
            });

        var stream = await RunAsync(host, "ada", "new-session", ColourQuestion, tenant: "tenant-a");

        provider.Requests[0].Options!.Tools!.Select(static tool => tool.Name).ShouldContain("search_conversation_memory", StringComparer.Ordinal);
        stream.ShouldContain("teal");
        stream.ShouldNotContain("plum");
        stream.ShouldNotContain("amber");

        store.Dispose();
    }

    [Fact]
    public async Task A_denying_handler_stops_the_on_demand_search_before_the_store_is_read_and_sees_the_effect_and_the_tenant()
    {
        // The search tool is supplied by the framework, so it is not in the tool registry, and until
        // this change it ran with none of the layers of the tool chain.
        var provider = OnDemandProvider();
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "memory-agent", "ada", "ada-session", "My favourite colour is teal.");
        var searches = CountSearches(store);
        var handler = new DenyingMemoryHandler("Memory is closed for you.");

        await using var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", OnDemand));
            },
            services => services.AddSingleton<IToolAuthorizationHandler>(handler));

        var stream = await RunAsync(host, "ada", "new-session", ColourQuestion, tenant: "tenant-a");

        searches().ShouldBe(0, "the store was read after the handler denied the call");
        handler.Seen.ShouldHaveSingleItem().ShouldBe(("search_conversation_memory", ToolEffect.External, "tenant-a"));
        stream.ShouldContain("Memory is closed for you.");
        stream.ShouldNotContain("teal");

        // The run was made under the header's tenant, and the run store reads under the ambient one.
        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var run = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { AgentName = "memory-agent" }, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
            var call = (await host.Services.GetRequiredService<IRunStore>()
                .ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

            call.ToolName.ShouldBe("search_conversation_memory");
            call.AuthorizationDenied.ShouldBeTrue();
        }

        store.Dispose();
    }

    [Fact]
    public async Task An_on_demand_search_that_meets_a_store_error_ends_the_call_and_not_the_run()
    {
        var provider = OnDemandProvider();
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "memory-agent", "ada", "ada-session", "My favourite colour is teal.");
        store.FailOn = static operation => string.Equals(operation, "search", StringComparison.Ordinal)
            ? new InvalidOperationException("store is down")
            : null;

        await using var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", OnDemand));
            });

        var stream = await RunAsync(host, "ada", "new-session", ColourQuestion, tenant: "tenant-a");

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var run = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { AgentName = "memory-agent" }, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
            var call = (await host.Services.GetRequiredService<IRunStore>()
                .ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

            // MAF's search throws on the store's error, so the call is the one that fails: the run goes on and answers.
            run.Status.ShouldBe(RunStatus.Completed);
            call.ToolName.ShouldBe("search_conversation_memory");
            call.Succeeded.ShouldBeFalse();
            call.TimedOut.ShouldBeFalse();
            call.Error.ShouldNotBeNull().ShouldContain("Tool execution failed.", Case.Sensitive);
            call.Error.ShouldNotContain("store is down", Case.Sensitive);
        }

        // The store's own message is for the log: neither the model nor the caller reads it.
        stream.ShouldNotContain("store is down", Case.Sensitive);
        stream.ShouldNotContain("teal", Case.Sensitive);

        store.Dispose();
    }

    [Fact]
    public async Task A_validator_that_rejects_the_arguments_stops_the_on_demand_search_before_the_store_is_read_and_is_given_the_tool_by_name()
    {
        var provider = OnDemandProvider();
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "memory-agent", "ada", "ada-session", "My favourite colour is teal.");
        var searches = CountSearches(store);
        var validator = new RejectingMemoryValidator("The question is not allowed.");

        await using var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", OnDemand));
            },
            services => services.AddSingleton<IToolArgumentsValidator>(validator));

        var stream = await RunAsync(host, "ada", "new-session", ColourQuestion, tenant: "tenant-a");

        searches().ShouldBe(0, "the store was read after the validator rejected the arguments");
        validator.Seen.ShouldHaveSingleItem().ShouldBe(("search_conversation_memory", ToolEffect.External));
        stream.ShouldContain("The question is not allowed.");
        stream.ShouldNotContain("teal");

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var run = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { AgentName = "memory-agent" }, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
            var call = (await host.Services.GetRequiredService<IRunStore>()
                .ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

            call.ToolName.ShouldBe("search_conversation_memory");
            call.Succeeded.ShouldBeFalse();
            call.Error.ShouldBe("The question is not allowed.");
        }

        store.Dispose();
    }

    [Fact]
    public async Task An_on_demand_search_that_hangs_ends_at_the_tool_timeout_and_the_run_goes_on()
    {
        var provider = OnDemandProvider();
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "memory-agent", "ada", "ada-session", "My favourite colour is teal.");
        store.HangOn = static operation => string.Equals(operation, "search", StringComparison.Ordinal);

        // No worker: this run is streamed, and a worker polling every 20 ms on the clock would be a step of its own.
        var clock = new ManualClock();

        await using var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", OnDemand));
            },
            services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false);
                services.Configure<TraconOptions>(static options => options.Tools.DefaultTimeout = TimeSpan.FromMilliseconds(200));
            });

        // The store waits for ever: only the tool's own timeout can end the call, so a run that returns was cut by it.
        var running = RunAsync(host, "ada", "new-session", ColourQuestion, tenant: "tenant-a");

        await clock.AdvanceUntilAsync(running, within: TimeSpan.FromMilliseconds(200));

        clock.Steps.ShouldBe([TimeSpan.FromMilliseconds(200)], "the search was cut at the installation's default tool timeout");

        var stream = await running;

        stream.ShouldContain("Tool 'search_conversation_memory' did not complete within 200ms.");
        stream.ShouldNotContain("teal");

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var run = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { AgentName = "memory-agent" }, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
            var call = (await host.Services.GetRequiredService<IRunStore>()
                .ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

            run.Status.ShouldBe(RunStatus.Completed);
            call.TimedOut.ShouldBeTrue();
            call.Succeeded.ShouldBeFalse();
        }

        store.Dispose();
    }

    [Fact]
    public async Task A_replay_of_a_stored_on_demand_agent_never_reads_the_memory_store()
    {
        // The memory search comes from the agent's context provider, not from the tool registry, so the replay's tool
        // wrapper does not reach it. A replay has no user and no session, and the provider offers its search only to a run
        // that has both: the tool is not there, and the call the scripted model makes in the replay ends without a read.
        // Were it offered, a replay would read the store at today's contents and compare a run against what it never saw.
        // What the replay cannot do is play the RECORDED search back: that gap is a row of the candidate list.
        var provider = new FakeModelProvider(ProviderName)
            .ForModel("memory-1", static cfg => cfg
                .CallsTool("search_conversation_memory", new { userQuestion = "favourite colour" })
                .RespondsWith("live answer")
                .CallsTool("search_conversation_memory", new { userQuestion = "favourite colour" })
                .RespondsWith("replayed answer"));
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "memory-agent", "ada", "ada-session", "My favourite colour is teal.");
        var searches = CountSearches(store);

        await using var host = await StartHostAsync(store, builder => builder.AddModelProvider(provider));

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            await host.Services.GetRequiredService<IAgentDefinitionStore>().SaveAsync(
                MemoryAgent("stored-memory-agent", OnDemand) with { Origin = AgentDefinitionOrigin.Database },
                TestContext.Current.CancellationToken);
        }

        await RunAsync(host, "ada", "new-session", ColourQuestion, agent: "stored-memory-agent", tenant: "tenant-a");

        searches().ShouldBe(1, "the live run reads the store once");

        RunRecord live;

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            live = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { AgentName = "stored-memory-agent" }, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/runs/{live.Id}/replay", UriKind.Relative))
        {
            Content = JsonContent.Create(new { toolMode = "ReplayTools" }),
        };
        request.Headers.Add(TenantHeader, "tenant-a");

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var replay = await TraconTestHost.ReadJsonAsync(response);

        replay.GetProperty("output").GetString().ShouldBe("replayed answer", "the replay's own model call ran after the tool call");
        searches().ShouldBe(1, "the replay read the store");

        store.Dispose();
    }

    [Fact]
    public async Task A_continuation_plays_back_the_recorded_memory_search()
    {
        // The search tool comes from the memory provider and is made again on every call. The continuation hands the
        // provider its player, so the search the interrupted run recorded is answered from the record: the store is not
        // read again, and the model reads what the interrupted run read.
        var provider = new FakeModelProvider(ProviderName)
            .ForModel("memory-1", static cfg => cfg
                .CallsTool("search_conversation_memory", new { userQuestion = "favourite colour" })
                .EchoesLastToolResult("Found: "));
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "stored-memory-agent", "ada", "ada-session", Colour);
        var searches = CountSearches(store);

        await using var host = await StartHostAsync(
            store,
            builder => builder.AddModelProvider(provider),
            static services =>
            {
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

        var runs = host.Services.GetRequiredService<IRunStore>();
        var sourceRunId = TraconId.NewId();

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            await host.Services.GetRequiredService<IAgentDefinitionStore>().SaveAsync(
                MemoryAgent("stored-memory-agent", OnDemand) with { Origin = AgentDefinitionOrigin.Database },
                TestContext.Current.CancellationToken);

            await host.Services.GetRequiredService<IRunInputStore>().SaveAsync(
                new RunInputRecord
                {
                    RunId = sourceRunId,
                    TenantId = "tenant-a",
                    Messages = [new ChatMessage(ChatRole.User, ColourQuestion)],
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                TestContext.Current.CancellationToken);

            await runs.StartRunAsync(
                new RunStartInfo
                {
                    RunId = sourceRunId,
                    AgentName = "stored-memory-agent",
                    Status = RunStatus.Running,
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                    TenantId = "tenant-a",
                    SessionId = "continued-session",
                    UserId = "ada",
                    ModelId = "memory-1",
                },
                TestContext.Current.CancellationToken);

            await runs.RecordToolInvocationAsync(
                new ToolInvocationRecord
                {
                    Id = TraconId.NewId(),
                    RunId = sourceRunId,
                    ToolName = "search_conversation_memory",
                    Arguments = "userQuestion=favourite colour",
                    Result = "what the interrupted run found",
                    CreatedAt = DateTimeOffset.UtcNow,
                },
                TestContext.Current.CancellationToken);
        }

        var continuation = await WaitUntil.ValueAsync(
            async () =>
            {
                using (AmbientTenantScope.Begin("tenant-a"))
                {
                    return (await runs.QueryRunsAsync(new RunQuery { SessionId = "continued-session" }, TestContext.Current.CancellationToken))
                        .FirstOrDefault(record => record.ContinuedFromRunId == sourceRunId);
                }
            },
            static record => record is { Status: RunStatus.Completed or RunStatus.Failed or RunStatus.AwaitingApproval },
            "the continuation to settle");

        continuation!.Status.ShouldBe(RunStatus.Completed, continuation.Error?.Message);
        continuation.UserId.ShouldBe("ada");
        searches().ShouldBe(0, "the recorded search read the store again");
        string.Join(
            "\n",
            provider.Requests[^1].Messages
                .SelectMany(static message => message.Contents)
                .OfType<FunctionResultContent>()
                .Select(static result => result.Result?.ToString())).ShouldContain("what the interrupted run found");

        store.Dispose();
    }

    [Fact]
    public async Task An_on_demand_search_does_not_start_once_the_cost_budget_is_spent()
    {
        // The first tool of the turn spends the ceiling; the search is the second call of the same turn.
        var provider = new FakeModelProvider(ProviderName)
            .ForModel("memory-1", static cfg => cfg
                .CallsTools(("speak_first", null), ("search_conversation_memory", new { userQuestion = "favourite colour" }))
                .EchoesLastToolResult("Found: "));
        var store = new InMemoryVectorStore();
        await SeedAsync(store, "tenant-a", "memory-agent", "ada", "ada-session", "My favourite colour is teal.");
        var searches = CountSearches(store);

        await using var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddTool(
                    (Func<string>)(static () =>
                    {
                        TraconToolUsage.Report(new ToolCallUsage { Unit = ToolUsageUnits.Characters, Quantity = 100m, Cost = 5m, Currency = "USD" }).ShouldBeTrue();

                        return "spoken";
                    }),
                    name: "speak_first");
                builder.AddAgent(MemoryAgent("memory-agent", OnDemand) with { ToolNames = ["speak_first"] });
            },
            services => services.Configure<TraconOptions>(static options =>
            {
                options.Pricing.Currency = "USD";
                options.AgentGraph.MaxTotalCost = 1m;
            }));

        using var response = await PostRunAsync(host, "ada", "new-session", ColourQuestion, tenant: "tenant-a");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        searches().ShouldBe(0, "the refused search read the store");

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var run = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { AgentName = "memory-agent" }, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

            run.Status.ShouldBe(RunStatus.Failed);

            var refused = (await host.Services.GetRequiredService<IRunStore>()
                    .ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken))
                .Single(static call => string.Equals(call.ToolName, "search_conversation_memory", StringComparison.Ordinal));

            refused.Succeeded.ShouldBeFalse();
            refused.Error.ShouldNotBeNull().ShouldContain("The tool call did not start.", Case.Sensitive);
        }

        store.Dispose();
    }

    [Fact]
    public async Task The_before_each_turn_agent_does_not_offer_a_search_tool()
    {
        var (host, provider, _) = await StartAsync();

        await using (host)
        {
            await RunAsync(host, "ada", "session-1", Colour);

            (provider.Requests[^1].Options?.Tools ?? []).Select(static tool => tool.Name).ShouldNotContain("search_conversation_memory", StringComparer.Ordinal);
        }
    }

    [Fact]
    public async Task An_agent_that_asks_for_memory_in_a_host_that_never_set_it_up_fails_its_run_naming_the_call_and_the_host_stays_up()
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());

        await using var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", new MemorySettings { EnableConversationMemory = true }));
                builder.AddAgent(MemoryAgent("plain-agent", memory: null));
            });

        using var failed = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/memory-agent/run", UriKind.Relative), new AgentRunRequest { Message = "hi" });
        var failure = await failed.Content.ReadAsStringAsync();

        failed.StatusCode.ShouldNotBe(HttpStatusCode.OK);
        failure.ShouldContain("UseConversationMemory");

        using var healthy = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/plain-agent/run", UriKind.Relative), new AgentRunRequest { Message = "hi" });

        healthy.StatusCode.ShouldBe(HttpStatusCode.OK);
        await healthy.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task An_agent_that_asks_for_memory_in_a_host_with_no_vector_store_fails_its_run_naming_the_store()
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());

        await using var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.UseConversationMemory(static options => options.VectorDimensions = 8);
                builder.AddAgent(MemoryAgent("memory-agent", new MemorySettings { EnableConversationMemory = true }));
            });

        using var failed = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/memory-agent/run", UriKind.Relative), new AgentRunRequest { Message = "hi" });
        var failure = await failed.Content.ReadAsStringAsync();

        failed.StatusCode.ShouldNotBe(HttpStatusCode.OK);
        failure.ShouldContain("VectorStore");
    }

    [Fact]
    public async Task The_validation_endpoint_reports_a_search_limit_outside_its_range_with_the_path_of_the_field()
    {
        var (host, _, _) = await StartAsync();

        await using (host)
        {
            using var response = await host.Client.PostAsJsonAsync(
                new Uri("/tracon/api/agents/validate", UriKind.Relative),
                new AgentDefinitionRequest
                {
                    Name = "limited",
                    Instructions = "Reply briefly.",
                    Model = new ModelBinding { Provider = ProviderName, Model = "memory-1" },
                    Memory = new MemorySettings { EnableConversationMemory = true, ConversationMemoryMaxResults = 99 },
                });

            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await TraconTestHost.ReadJsonAsync(response);
            body.GetProperty("valid").GetBoolean().ShouldBeFalse();
            body.GetProperty("messages").EnumerateArray()
                .ShouldContain(static message => string.Equals(message.GetProperty("path").GetString(), "memory.conversationMemoryMaxResults", StringComparison.Ordinal));
        }
    }

    private static async Task SeedAsync(InMemoryVectorStore store, string tenant, string agent, string user, string session, string content)
    {
        using var collection = store.GetDynamicCollection(Collection, ConversationMemorySchema.CreateDefinition(8));
        await collection.EnsureCollectionExistsAsync();
        await collection.UpsertAsync(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Key"] = Guid.NewGuid(),
            ["Role"] = "user",
            ["MessageId"] = null,
            ["AuthorName"] = null,
            ["ApplicationId"] = tenant,
            ["AgentId"] = agent,
            ["UserId"] = user,
            ["SessionId"] = session,
            ["Content"] = content,
            ["CreatedAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["ContentEmbedding"] = content,
        });
    }

    private static readonly MemorySettings OnDemand = new()
    {
        EnableConversationMemory = true,
        ConversationMemorySearch = ConversationMemorySearch.OnDemand,
    };

    /// <summary>A model that calls the search tool of the on-demand mode once and echoes what it returned.</summary>
    private static FakeModelProvider OnDemandProvider()
        => new FakeModelProvider(ProviderName)
            .ForModel("memory-1", static cfg => cfg
                .CallsTool("search_conversation_memory", new { userQuestion = "favourite colour" })
                .EchoesLastToolResult("Found: "));

    /// <summary>Counts the searches the store receives; the store keeps working.</summary>
    private static Func<int> CountSearches(InMemoryVectorStore store)
    {
        var searches = 0;

        store.FailOn = operation =>
        {
            if (string.Equals(operation, "search", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searches);
            }

            return null;
        };

        return () => Volatile.Read(ref searches);
    }

    private static AgentDefinition MemoryAgent(string name, MemorySettings? memory)
        => new()
        {
            Name = name,
            Instructions = "Reply briefly.",
            Model = new ModelBinding { Provider = ProviderName, Model = "memory-1" },
            Memory = memory,
            Origin = AgentDefinitionOrigin.Code,
        };

    private static async Task<(TraconTestHost Host, FakeModelProvider Provider, InMemoryVectorStore Store)> StartAsync(
        string? extraAgent = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());
        var store = new InMemoryVectorStore();
        var memory = new MemorySettings { EnableConversationMemory = true };

        var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", memory));

                if (extraAgent is not null)
                {
                    builder.AddAgent(MemoryAgent(extraAgent, memory));
                }
            },
            configureServices);

        return (host, provider, store);
    }

    private const string StoredAgent = "stored-memory-agent";

    /// <summary>A host with the memory model and no agent: the agent is created over the management API.</summary>
    private static async Task<(TraconTestHost Host, FakeModelProvider Provider, InMemoryVectorStore Store)> StartStoredAsync()
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());
        var store = new InMemoryVectorStore();
        var host = await StartHostAsync(store, builder => builder.AddModelProvider(provider));

        return (host, provider, store);
    }

    private static async Task CreateStoredAgentAsync(TraconTestHost host, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentDefinitionRequest
            {
                Name = StoredAgent,
                Instructions = "Reply briefly.",
                Model = new ModelBinding { Provider = ProviderName, Model = "memory-1" },
                Memory = new MemorySettings { EnableConversationMemory = true },
            }),
        };

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        using var response = await host.Client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static async Task DeleteStoredAgentAsync(TraconTestHost host, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri($"/tracon/api/agents/{StoredAgent}", UriKind.Relative));

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        using var response = await host.Client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    private static async Task<(TraconTestHost Host, FakeModelProvider Provider, InMemoryVectorStore Store)> StartWorkflowAsync()
    {
        var provider = new FakeModelProvider(ProviderName).ForModel("memory-1", static cfg => cfg.EchoesUserMessage());
        var store = new InMemoryVectorStore();

        var host = await StartHostAsync(
            store,
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddAgent(MemoryAgent("memory-agent", new MemorySettings { EnableConversationMemory = true }));
                builder.UseWorkflows();
            });

        using var saved = await host.Client.PutAsJsonAsync(
            "/tracon/api/workflows/memory-flow",
            new WorkflowSaveRequest { Kind = WorkflowKind.Sequential, AgentNames = ["memory-agent"] });

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        return (host, provider, store);
    }

    private static async Task RunWorkflowAsync(TraconTestHost host, string user, string sessionId, string message)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/workflows/memory-flow/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = message, SessionId = sessionId }),
        };
        request.Headers.Add(UserHeader, user);

        using var response = await host.Client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _ = await response.Content.ReadAsStringAsync();
    }

    private static Task<TraconTestHost> StartHostAsync(
        InMemoryVectorStore store,
        Action<ITraconBuilder> configure,
        Action<IServiceCollection>? configureServices = null)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.UseConversationMemory(static options =>
                {
                    options.CollectionName = Collection;
                    options.VectorDimensions = 8;
                });
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });
                configure(builder);
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: services =>
            {
                services.AddHttpContextAccessor();
                services.AddSingleton<VectorStore>(store);
                services.AddSingleton<IRunAttributionContext>(static provider =>
                    new HeaderAttribution(provider.GetRequiredService<IHttpContextAccessor>()));
                services.AddSingleton<IDataSubjectResolver>(new SessionPrefixResolver());
                configureServices?.Invoke(services);
            });

    private static async Task<string> RunAsync(
        TraconTestHost host,
        string? user,
        string sessionId,
        string message,
        string agent = "memory-agent",
        string? tenant = null)
    {
        using var response = await PostRunAsync(host, user, sessionId, message, agent, tenant);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        return body;
    }

    private static async Task<HttpResponseMessage> PostRunAsync(
        TraconTestHost host,
        string? user,
        string sessionId,
        string message,
        string agent = "memory-agent",
        string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{agent}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = message, SessionId = sessionId }),
        };

        if (user is not null)
        {
            request.Headers.Add(UserHeader, user);
        }

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        return await host.Client.SendAsync(request);
    }

    private static async Task QueueAsync(TraconTestHost host, string user, string sessionId, string message)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents/memory-agent/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = message, SessionId = sessionId }),
        };
        request.Headers.Add("Prefer", "respond-async");
        request.Headers.Add(UserHeader, user);

        using var accepted = await host.Client.SendAsync(request);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var runId = (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
        (await host.WaitForTerminalRunAsync(runId)).Status.ShouldBe(RunStatus.Completed);
    }

    /// <summary>Everything the model was sent on its last call, as one text.</summary>
    private static string ModelSaw(FakeModelProvider provider)
        => string.Join("\n", provider.Requests[^1].Messages.Select(static message => message.Text));

    private sealed class SourceRecordingGuard : IContentGuard
    {
        public ConcurrentQueue<(string Text, ContentGuardSource Source)> Seen { get; } = new();

        public string Name => "source-recording";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
        {
            Seen.Enqueue((context.Text, context.Source));

            return ValueTask.FromResult(ContentGuardResult.Allow);
        }
    }

    /// <summary>Rejects the arguments of every call and remembers which tool it was asked about.</summary>
    private sealed class RejectingMemoryValidator(string reason) : IToolArgumentsValidator
    {
        private readonly List<(string Tool, ToolEffect Effect)> _seen = [];

        public IReadOnlyList<(string Tool, ToolEffect Effect)> Seen
        {
            get
            {
                lock (_seen)
                {
                    return [.. _seen];
                }
            }
        }

        public ValueTask<ToolArgumentsValidationResult> ValidateAsync(
            ToolDescriptor tool, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            lock (_seen)
            {
                _seen.Add((tool.Name, tool.Effect));
            }

            return new(ToolArgumentsValidationResult.Invalid(reason));
        }
    }

    /// <summary>Denies every call and remembers what it was asked.</summary>
    private sealed class DenyingMemoryHandler(string reason) : IToolAuthorizationHandler
    {
        private readonly List<(string Tool, ToolEffect Effect, string Tenant)> _seen = [];

        public IReadOnlyList<(string Tool, ToolEffect Effect, string Tenant)> Seen
        {
            get
            {
                lock (_seen)
                {
                    return [.. _seen];
                }
            }
        }

        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            lock (_seen)
            {
                _seen.Add((request.ToolName, request.Effect, request.TenantId));
            }

            return new(ToolAuthorizationResult.Deny(reason));
        }
    }

    /// <summary>Answers from the request; outside a request (the worker) it reports the ambient scope Tracon opens from the job.</summary>
    private sealed class HeaderAttribution(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        public string? UserId => accessor.HttpContext is { } context
            ? (context.Request.Headers.TryGetValue(UserHeader, out var user) && user.ToString() is { Length: > 0 } value ? value : null)
            : AmbientRunAttributionScope.CurrentUserId;

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    /// <summary>A subject named "ada" owns the sessions that start with "ada"; a subject named "grace" those that start with "grace".</summary>
    private sealed class SessionPrefixResolver : IDataSubjectResolver
    {
        public ValueTask<DataSubjectScope> ResolveAsync(string subjectId, string tenantId, CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = [$"{subjectId}-session"], RunIds = [], ConversationIds = [] });
    }

    /// <summary>
    /// A session store that refuses the first record of every session, as it does when another request
    /// opened the same session first.
    /// </summary>
    private sealed class SessionStoreThatRefusesTheFirstRecord : ISessionStore
    {
        public ValueTask SaveAsync(SessionRecord record, CancellationToken cancellationToken = default) => default;

        public ValueTask<bool> TryCreateAsync(SessionRecord record, CancellationToken cancellationToken = default) => new(false);

        public ValueTask<bool> TryUpdateAsync(SessionRecord record, long expectedVersion, CancellationToken cancellationToken = default) => new(false);

        public ValueTask<SessionRecord?> GetAsync(string sessionId, CancellationToken cancellationToken = default) => new((SessionRecord?)null);

        public ValueTask<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default) => new(false);

        public ValueTask<IReadOnlyList<SessionRecord>> QueryAsync(SessionQuery query, CancellationToken cancellationToken = default)
            => new((IReadOnlyList<SessionRecord>)[]);
    }
}
