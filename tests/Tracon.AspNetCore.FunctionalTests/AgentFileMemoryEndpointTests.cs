using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
// Same rationale as AgentExtensionRunTests.cs: the package's Tracon.Testing.TraconTestHost and
// this project's own TraconTestHost share a name.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The three endpoints over an agent's file memory: they list, read and erase the directory of one agent of the caller's
/// tenant, never anything outside it, never a directory that can hold another agent's files, and only for an
/// administrator.
/// </summary>
/// <remarks>
/// <para>
/// Functional on purpose: the claims cross the HTTP boundary (the role, the key scope, the route and query values), the
/// DI boundary (the host's file store and audit log) and the store (the directory of the tenant and the agent). Every
/// case about the directory runs over the in-memory store and over SQLite, whose statements match the directory by
/// prefix; PostgreSQL and SQL Server run the same scenarios in the two-node project.
/// </para>
/// <para>
/// The files are written straight into the host's store under the stored path, as a run would have left them; the cases
/// about an agent that runs let the agent write them itself.
/// </para>
/// </remarks>
public sealed class AgentFileMemoryEndpointTests
{
    private const string Tenant = "default";
    private const string Agent = "acme";
    private const string ModelName = "memory-model";
    private const string Erased = "agent.file-memory.erased";

    // ---- The listing ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_listing_holds_every_file_of_the_agents_directory_in_ordinal_order_with_the_totals(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite);
        var host = memory.Host;

        await SeedAsync(host, Agent, "notes.md", "\u00E9\u20AC");
        await SeedAsync(host, Agent, "B.md", "alpha");
        await SeedAsync(host, Agent, "a-b.md", "y");
        await SeedAsync(host, Agent, "memories.md", "index");
        // The text search of the agent reads the same directory, so a file the application put there is listed too.
        await SeedAsync(host, Agent, "guide/handbook.md", "handbook");
        await SeedAsync(host, "acme-2", "other.md", "another agent");

        var listing = await ListAsync(host, Agent);

        listing.GetProperty("agentName").GetString().ShouldBe(Agent);
        listing.GetProperty("totalFiles").GetInt32().ShouldBe(5);
        listing.GetProperty("totalBytes").GetInt64().ShouldBe(5 + 5 + 1 + 5 + 8);
        Files(listing).ShouldBe(
        [
            ("B.md", 5L),
            ("a-b.md", 1L),
            ("guide/handbook.md", 8L),
            ("memories.md", 5L),
            ("notes.md", 5L),
        ]);

        var updatedAt = listing.GetProperty("files")[0].GetProperty("updatedAt");
        updatedAt.ValueKind.ShouldBe(sqlite ? JsonValueKind.String : JsonValueKind.Null, "only a store that keeps the time gives it");

        var page = await ListAsync(host, Agent, "?skip=1&take=2");
        Files(page).Select(static file => file.Path).ShouldBe(["a-b.md", "guide/handbook.md"]);
        page.GetProperty("totalFiles").GetInt32().ShouldBe(5);
        page.GetProperty("totalBytes").GetInt64().ShouldBe(24, "the totals are of the whole directory, not of the page");

        (await ListAsync(host, Agent, "?take=0")).GetProperty("files").GetArrayLength().ShouldBe(1, "a take below 1 is clamped to 1");
        (await ListAsync(host, Agent, "?take=100000")).GetProperty("files").GetArrayLength().ShouldBe(5);
        (await ListAsync(host, Agent, "?skip=-1")).GetProperty("files").GetArrayLength().ShouldBe(5);
    }

    [Fact]
    public async Task Take_is_clamped_to_five_hundred()
    {
        await using var memory = await MemoryHost.StartAsync(sqlite: false);

        for (var i = 0; i < 501; i++)
        {
            await SeedAsync(memory.Host, Agent, $"f{i:D3}.md", "x");
        }

        var page = await ListAsync(memory.Host, Agent, "?take=1000");

        page.GetProperty("files").GetArrayLength().ShouldBe(500);
        page.GetProperty("totalFiles").GetInt32().ShouldBe(501);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agent_with_no_files_lists_nothing_and_its_erasure_deletes_nothing(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite);

        var listing = await ListAsync(memory.Host, "never-was");

        listing.GetProperty("files").GetArrayLength().ShouldBe(0);
        listing.GetProperty("totalFiles").GetInt32().ShouldBe(0);
        listing.GetProperty("totalBytes").GetInt64().ShouldBe(0);
        (await EraseAsync(memory.Host, "never-was")).ShouldBe(0);
    }

    // ---- One file -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_reads_as_a_text_attachment_that_a_browser_does_not_render(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite);
        var host = memory.Host;
        const string Html = "<script>alert('memory')</script>\n\u00E7";

        await SeedAsync(host, Agent, "page.html", Html);
        await SeedAsync(host, Agent, "guide/a.md", "nested");

        using var response = await host.Client.GetAsync(File(Agent, "page.html"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.ToString().ShouldBe("text/plain; charset=utf-8");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        response.Content.Headers.ContentDisposition.FileName.ShouldBe("page.html");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        (await response.Content.ReadAsStringAsync()).ShouldBe(Html);

        using var nested = await host.Client.GetAsync(File(Agent, "guide/a.md"));
        (await nested.Content.ReadAsStringAsync()).ShouldBe("nested");
        nested.Content.Headers.ContentDisposition!.FileName.ShouldBe("a.md");

        // The SQL store keeps the letter case of a path; the in-memory store folds it, so there the name is the same file.
        string[] missingFiles = sqlite
            ? ["nope.md", "guide", "..%2F..%2Facme-2%2Fnotes.md", "PAGE.HTML", "Guide/a.md"]
            : ["nope.md", "guide", "..%2F..%2Facme-2%2Fnotes.md"];

        foreach (var missing in missingFiles)
        {
            var (status, body) = await ReadAsync(host, File(Agent, missing));

            status.ShouldBe(HttpStatusCode.NotFound, missing);
            body.ShouldContain("File memory file not found");
        }
    }

    // ---- The erasure ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Erasing_takes_the_whole_directory_of_the_agent_and_nothing_else(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite);
        var host = memory.Host;
        var tree = Tree(host);

        await SeedAsync(host, Agent, "notes.md", "secret colour: teal");
        await SeedAsync(host, Agent, "memories.md", "- notes.md");
        await SeedAsync(host, Agent, "guide/handbook.md", "handbook");
        // Names that start like the agent's, and one whose underscore is a wildcard of a LIKE pattern. A name that
        // differs only in letter case is a directory of its own on a store that keeps names, and the same directory on
        // one that folds them.
        string[] others = sqlite
            ? ["acme-2", "acme2", "a_me", "ac%e", "a[c]me", "ACME", "other"]
            : ["acme-2", "acme2", "a_me", "ac%e", "a[c]me", "other"];

        foreach (var other in others)
        {
            await SeedAsync(host, other, "notes.md", "kept " + other);
        }

        // The workspace a session of the same agent has is not its file memory.
        var workspace = SessionWorkspacePaths.AgentRoot(Tenant, "session-1", Agent);
        await SeedPathAsync(host, Agent, workspace + "/draft.md", "a draft");

        (await EraseAsync(host, Agent)).ShouldBe(3);

        (await ListAsync(host, Agent)).GetProperty("totalFiles").GetInt32().ShouldBe(0);
        (await CountAsync(tree, Tenant + "/" + Agent)).ShouldBe(0);

        foreach (var other in others)
        {
            (await CountAsync(tree, Tenant + "/" + other)).ShouldBe(1, other);
        }

        (await CountAsync(tree, workspace)).ShouldBe(1, "a session's workspace stays");

        foreach (var wildcard in new[] { "a_me", "ac%e", "a[c]me" })
        {
            await SeedAsync(host, Agent, "notes.md", "written again");

            (await EraseAsync(host, wildcard)).ShouldBe(1, wildcard);
            (await CountAsync(tree, Tenant + "/" + Agent)).ShouldBe(1, $"erasing '{wildcard}' must not match '{Agent}'");

            (await EraseAsync(host, Agent)).ShouldBe(1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_audit_entry_names_the_agent_and_the_number_of_files_and_no_file_name_or_content(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite);
        var host = memory.Host;

        await SeedAsync(host, Agent, "credit-card-of-ada.md", "4111 1111 1111 1111");
        await SeedAsync(host, Agent, "memories.md", "- credit-card-of-ada.md");

        (await EraseAsync(host, Agent)).ShouldBe(2);

        using var audit = await host.Client.GetAsync(new Uri($"/tracon/api/audit?action={Erased}", UriKind.Relative));
        var entry = (await TraconTestHost.ReadJsonAsync(audit)).EnumerateArray().ShouldHaveSingleItem();

        entry.GetProperty("entity").GetString().ShouldBe("agent:" + Agent);

        using var after = JsonDocument.Parse(entry.GetProperty("after").GetString()!);
        after.RootElement.GetProperty("agentName").GetString().ShouldBe(Agent);
        after.RootElement.GetProperty("files").GetInt32().ShouldBe(2);

        var whole = entry.GetRawText();
        whole.ShouldNotContain("credit-card");
        whole.ShouldNotContain("4111");
        whole.ShouldNotContain("memories.md");
    }

    [Fact]
    public async Task When_the_audit_entry_cannot_be_written_every_file_stays()
    {
        var audit = new SwitchableAuditLog { Fail = true };

        await using var host = await TraconTestHost.StartAsync(configureServices: services => services.AddSingleton<IAuditLog>(audit));
        await SeedAsync(host, Agent, "notes.md", "kept");

        // The test host has no exception handler, so the refusal reaches the client as the exception; a real host
        // answers 500.
        var refused = await Should.ThrowAsync<TraconException>(async () => await host.Client.DeleteAsync(Memory(Agent)));
        refused.Message.ShouldContain("was not erased");

        (await CountAsync(Tree(host), Tenant + "/" + Agent)).ShouldBe(1);

        audit.Fail = false;
        (await EraseAsync(host, Agent)).ShouldBe(1, "the refusal is not sticky");
        audit.Written.ShouldHaveSingleItem().Action.ShouldBe(Erased);
    }

    [Fact]
    public async Task An_erasure_that_fails_half_way_is_finished_by_the_next_one()
    {
        var store = new FailingDeleteStore();

        // A file store of the application, not one of Tracon's: the erasure walks it file by file.
        await using var host = await TraconTestHost.StartAsync(configureServices: services => services.AddSingleton<AgentFileStore>(store));
        await SeedAsync(host, Agent, "a.md", "1");
        await SeedAsync(host, Agent, "b.md", "2");
        await SeedAsync(host, Agent, "c.md", "3");
        store.FailOnDelete = 2;

        await Should.ThrowAsync<IOException>(async () => await host.Client.DeleteAsync(Memory(Agent)));
        (await ListAsync(host, Agent)).GetProperty("totalFiles").GetInt32().ShouldBe(2, "one file went before the failure");

        (await EraseAsync(host, Agent)).ShouldBe(2);
        (await ListAsync(host, Agent)).GetProperty("totalFiles").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task A_request_canceled_after_the_audit_entry_still_erases_every_file()
    {
        using var database = new TempSqliteDatabase("file-memory-cancel");
        using var caller = new CancellationTokenSource();
        var accessor = new HttpContextAccessor();
        var audit = new CancelingAuditLog(caller, accessor);

        await using var host = await TraconTestHost.StartAsync(
            builder => builder.UseSqlite(database.ConnectionString),
            configureServices: services =>
            {
                services.AddSingleton<IHttpContextAccessor>(accessor);
                services.AddSingleton<IAuditLog>(audit);
            });
        await SeedAsync(host, Agent, "a.md", "1");
        await SeedAsync(host, Agent, "b.md", "2");

        await Should.ThrowAsync<OperationCanceledException>(async () => await host.Client.DeleteAsync(Memory(Agent), caller.Token));

        var tree = Tree(host);
        await WaitUntil.ValueAsync(
            () => CountAsync(tree, Tenant + "/" + Agent),
            static count => count == 0,
            "the files to be erased after the caller gave up");
        audit.RequestWasAborted.ShouldBeTrue("the request has to be canceled before the delete for this to prove anything");
    }

    // ---- A deleted agent ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_memory_of_a_deleted_agent_is_listed_and_erased_and_an_agent_created_again_starts_clean(bool sqlite)
    {
        var provider = new FakeModelProvider(ModelName)
            .CallsTool("file_memory_write", new { fileName = "colour.md", content = "the favourite colour is teal" })
            .RespondsWith("Saved.")
            .EchoesUserMessage();

        await using var memory = await MemoryHost.StartAsync(sqlite, builder => builder.AddModelProvider(provider));
        var host = memory.Host;

        await CreateAgentAsync(host, "noter");
        await RunAsync(host, "noter", "first-session", "remember my colour");

        using (var deleted = await host.Client.DeleteAsync(new Uri("/tracon/api/agents/noter", UriKind.Relative)))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var listing = await ListAsync(host, "noter");
        Files(listing).Select(static file => file.Path).ShouldBe(["colour.md", "memories.md"]);
        (await ReadAsync(host, File("noter", "colour.md"))).Body.ShouldBe("the favourite colour is teal");

        (await EraseAsync(host, "noter")).ShouldBe(2);

        await CreateAgentAsync(host, "noter");
        await RunAsync(host, "noter", "second-session", "what is my colour");

        var seen = string.Join("\n", provider.Requests[^1].Messages.Select(static message => message.Text));
        seen.ShouldNotContain("memory index", Case.Insensitive, "no memory index is left for the new agent");
        seen.ShouldNotContain("teal");
        (await ListAsync(host, "noter")).GetProperty("totalFiles").GetInt32().ShouldBe(0);
    }

    // ---- What the endpoints refuse --------------------------------------------------------------------------------

    [Theory]
    [InlineData("~workspace")]
    [InlineData("~WORKSPACE")]
    [InlineData("~workspace-backup")]
    [InlineData("~wor%E2%84%AAspace")] // a Kelvin sign for the k
    [InlineData("~work%C5%BFpace")] // a long s
    [InlineData("%EF%BD%9Eworkspace")] // a full width tilde
    [InlineData("a%2Fb")]
    [InlineData("a%5Cb")]
    [InlineData("acme%20")]
    [InlineData("%20~workspace")]
    [InlineData("acme%01")]
    [InlineData("%20")]
    public async Task A_name_that_is_not_one_agents_directory_is_refused_and_nothing_is_touched(string rawName)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite: true);
        var host = memory.Host;
        var workspace = SessionWorkspacePaths.AgentRoot(Tenant, "session-1", Agent);

        await SeedAsync(host, Agent, "notes.md", "kept");
        await SeedPathAsync(host, Agent, workspace + "/draft.md", "a draft");

        // Written into the URI as is: the client must not normalize the value the server is asked to judge.
        var list = new Uri($"/tracon/api/agents/{rawName}/file-memory", UriKind.Relative);
        var read = new Uri($"/tracon/api/agents/{rawName}/file-memory/file?path=notes.md", UriKind.Relative);

        (await ReadAsync(host, list)).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadAsync(host, read)).Status.ShouldBe(HttpStatusCode.BadRequest);

        using (var erase = await host.Client.DeleteAsync(list))
        {
            erase.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await erase.Content.ReadAsStringAsync());
        }

        (await CountAsync(Tree(host), workspace)).ShouldBe(1);
        (await CountAsync(Tree(host), Tenant + "/" + Agent)).ShouldBe(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../acme-2/notes.md")]
    [InlineData("guide/../../acme-2/notes.md")]
    [InlineData("./notes.md")]
    [InlineData("..\\acme-2\\notes.md")]
    [InlineData("guide\\a.md")]
    [InlineData("/etc/passwd")]
    [InlineData("guide//a.md")]
    [InlineData("guide/")]
    [InlineData("a\u0001b.md")]
    public async Task A_path_that_leaves_the_agents_directory_is_refused(string? path)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite: true);
        var host = memory.Host;

        await SeedAsync(host, Agent, "notes.md", "own");
        await SeedAsync(host, "acme-2", "notes.md", "secret of another agent");

        var uri = path is null
            ? new Uri($"/tracon/api/agents/{Agent}/file-memory/file", UriKind.Relative)
            : File(Agent, path);

        var (status, body) = await ReadAsync(host, uri);

        status.ShouldBe(HttpStatusCode.BadRequest, path ?? "no path");
        body.ShouldContain("Invalid file memory path");
        body.ShouldNotContain("secret of another agent");
    }

    [Fact]
    public async Task A_path_longer_than_the_store_keeps_is_refused()
    {
        await using var memory = await MemoryHost.StartAsync(sqlite: false);

        var (status, _) = await ReadAsync(memory.Host, File(Agent, new string('a', 400)));

        status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_name_with_a_leading_space_has_a_directory_of_its_own(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite);
        var host = memory.Host;

        await SeedAsync(host, "lead", "notes.md", "without the space");
        await SeedAsync(host, " lead", "notes.md", "with the space");

        Files(await ListAsync(host, " lead")).ShouldBe([("notes.md", 14L)]);
        (await ReadAsync(host, File(" lead", "notes.md"))).Body.ShouldBe("with the space");
        (await EraseAsync(host, " lead")).ShouldBe(1);

        (await CountAsync(Tree(host), Tenant + "/lead")).ShouldBe(1);
        (await CountAsync(Tree(host), Tenant + "/ lead")).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_harness_agent_keeps_a_folder_per_session_and_the_erasure_takes_them_all(bool sqlite)
    {
        var provider = new FakeModelProvider(ModelName)
            .CallsTool("file_memory_write", new { fileName = "colour.md", content = "teal" })
            .RespondsWith("Saved.")
            .CallsTool("file_memory_write", new { fileName = "colour.md", content = "amber" })
            .RespondsWith("Saved.");

        await using var memory = await MemoryHost.StartAsync(sqlite, builder => builder.AddModelProvider(provider));
        var host = memory.Host;

        await CreateAgentAsync(host, "noter", harness: new HarnessSettings());
        await RunAsync(host, "noter", "s1", "remember teal");
        await RunAsync(host, "noter", "s2", "remember amber");

        var paths = Files(await ListAsync(host, "noter")).Select(static file => file.Path).ToList();
        paths.ShouldAllBe(static path => path.Contains('/'), "each session writes into a folder of its own");
        paths.Select(static path => path[..path.IndexOf('/')]).Distinct(StringComparer.Ordinal).Count().ShouldBe(2);

        (await EraseAsync(host, "noter")).ShouldBe(paths.Count);
        (await ListAsync(host, "noter")).GetProperty("totalFiles").GetInt32().ShouldBe(0);
    }

    // ---- A store that can reach a directory through several spellings ---------------------------------------------

    /// <summary>
    /// The framework's file system store over a disk that ignores letter case and Unicode form (macOS) reaches one
    /// directory under many names. A spelling no agent has, beside a directory that could be the same one, is refused. On
    /// a case-sensitive disk the names are different directories, and the answers are the same.
    /// </summary>
    [Fact]
    public async Task A_file_system_store_is_reached_only_under_the_names_it_keeps()
    {
        var root = Directory.CreateTempSubdirectory("tracon-file-memory").FullName;

        try
        {
            await using var host = await TraconTestHost.StartAsync(
                configureServices: services => services.AddSingleton<AgentFileStore>(new FileSystemAgentFileStore(root)));
            var workspace = SessionWorkspacePaths.AgentRoot(Tenant, "session-1", Agent);

            await SeedAsync(host, "stra\u00DFe", "notes.md", "the other's");
            await SeedAsync(host, "cafe\u0301", "notes.md", "decomposed");
            await SeedPathAsync(host, Agent, workspace + "/draft.md", "a draft");

            await ShouldRefuseSimilarAsync(host, "STRASSE", "'stra\u00DFe'");
            await ShouldRefuseSimilarAsync(host, "caf\u00E9", "'cafe\u0301'");

            foreach (var spelling in new[] { "~wor\u212Aspace", "~work\u017Fpace" })
            {
                (await ReadAsync(host, Memory(spelling))).Status.ShouldBe(HttpStatusCode.BadRequest, spelling);
                (await ReadAsync(host, File(spelling, "notes.md"))).Status.ShouldBe(HttpStatusCode.BadRequest, spelling);

                using var erase = await host.Client.DeleteAsync(Memory(spelling));
                erase.StatusCode.ShouldBe(HttpStatusCode.BadRequest, spelling);
            }

            (await CountAsync(Tree(host), Tenant + "/stra\u00DFe")).ShouldBe(1);
            (await CountAsync(Tree(host), Tenant + "/cafe\u0301")).ShouldBe(1);
            (await CountAsync(Tree(host), workspace)).ShouldBe(1);

            // Under the name it keeps, the directory is listed, read and erased as before.
            Files(await ListAsync(host, "stra\u00DFe")).ShouldBe([("notes.md", 11L)]);
            (await ReadAsync(host, File("stra\u00DFe", "notes.md"))).Body.ShouldBe("the other's");
            (await EraseAsync(host, "stra\u00DFe")).ShouldBe(1);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trailing_dot_is_refused_on_a_store_that_may_drop_it(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(sqlite);
        var host = memory.Host;

        await SeedAsync(host, Agent, "notes.md", "kept");

        if (!sqlite)
        {
            (await ReadAsync(host, Memory("acme."))).Status.ShouldBe(HttpStatusCode.BadRequest);
            using var erase = await host.Client.DeleteAsync(Memory("acme."));
            erase.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        else
        {
            // A SQL store keeps the dot: the name is another directory, with no files.
            (await ListAsync(host, "acme.")).GetProperty("totalFiles").GetInt32().ShouldBe(0);
            (await EraseAsync(host, "acme.")).ShouldBe(0);
        }

        (await CountAsync(Tree(host), Tenant + "/" + Agent)).ShouldBe(1);
    }

    [Fact]
    public async Task A_tenant_a_store_reads_as_another_one_reaches_none_of_its_files()
    {
        // A store that drops a trailing dot, as a Windows disk does: 'tenant-a.' would open tenant-a's directory.
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }),
            configureServices: static services => services.AddSingleton<AgentFileStore>(new DotDroppingStore()));
        await SeedAsync(host, Agent, "notes.md", "memory of tenant a", tenant: "tenant-a");

        await ShouldRefuseSimilarAsync(host, Agent, "tenant's name", tenant: "tenant-a.");

        (await ListAsync(host, Agent, tenant: "tenant-a")).GetProperty("totalFiles").GetInt32().ShouldBe(1);
    }

    // ---- A directory the store keeps under another spelling ------------------------------------------------------

    [Theory]
    [InlineData("AGENT0", "agent0")]
    [InlineData("Support", "support")]
    public async Task A_directory_the_store_keeps_in_another_letter_case_is_the_agents(string directory, string agent)
    {
        await using var host = await TraconTestHost.StartAsync(
            builder => builder.AddAgent(TestData.Definition(agent)),
            configureServices: AddFoldingStore);
        await SeedPathAsync(host, agent, Tenant + "/" + directory + "/notes.md", "kept in another case");

        Files(await ListAsync(host, agent)).ShouldBe([("notes.md", 20L)]);
        (await ReadAsync(host, File(agent, "notes.md"))).Body.ShouldBe("kept in another case");
        (await EraseAsync(host, agent)).ShouldBe(1);
        (await CountAsync(Tree(host), Tenant + "/" + agent)).ShouldBe(0);
    }

    [Fact]
    public async Task Every_agent_of_a_folding_store_is_erased_whatever_letter_case_the_store_lists()
    {
        // Two casings of one directory: the store lists one of them, not always the agent's.
        await using var host = await TraconTestHost.StartAsync(static builder =>
        {
            for (var i = 0; i < 30; i++)
            {
                builder.AddAgent(TestData.Definition($"agent{i}"));
            }
        },
        configureServices: AddFoldingStore);

        for (var i = 0; i < 30; i++)
        {
            await SeedPathAsync(host, $"agent{i}", $"{Tenant}/AGENT{i}/a.md", "one");
            await SeedPathAsync(host, $"agent{i}", $"{Tenant}/agent{i}/b.md", "two");
        }

        for (var i = 0; i < 30; i++)
        {
            (await ListAsync(host, $"agent{i}")).GetProperty("totalFiles").GetInt32().ShouldBe(2, $"agent{i}");
            (await EraseAsync(host, $"agent{i}")).ShouldBe(2, $"agent{i}");
            (await ListAsync(host, $"agent{i}")).GetProperty("totalFiles").GetInt32().ShouldBe(0);
        }
    }

    [Fact]
    public async Task A_tenant_directory_in_another_letter_case_is_the_tenants()
    {
        await using var host = await TraconTestHost.StartAsync(static builder => builder.UseTenancy(static options =>
        {
            options.Enabled = true;
            options.AllowHeaderResolution = true;
        }),
        configureServices: AddFoldingStore);
        await SeedPathAsync(host, Agent, "Acme-Corp/" + Agent + "/notes.md", "kept", tenant: "acme-corp");

        Files(await ListAsync(host, Agent, tenant: "acme-corp")).ShouldBe([("notes.md", 4L)]);
        (await EraseAsync(host, Agent, tenant: "acme-corp")).ShouldBe(1);
    }

    [Fact]
    public async Task A_similar_directory_of_a_name_no_agent_has_is_refused_and_named()
    {
        await using var host = await TraconTestHost.StartAsync(configureServices: AddFoldingStore);
        await SeedPathAsync(host, "NOTER", Tenant + "/NOTER/a.md", "whose is this");
        // A deleted agent asked for by its own name is still managed.
        await SeedAsync(host, "gone", "a.md", "left behind");

        await ShouldRefuseSimilarAsync(host, "noter", "'NOTER'", agentExists: false);

        (await CountAsync(Tree(host), Tenant + "/NOTER")).ShouldBe(1);
        (await ErasureEntriesAsync(host)).ShouldBe(0);
        (await EraseAsync(host, "gone")).ShouldBe(1);
    }

    [Fact]
    public async Task A_case_sensitive_store_is_never_answered_empty_beside_a_similar_directory()
    {
        // A file store of the application that keeps letter case, like a Linux disk: the agent's own path is empty.
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder.AddAgent(TestData.Definition("support")),
            configureServices: static services => services.AddSingleton<AgentFileStore>(new CaseSensitiveStore()));
        await SeedPathAsync(host, "Support", Tenant + "/Support/notes.md", "kept");

        await ShouldRefuseSimilarAsync(host, "support", "'Support'", agentExists: true);

        (await CountAsync(Tree(host), Tenant + "/Support")).ShouldBe(1);
        (await ErasureEntriesAsync(host)).ShouldBe(0);
    }

    // ---- Two agents never write one directory ---------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_agents_whose_names_differ_only_in_letter_case_keep_a_memory_of_their_own(bool sqlite)
    {
        // The store Tracon registers itself, and a SQL one: neither reads a directory under another letter case.
        using var database = sqlite ? new TempSqliteDatabase("agent-file-memory-case") : null;
        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            if (database is not null)
            {
                builder.UseSqlite(database.ConnectionString);
            }

            builder.AddAgent(TestData.Definition("acme"));
            builder.AddAgent(TestData.Definition("ACME"));
        });

        await SeedAsync(host, "acme", "notes.md", "lower case's");
        await SeedAsync(host, "ACME", "notes.md", "upper case's own");

        (await ReadAsync(host, File("acme", "notes.md"))).Body.ShouldBe("lower case's");
        (await ReadAsync(host, File("ACME", "notes.md"))).Body.ShouldBe("upper case's own");
        (await EraseAsync(host, "ACME")).ShouldBe(1);
        (await CountAsync(Tree(host), Tenant + "/acme")).ShouldBe(1);
    }

    [Theory]
    [InlineData("support/v2")]
    [InlineData("support\\v2")]
    [InlineData("support ")]
    [InlineData("~wor\u212Aspace")]
    public async Task An_agent_whose_name_is_not_a_directory_of_its_own_gets_no_file_memory(string name)
    {
        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder.AddAgent(TestData.Definition("plain/v2"));
            builder.AddAgent(TestData.Definition(name) with { Memory = new MemorySettings { EnableFileMemory = true } });
            builder.AddAgent(TestData.Definition(name + "x/y") with { Memory = new MemorySettings { EnableTextSearch = true } });
        });
        var catalog = host.Services.GetRequiredService<IAgentCatalog>();

        // Without file memory and text search the name is nobody's directory, so it stays valid.
        (await catalog.ResolveAsync("plain/v2")).ShouldNotBeNull();
        var refused = await Should.ThrowAsync<TraconCompilationException>(async () => await catalog.ResolveAsync(name));
        refused.Message.ShouldContain("Rename the agent", Case.Sensitive);
        await Should.ThrowAsync<TraconCompilationException>(async () => await catalog.ResolveAsync(name + "x/y"));

        // A definition an administrator saves is told so when it is saved.
        using var saved = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents", UriKind.Relative),
            new AgentDefinitionRequest
            {
                Name = "stored" + name,
                Instructions = "Keep notes.",
                Model = new ModelBinding { Provider = ModelName, Model = "notes-1" },
                Memory = new MemorySettings { EnableFileMemory = true },
            });
        saved.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await saved.Content.ReadAsStringAsync());
    }

    // ---- A directory that can hold another agent's files ----------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_name_that_differs_only_in_letter_case_is_refused_on_a_store_that_folds_it(bool sqlite, bool bothInCatalog)
    {
        await using var memory = await MemoryHost.StartAsync(
            sqlite,
            builder =>
            {
                builder.AddAgent(TestData.Definition(Agent));

                if (bothInCatalog)
                {
                    builder.AddAgent(TestData.Definition("ACME"));
                }
            });
        var host = memory.Host;

        await SeedAsync(host, Agent, "notes.md", "lower case's");

        if (!sqlite)
        {
            // This store folds the letter case: 'ACME' is the directory of 'acme'.
            await ShouldRefuseAsync(host, "ACME", "'acme'");

            if (bothInCatalog)
            {
                await ShouldRefuseAsync(host, Agent, "'ACME'");
            }

            (await CountAsync(Tree(host), Tenant + "/" + Agent)).ShouldBe(1);
            (await ErasureEntriesAsync(host)).ShouldBe(0);
            return;
        }

        (await ListAsync(host, "ACME")).GetProperty("totalFiles").GetInt32().ShouldBe(0);
        (await ReadAsync(host, File("ACME", "notes.md"))).Status.ShouldBe(HttpStatusCode.NotFound);
        (await EraseAsync(host, "ACME")).ShouldBe(0);
        (await CountAsync(Tree(host), Tenant + "/" + Agent)).ShouldBe(1);
        (await EraseAsync(host, Agent)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false, "support/v2", true)]
    [InlineData(true, "support/v2", true)]
    [InlineData(false, "support\\v2", true)]
    [InlineData(true, "support\\v2", false)]
    [InlineData(false, "SUPPORT/v2", true)]
    [InlineData(true, "SUPPORT/v2", false)]
    [InlineData(false, "/support", true)]
    [InlineData(true, "/support", false)]
    public async Task An_agent_whose_memory_lies_in_the_requested_directory_refuses_it(bool sqlite, string other, bool refused)
    {
        // 'support' itself is not in the catalog: the rule holds for a deleted agent's name too.
        await using var memory = await MemoryHost.StartAsync(sqlite, builder => builder.AddAgent(TestData.Definition(other)));
        var host = memory.Host;

        await SeedAsync(host, "support", "notes.md", "support's");
        await SeedAsync(host, other, "other.md", "the other agent's");
        var before = await CountAsync(Tree(host), Tenant + "/support");

        if (refused)
        {
            await ShouldRefuseAsync(host, "support", $"'{other}'");
            (await CountAsync(Tree(host), Tenant + "/support")).ShouldBe(before);
            (await ErasureEntriesAsync(host)).ShouldBe(0);
            return;
        }

        Files(await ListAsync(host, "support")).Select(static file => file.Path).ShouldBe(["notes.md"]);
        (await ReadAsync(host, File("support", "notes.md"))).Body.ShouldBe("support's");
        (await EraseAsync(host, "support")).ShouldBe(1);
        (await CountAsync(Tree(host), Tenant + "/" + other)).ShouldBe(1);
    }

    [Fact]
    public async Task A_catalog_the_application_replaced_is_asked_too()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureServices: static services => services.AddSingleton<IAgentCatalog>(new ListingCatalog("support/v2")));
        await SeedAsync(host, "support", "notes.md", "kept");

        await ShouldRefuseAsync(host, "support", "'support/v2'");

        (await CountAsync(Tree(host), Tenant + "/support")).ShouldBe(1);
    }

    [Fact]
    public async Task When_an_agent_source_cannot_be_read_nothing_is_read_or_erased()
    {
        // The catalog's own listing leaves a failing source out and goes on, so an agent could be missed.
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder.AddAgentSource(new FailingAgentSource()));
        await SeedAsync(host, Agent, "notes.md", "kept");

        foreach (var (method, uri) in Operations())
        {
            using var request = new HttpRequestMessage(method, uri);
            using var response = await host.Client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, $"{method} {uri}: {body}");
            body.ShouldContain("Agent catalog could not be read");
            body.ShouldNotContain("source is down", Case.Insensitive, "the failure's own message stays in the log");
        }

        (await CountAsync(Tree(host), Tenant + "/" + Agent)).ShouldBe(1);
        (await ErasureEntriesAsync(host)).ShouldBe(0);
    }

    // ---- Tenants --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_tenants_memory_of_the_same_agent_is_never_listed_read_or_erased(bool sqlite)
    {
        await using var memory = await MemoryHost.StartAsync(
            sqlite,
            static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }));
        var host = memory.Host;

        await SeedAsync(host, Agent, "notes.md", "memory of tenant a", tenant: "tenant-a");
        await SeedAsync(host, Agent, "notes.md", "memory of tenant b", tenant: "tenant-b");
        await SeedAsync(host, Agent, "b-only.md", "also b", tenant: "tenant-b");

        Files(await ListAsync(host, Agent, tenant: "tenant-a")).Select(static file => file.Path).ShouldBe(["notes.md"]);
        (await ReadAsync(host, File(Agent, "notes.md"), tenant: "tenant-a")).Body.ShouldBe("memory of tenant a");
        (await ReadAsync(host, File(Agent, "b-only.md"), tenant: "tenant-a")).Status.ShouldBe(HttpStatusCode.NotFound);

        // Another letter case of a tenant is that tenant, never a second directory beside it.
        Files(await ListAsync(host, Agent, tenant: "TENANT-B")).Count.ShouldBe(2);
        (await ReadAsync(host, File(Agent, "notes.md"), tenant: "Tenant-B")).Body.ShouldBe("memory of tenant b");

        (await EraseAsync(host, Agent, tenant: "tenant-a")).ShouldBe(1);
        (await ListAsync(host, Agent, tenant: "tenant-b")).GetProperty("totalFiles").GetInt32().ShouldBe(2);
        (await EraseAsync(host, Agent, tenant: "TENANT-B")).ShouldBe(2);
        (await ListAsync(host, Agent, tenant: "tenant-b")).GetProperty("totalFiles").GetInt32().ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tenant_the_application_names_in_another_letter_case_is_listed_and_erased_where_the_agent_wrote(bool sqlite)
    {
        var provider = new FakeModelProvider(ModelName)
            .CallsTool("file_memory_write", new { fileName = "colour.md", content = "teal" })
            .RespondsWith("Saved.");

        await using var memory = await MemoryHost.StartAsync(
            sqlite,
            builder => builder.AddModelProvider(provider),
            // The application's own tenant context, which does not fold the letter case.
            static services => services.AddSingleton<ITenantContext>(new AsWrittenTenant("Acme-Corp")));
        var host = memory.Host;

        await CreateAgentAsync(host, "noter");
        await RunAsync(host, "noter", "s1", "remember my colour");

        Files(await ListAsync(host, "noter")).Select(static file => file.Path).ShouldBe(["colour.md", "memories.md"]);
        (await ReadAsync(host, File("noter", "colour.md"))).Body.ShouldBe("teal");
        (await EraseAsync(host, "noter")).ShouldBe(2);
        (await ListAsync(host, "noter")).GetProperty("totalFiles").GetInt32().ShouldBe(0);
    }

    // ---- Who may call --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Only_an_administrator_reaches_the_three_endpoints()
    {
        await using var host = await TraconTestHost.StartAsync(configureServices: static services =>
        {
            services
                .AddAuthentication(EndpointAuthorizationMatrixTests.RoleHeaderAuthenticationHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, EndpointAuthorizationMatrixTests.RoleHeaderAuthenticationHandler>(
                    EndpointAuthorizationMatrixTests.RoleHeaderAuthenticationHandler.SchemeName,
                    configureOptions: null);
            services.AddAuthorizationBuilder()
                .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireRole("reader", "operator", "admin"))
                .AddPolicy(TraconPolicies.Operator, static policy => policy.RequireRole("operator", "admin"))
                .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireRole("admin"));
        });
        await SeedAsync(host, Agent, "notes.md", "kept");

        foreach (var (method, uri) in Operations())
        {
            foreach (var role in new[] { "reader", "operator" })
            {
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.Add(EndpointAuthorizationMatrixTests.RoleHeader, role);
                using var refused = await host.Client.SendAsync(request);

                refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, $"{method} {uri} as {role}");
            }
        }

        (await CountAsync(Tree(host), Tenant + "/" + Agent)).ShouldBe(1);

        foreach (var (method, uri) in Operations())
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Add(EndpointAuthorizationMatrixTests.RoleHeader, "admin");
            using var allowed = await host.Client.SendAsync(request);

            allowed.StatusCode.ShouldBe(HttpStatusCode.OK, $"{method} {uri}");
        }
    }

    [Fact]
    public async Task A_key_needs_AgentsAdmin_for_each_of_the_three()
    {
        await using var host = await TraconTestHost.StartAsync();
        await SeedAsync(host, Agent, "notes.md", "kept");

        // The strongest wrong key: every scope but the one the endpoints ask for.
        var narrow = (await ApiKeyEndpointTests.CreateKeyAsync(
            host,
            "all-but-agents-admin",
            [.. Enum.GetValues<ApiKeyScope>().Where(static scope => scope != ApiKeyScope.AgentsAdmin).Select(static scope => scope.ToString())])).PlaintextKey;
        var admin = (await ApiKeyEndpointTests.CreateKeyAsync(host, "admin", "AgentsAdmin")).PlaintextKey;

        foreach (var (method, uri) in Operations())
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", narrow);
            using var refused = await host.Client.SendAsync(request);

            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, $"{method} {uri}");
        }

        foreach (var (method, uri) in Operations())
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
            using var allowed = await host.Client.SendAsync(request);

            allowed.StatusCode.ShouldBe(HttpStatusCode.OK, $"{method} {uri}");
        }
    }

    // ---- Content protection --------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_the_protection_key_the_listing_and_the_erasure_work_and_a_read_names_the_cause()
    {
        using var database = new TempSqliteDatabase("file-memory-protected");
        await SeedProtectedAsync(database, [("a.md", "protected text"), ("b.md", "more")]);

        await using var host = await StartProtectedAsync(database, keyId: "k2");

        var listing = await ListAsync(host, Agent);
        Files(listing).ShouldBe([("a.md", 14L), ("b.md", 4L)]);

        var (status, body) = await ReadAsync(host, File(Agent, "a.md"));
        status.ShouldBe(HttpStatusCode.InternalServerError);
        body.ShouldContain("File memory could not be read");
        body.ShouldNotContain("ProtectionKeys", Case.Insensitive, "the answer names no configuration key");
        host.Logs.Entries.ShouldContain(static entry => entry.Contains("k1", StringComparison.Ordinal), "the log names the key");

        (await EraseAsync(host, Agent)).ShouldBe(2);
        (await ListAsync(host, Agent)).GetProperty("totalFiles").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task A_file_written_before_sizes_were_kept_is_erased_without_its_key_and_the_listing_names_the_cause()
    {
        using var database = new TempSqliteDatabase("file-memory-unsized");
        await SeedProtectedAsync(database, [("a.md", "protected text")]);

        await using (var connection = new SqliteConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE tracon_agent_files SET content_bytes = NULL";
            (await command.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        await using var host = await StartProtectedAsync(database, keyId: "k2");

        // The size of such a file is read from its text, which needs the key.
        var (status, body) = await ReadAsync(host, Memory(Agent));
        status.ShouldBe(HttpStatusCode.InternalServerError);
        body.ShouldContain("File memory could not be read");

        (await EraseAsync(host, Agent)).ShouldBe(1);
        (await ListAsync(host, Agent)).GetProperty("totalFiles").GetInt32().ShouldBe(0);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------

    private static async Task SeedProtectedAsync(TempSqliteDatabase database, (string Path, string Content)[] files)
    {
        await using var host = await StartProtectedAsync(database, keyId: "k1");

        foreach (var (path, content) in files)
        {
            await SeedAsync(host, Agent, path, content);
        }
    }

    /// <summary>A SQLite host whose content protection holds the one key named <paramref name="keyId"/>.</summary>
    private static Task<TraconTestHost> StartProtectedAsync(TempSqliteDatabase database, string keyId)
    {
        var key = Convert.ToBase64String(Encoding.ASCII.GetBytes(keyId.PadRight(32, 'x')));

        return TraconTestHost.StartAsync(
            builder => builder
                .UseSqlite(database.ConnectionString)
                .AddContentProtection(options =>
                {
                    options.Enabled = true;
                    options.ActiveKeyId = keyId;
                    options.Keys[keyId] = "ProtectionKeys:" + keyId;
                }),
            configureServices: services => services.AddSingleton<IConfiguration>(
                new ConfigurationBuilder().AddInMemoryCollection([new("ProtectionKeys:" + keyId, key)]).Build()));
    }

    private static IEnumerable<(HttpMethod Method, Uri Uri)> Operations()
    {
        yield return (HttpMethod.Get, Memory(Agent));
        yield return (HttpMethod.Get, File(Agent, "notes.md"));
        yield return (HttpMethod.Delete, Memory(Agent));
    }

    private static Uri Memory(string agent, string query = "")
        => new($"/tracon/api/agents/{Uri.EscapeDataString(agent)}/file-memory{query}", UriKind.Relative);

    private static Uri File(string agent, string path)
        => new($"/tracon/api/agents/{Uri.EscapeDataString(agent)}/file-memory/file?path={Uri.EscapeDataString(path)}", UriKind.Relative);

    private static async Task<JsonElement> ListAsync(TraconTestHost host, string agent, string query = "", string? tenant = null)
    {
        var (status, body) = await ReadAsync(host, Memory(agent, query), tenant);

        status.ShouldBe(HttpStatusCode.OK, body);

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static List<(string Path, long Bytes)> Files(JsonElement listing)
        => [.. listing.GetProperty("files").EnumerateArray().Select(static file => (
            file.GetProperty("path").GetString()!,
            file.GetProperty("bytes").GetInt64()))];

    private static async Task<(HttpStatusCode Status, string Body)> ReadAsync(TraconTestHost host, Uri uri, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        using var response = await host.Client.SendAsync(request);

        return (response.StatusCode, Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()));
    }

    private static async Task<int> EraseAsync(TraconTestHost host, string agent, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, Memory(agent));

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        using var response = await host.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        return JsonDocument.Parse(body).RootElement.GetProperty("deletedFiles").GetInt32();
    }

    private static IAgentFileTree Tree(TraconTestHost host)
        => AgentFileTreeResolver.Resolve(host.Services.GetRequiredService<AgentFileStore>());

    private static async Task<int> CountAsync(IAgentFileTree tree, string directory)
        => await tree.CountAsync(Tenant, directory, CancellationToken.None);

    /// <summary>Writes a file into the agent's file memory, as a run of the agent would have.</summary>
    private static Task SeedAsync(TraconTestHost host, string agent, string path, string content, string tenant = Tenant)
        => SeedPathAsync(host, agent, tenant + "/" + agent + "/" + path, content, tenant);

    /// <summary>Writes a file under a stored path inside a run of one agent of one tenant.</summary>
    private static async Task SeedPathAsync(TraconTestHost host, string agent, string storedPath, string content, string tenant = Tenant)
    {
        using var scope = AmbientTenantScope.Begin(tenant);
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = agent, TenantId = tenant });

        try
        {
            await host.Services.GetRequiredService<AgentFileStore>().WriteAsync(storedPath, content);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    /// <summary>Asks the three endpoints for one name and expects each to refuse it, naming the other agent.</summary>
    private static async Task ShouldRefuseAsync(TraconTestHost host, string name, string namedAgent)
    {
        foreach (var (method, uri) in new[] { (HttpMethod.Get, Memory(name)), (HttpMethod.Get, File(name, "notes.md")), (HttpMethod.Delete, Memory(name)) })
        {
            using var request = new HttpRequestMessage(method, uri);
            using var response = await host.Client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.ShouldBe(HttpStatusCode.Conflict, $"{method} {uri}: {body}");
            var problem = JsonDocument.Parse(body).RootElement;
            problem.GetProperty("title").GetString().ShouldBe("File memory is shared with another agent");
            problem.GetProperty("detail").GetString()!.ShouldContain(namedAgent);
        }
    }

    /// <summary>Expects the three endpoints to refuse a name whose directory the store keeps under another spelling.</summary>
    private static async Task ShouldRefuseSimilarAsync(TraconTestHost host, string name, string named, string? tenant = null, bool? agentExists = null)
    {
        foreach (var (method, uri) in new[] { (HttpMethod.Get, Memory(name)), (HttpMethod.Get, File(name, "notes.md")), (HttpMethod.Delete, Memory(name)) })
        {
            using var request = new HttpRequestMessage(method, uri);

            if (tenant is not null)
            {
                request.Headers.Add("X-Tracon-Tenant", tenant);
            }

            using var response = await host.Client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.ShouldBe(HttpStatusCode.Conflict, $"{method} {uri}: {body}");
            var problem = JsonDocument.Parse(body).RootElement;
            problem.GetProperty("title").GetString().ShouldBe("File memory is kept under another spelling");
            var detail = problem.GetProperty("detail").GetString()!;
            detail.ShouldContain(named);

            // The remedy fits the caller: an agent that is there already is not told to be created.
            if (agentExists is { } exists)
            {
                detail.Contains("create that agent", StringComparison.Ordinal).ShouldBe(!exists, detail);
            }
        }
    }

    private static void AddFoldingStore(IServiceCollection services)
        => services.AddSingleton<AgentFileStore>(new InMemoryAgentFileStore());

    private static async Task<int> ErasureEntriesAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery { Action = Erased })).Count;

    private static async Task CreateAgentAsync(TraconTestHost host, string name, HarnessSettings? harness = null)
    {
        using var created = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents", UriKind.Relative),
            new AgentDefinitionRequest
            {
                Name = name,
                Instructions = "Keep notes.",
                Model = new ModelBinding { Provider = ModelName, Model = "notes-1" },
                Memory = new MemorySettings { EnableFileMemory = true },
                Harness = harness,
            });

        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    private static async Task RunAsync(TraconTestHost host, string agent, string sessionId, string message)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/agents/{agent}/run", UriKind.Relative),
            new AgentRunRequest { Message = message, SessionId = sessionId });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldNotContain("event: error");
    }

    /// <summary>
    /// A host over a SQLite database of its own, or over a file store the application brings: the Agent Framework's
    /// in-memory one, which reads one directory under every letter case of its name, as many disks do.
    /// </summary>
    private sealed class MemoryHost(TraconTestHost host, TempSqliteDatabase? database) : IAsyncDisposable
    {
        public TraconTestHost Host => host;

        public static async Task<MemoryHost> StartAsync(
            bool sqlite,
            Action<ITraconBuilder>? configureTracon = null,
            Action<IServiceCollection>? configureServices = null)
        {
            var database = sqlite ? new TempSqliteDatabase("agent-file-memory") : null;
            var host = await TraconTestHost.StartAsync(
                builder =>
                {
                    if (database is not null)
                    {
                        builder.UseSqlite(database.ConnectionString);
                    }

                    configureTracon?.Invoke(builder);
                },
                configureServices: services =>
                {
                    if (database is null)
                    {
                        AddFoldingStore(services);
                    }

                    configureServices?.Invoke(services);
                });

            return new MemoryHost(host, database);
        }

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            database?.Dispose();
        }
    }

    /// <summary>An agent source whose listing fails.</summary>
    private sealed class FailingAgentSource : IAgentSource
    {
        public string Name => "failing";

        public int Priority => 10_000;

        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The source is down.");

        public ValueTask<AIAgent?> ResolveAsync(string agentName, string? culture = null, CancellationToken cancellationToken = default)
            => new((AIAgent?)null);
    }

    /// <summary>An application's own catalog, which holds one agent no source holds.</summary>
    private sealed class ListingCatalog(string agentName) : IAgentCatalog
    {
        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new([new AgentDescriptor { Name = agentName, Origin = AgentDefinitionOrigin.Custom, SourceName = "application" }]);

        public ValueTask<AIAgent?> ResolveAsync(string agentName, AgentResolveOptions? options = null, CancellationToken cancellationToken = default)
            => new((AIAgent?)null);
    }

    /// <summary>A tenant context of an application that returns its tenant as written.</summary>
    private sealed class AsWrittenTenant(string tenantId) : ITenantContext
    {
        public string TenantId => tenantId;
    }

    /// <summary>An audit log that records what it is given and refuses every write while <see cref="Fail"/> is set.</summary>
    private sealed class SwitchableAuditLog : IAuditLog
    {
        private readonly Lock _gate = new();
        private readonly List<AuditEntry> _written = [];

        public bool Fail { get; set; }

        public IReadOnlyList<AuditEntry> Written
        {
            get
            {
                lock (_gate)
                {
                    return [.. _written];
                }
            }
        }

        public ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("The audit store is down.");
            }

            lock (_gate)
            {
                _written.Add(entry);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => new(Written);

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>An audit log that makes the caller give up once it has taken the erasure's entry.</summary>
    private sealed class CancelingAuditLog(CancellationTokenSource caller, IHttpContextAccessor accessor) : IAuditLog
    {
        public bool RequestWasAborted { get; private set; }

        public async ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (!string.Equals(entry.Action, Erased, StringComparison.Ordinal))
            {
                return;
            }

            var request = accessor.HttpContext!;
            await caller.CancelAsync();

            await WaitUntil.TrueAsync(
                () => request.RequestAborted.IsCancellationRequested,
                "the server to see that the caller gave up",
                cancellationToken: CancellationToken.None);
            RequestWasAborted = true;
        }

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => new(Array.Empty<AuditEntry>());

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>A file store that drops the dots at the end of each segment of a path, as a Windows disk does.</summary>
    private sealed class DotDroppingStore : AgentFileStore
    {
        private readonly InMemoryAgentFileStore _inner = new();

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(Drop(path), cancellationToken);

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(Drop(path), content, cancellationToken);

        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(Drop(path), cancellationToken);

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
            => _inner.FileExistsAsync(Drop(path), cancellationToken);

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
            => _inner.ListChildrenAsync(Drop(directory), cancellationToken);

        public override Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
            => _inner.SearchAsync(Drop(directory), regexPattern, globPattern, recursive, cancellationToken);

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
            => _inner.CreateDirectoryAsync(Drop(path), cancellationToken);

        private static string Drop(string path) => string.Join('/', path.Split('/').Select(static segment => segment.TrimEnd('.')));
    }

    /// <summary>A file store that keeps the letter case of a path, as a Linux disk does.</summary>
    private sealed class CaseSensitiveStore : AgentFileStore
    {
        private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.Ordinal);

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
        {
            _files[path] = content;
            return Task.CompletedTask;
        }

        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(_files.GetValueOrDefault(path));

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(_files.TryRemove(path, out _));

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(_files.ContainsKey(path));

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
        {
            var prefix = directory.Length == 0 ? string.Empty : directory + "/";
            IReadOnlyList<FileStoreEntry> entries =
            [
                .. _files.Keys
                    .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(key => key[prefix.Length..])
                    .Select(static rest => rest.Split('/', 2))
                    .Select(static parts => (Name: parts[0], Type: parts.Length == 2 ? "directory" : "file"))
                    .Distinct()
                    .Select(static child => new FileStoreEntry(child.Name, child.Type)),
            ];

            return Task.FromResult(entries);
        }

        public override Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSearchResult>>([]);

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>An application's own file store: the in-memory one, whose n-th delete fails once.</summary>
    private sealed class FailingDeleteStore : AgentFileStore
    {
        private readonly InMemoryAgentFileStore _inner = new();
        private int _deletes;

        public int FailOnDelete { get; set; }

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _deletes) == FailOnDelete
                ? throw new IOException("The disk refused the delete.")
                : _inner.DeleteAsync(path, cancellationToken);

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(path, content, cancellationToken);

        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(path, cancellationToken);

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
            => _inner.FileExistsAsync(path, cancellationToken);

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
            => _inner.ListChildrenAsync(directory, cancellationToken);

        public override Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
            => _inner.SearchAsync(directory, regexPattern, globPattern, recursive, cancellationToken);

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
            => _inner.CreateDirectoryAsync(path, cancellationToken);
    }
}
