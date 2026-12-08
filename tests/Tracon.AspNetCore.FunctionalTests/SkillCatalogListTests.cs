using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The skill list and the skill read answer with the catalog a run resolves: skills
/// registered in code, the calling tenant's stored skills and the skills under the
/// skill roots, one entry per name, each with the source it was taken from.
/// </summary>
/// <remarks>
/// Every case goes through HTTP, the dependency container and a real skill root on
/// disk, read by Microsoft Agent Framework's own file source; that is the path the
/// console's skill pickers take.
/// </remarks>
public sealed class SkillCatalogListTests : IDisposable
{
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string DiskSkill = "a-disk";
    private const string CodeSkill = "b-code";
    private const string StoredSkill = "ab-stored";

    private static readonly Uri Skills = new("/tracon/api/skills", UriKind.Relative);

    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("tracon-skill-list-");

    [Fact]
    public async Task The_list_carries_code_stored_and_disk_skills_once_each_in_ordinal_order()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "A skill read from disk.");

        await using var host = await StartAsync([root], builder => builder.AddSkill(Code(CodeSkill)));
        await SaveAsync(host, "default", StoredSkill);

        // A stored copy under a name taken in code never runs, so the list does not show it.
        await SaveAsync(host, "default", CodeSkill, description: "STORED-COPY-0f3e never runs.");

        var skills = await ListAsync(host);

        // Ordinal order puts "a-disk" before "ab-stored"; a culture comparison ignores the
        // hyphen and would not.
        Names(skills).ShouldBe([DiskSkill, StoredSkill, CodeSkill]);
        OriginOf(skills, DiskSkill).ShouldBe("Disk");
        OriginOf(skills, StoredSkill).ShouldBe("Database");
        OriginOf(skills, CodeSkill).ShouldBe("Code");
        skills.ToString().ShouldNotContain("STORED-COPY-0f3e", Case.Sensitive);
    }

    [Fact]
    public async Task A_disk_entry_carries_what_the_run_is_given()
    {
        var root = Root("one");
        var skill = WriteSkill(root, DiskSkill, "A skill read from disk.", body: "DISK-BODY-41aa: follow the guide.");
        File.WriteAllText(
            Path.Combine(skill, "SKILL.md"),
            $"---\nname: {DiskSkill}\ndescription: A skill read from disk.\nlicense: MIT\ncompatibility: Any host.\n" +
            "allowed-tools: Read\nmetadata:\n  owner: platform\n---\nDISK-BODY-41aa: follow the guide.\n");
        Directory.CreateDirectory(Path.Combine(skill, "scripts"));
        Directory.CreateDirectory(Path.Combine(skill, "references"));
        File.WriteAllText(Path.Combine(skill, "scripts", "hello.sh"), "echo DISK-SCRIPT-9c2d\n");
        File.WriteAllText(Path.Combine(skill, "references", "guide.md"), "DISK-RESOURCE-5e7b");

        await using var host = await StartAsync([root]);

        var entry = EntryOf(await ListAsync(host), DiskSkill);

        entry.GetProperty("origin").GetString().ShouldBe("Disk");
        entry.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        entry.GetProperty("tenantId").GetString().ShouldBe(string.Empty);
        entry.GetProperty("description").GetString().ShouldBe("A skill read from disk.");
        entry.GetProperty("instructions").GetString().ShouldNotBeNull().ShouldContain("DISK-BODY-41aa", Case.Sensitive);
        entry.GetProperty("license").GetString().ShouldBe("MIT");
        entry.GetProperty("compatibility").GetString().ShouldBe("Any host.");
        entry.GetProperty("allowedTools").GetString().ShouldBe("Read");
        entry.GetProperty("metadata").GetProperty("owner").GetString().ShouldBe("platform");
        entry.GetProperty("version").GetInt32().ShouldBe(1);
        entry.GetProperty("id").GetGuid().ShouldBe(Guid.Empty);

        var script = entry.GetProperty("scripts").EnumerateArray().ShouldHaveSingleItem();
        script.GetProperty("name").GetString().ShouldBe("scripts/hello.sh");
        script.GetProperty("extension").GetString().ShouldBe("sh");
        script.GetProperty("content").GetString().ShouldBe("echo DISK-SCRIPT-9c2d\n");
        script.GetProperty("parametersSchema").GetString().ShouldNotBeNullOrEmpty();
        script.GetProperty("contentHash").GetString().ShouldNotBeNullOrEmpty();

        var resource = entry.GetProperty("resources").EnumerateArray().ShouldHaveSingleItem();
        resource.GetProperty("name").GetString().ShouldBe("references/guide.md");
        resource.GetProperty("content").GetString().ShouldBe("DISK-RESOURCE-5e7b");
    }

    [Fact]
    public async Task A_stored_skill_takes_the_place_of_a_disk_skill_with_its_name()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "DISK-DESCRIPTION-77ad");

        await using var host = await StartAsync([root]);
        await SaveAsync(host, "default", DiskSkill, description: "STORED-DESCRIPTION-77ad");

        var entry = EntryOf(await ListAsync(host), DiskSkill);
        entry.GetProperty("origin").GetString().ShouldBe("Database");
        entry.GetProperty("description").GetString().ShouldBe("STORED-DESCRIPTION-77ad");
        (await ListAsync(host)).GetArrayLength().ShouldBe(1);
    }

    /// <summary>
    /// A disabled record still owns its name. The list shows the record, switched off, and
    /// not the disk skill behind it; a run that names the skill is offered neither, so the
    /// list and the run say the same thing.
    /// </summary>
    [Fact]
    public async Task A_disabled_record_hides_the_disk_skill_in_the_list_and_in_the_run()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "DISK-OFFERED-2b6e");
        var provider = new FakeModelProvider("list-model").RespondsWith("done");

        await using var host = await StartAsync([root], builder => builder
            .AddModelProvider(provider)
            .AddAgent(new AgentDefinition
            {
                Name = "list-agent",
                Instructions = "Answer.",
                Model = new ModelBinding { Provider = provider.Name, Model = "list" },
                SkillNames = [DiskSkill],
            }));
        await SaveAsync(host, "default", DiskSkill, description: "STORED-OFF-2b6e", enabled: false);

        var entry = EntryOf(await ListAsync(host), DiskSkill);
        entry.GetProperty("origin").GetString().ShouldBe("Database");
        entry.GetProperty("enabled").GetBoolean().ShouldBeFalse();

        await RunAsync(host, "list-agent");

        var request = provider.Requests.ShouldHaveSingleItem();
        var prompt = string.Join(
            Environment.NewLine,
            [request.Options?.Instructions ?? string.Empty, .. request.Messages.Select(static message => message.Text)]);
        prompt.ShouldNotContain("DISK-OFFERED-2b6e", Case.Sensitive);
        prompt.ShouldNotContain("STORED-OFF-2b6e", Case.Sensitive);
    }

    [Fact]
    public async Task A_tenant_sees_its_own_records_and_every_disk_skill()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "DISK-SHARED-6d1c");

        await using var host = await StartAsync([root], static builder => builder.UseTenancy(static options =>
        {
            options.Enabled = true;
            options.AllowHeaderResolution = true;
        }));
        await SaveAsync(host, "acme", StoredSkill, description: "ACME-ONLY-6d1c");
        await SaveAsync(host, "acme", DiskSkill, description: "ACME-SHADOW-6d1c");

        var acme = await ListAsync(host, "acme");
        Names(acme).ShouldBe([DiskSkill, StoredSkill]);
        EntryOf(acme, DiskSkill).GetProperty("origin").GetString().ShouldBe("Database");

        var globex = await ListAsync(host, "globex");
        Names(globex).ShouldBe([DiskSkill]);
        EntryOf(globex, DiskSkill).GetProperty("origin").GetString().ShouldBe("Disk");
        globex.ToString().ShouldNotContain("ACME-", Case.Sensitive);
    }

    [Fact]
    public async Task The_read_resolves_a_name_found_only_on_disk()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "A skill read from disk.");

        await using var host = await StartAsync([root]);

        using (var read = await host.Client.GetAsync(SkillUri(DiskSkill)))
        {
            read.StatusCode.ShouldBe(HttpStatusCode.OK, await read.Content.ReadAsStringAsync());
            (await TraconTestHost.ReadJsonAsync(read)).GetProperty("origin").GetString().ShouldBe("Disk");
        }

        using var unknown = await host.Client.GetAsync(SkillUri("no-such-skill"));
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Without_a_disk_source_the_list_is_code_and_stored_skills()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "Not read: script support is off.");

        // Script support registered but switched off: the run reads no skill root, nor does the list.
        await using var host = await TraconTestHost.StartAsync(configureTracon: builder => builder
            .AddSkill(Code(CodeSkill))
            .UseSkillScripts(options =>
            {
                options.Enabled = false;
                options.SkillRoots.Add(root);
            }));
        await SaveAsync(host, "default", StoredSkill);

        Names(await ListAsync(host)).ShouldBe([StoredSkill, CodeSkill]);

        using var read = await host.Client.GetAsync(SkillUri(DiskSkill));
        read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Without_script_support_the_list_is_code_and_stored_skills()
    {
        await using var host = await TraconTestHost.StartAsync(configureTracon: builder => builder.AddSkill(Code(CodeSkill)));
        await SaveAsync(host, "default", StoredSkill);

        Names(await ListAsync(host)).ShouldBe([StoredSkill, CodeSkill]);
    }

    [Fact]
    public async Task An_empty_root_a_skill_the_file_source_refuses_and_a_name_on_two_roots()
    {
        var empty = Root("empty");
        var first = Root("first");
        var second = Root("second");
        WriteSkill(first, DiskSkill, "FIRST-ROOT-8a0f");
        WriteSkill(second, DiskSkill, "SECOND-ROOT-8a0f");

        // A frontmatter the file source does not accept: no description.
        var broken = Directory.CreateDirectory(Path.Combine(second, "broken-skill"));
        File.WriteAllText(Path.Combine(broken.FullName, "SKILL.md"), "---\nname: broken-skill\n---\nBody.\n");

        await using var host = await StartAsync([empty, first, second]);

        var skills = await ListAsync(host);
        Names(skills).ShouldBe([DiskSkill]);
        EntryOf(skills, DiskSkill).GetProperty("description").GetString().ShouldBe("FIRST-ROOT-8a0f");
    }

    [Fact]
    public async Task A_failing_store_fails_the_list()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "A skill read from disk.");

        await using var host = await StartAsync(
            [root],
            configureServices: static services => services.AddSingleton<IAgentSkillStore, FailingSkillStore>());

        // The failure is not swallowed into a list of code and disk skills only: the test
        // server rethrows what a real host answers with 500.
        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await host.Client.GetAsync(Skills));
        exception.Message.ShouldBe("skill store unavailable");
    }

    [Fact]
    public async Task A_name_found_only_on_disk_cannot_be_deleted_and_a_save_takes_its_place()
    {
        var root = Root("one");
        WriteSkill(root, DiskSkill, "A skill read from disk.");

        await using var host = await StartAsync([root]);

        using (var deleted = await host.Client.DeleteAsync(SkillUri(DiskSkill)))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.Conflict, await deleted.Content.ReadAsStringAsync());
            (await deleted.Content.ReadAsStringAsync()).ShouldContain("on disk under a skill root");
        }

        var request = new AgentSkillRequest
        {
            Name = DiskSkill,
            Description = "STORED-OVER-DISK-c4e1",
            Instructions = "Answer.",
        };

        using (var saved = await host.Client.PutAsJsonAsync(SkillUri(DiskSkill), request))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
        }

        EntryOf(await ListAsync(host), DiskSkill).GetProperty("origin").GetString().ShouldBe("Database");

        using (var removed = await host.Client.DeleteAsync(SkillUri(DiskSkill)))
        {
            removed.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        // With the record gone the disk skill is back.
        EntryOf(await ListAsync(host), DiskSkill).GetProperty("origin").GetString().ShouldBe("Disk");
    }

    /// <summary>
    /// A FIFO under a skill root reports a size of zero; opening it would block until a
    /// writer appears, so every list call would hang. The list refuses it from its
    /// metadata, as the runner does, and the skill stays listed with the reason.
    /// </summary>
    [Fact]
    public async Task A_script_that_is_a_FIFO_does_not_block_the_list()
    {
        var root = Root("one");
        var skill = WriteSkill(root, DiskSkill, "A skill with a FIFO script.");
        Directory.CreateDirectory(Path.Combine(skill, "scripts"));

        // FIFOs are a Unix file type; on Windows mkfifo makes an emulation .NET does not see as one.
        Assert.SkipWhen(!TryMakeFifo(Path.Combine(skill, "scripts", "pipe.sh")), "This system cannot make a FIFO.");

        await using var host = await StartAsync([root]);

        // A guard against a hang, not a timing assertion: before the fix this call never returned.
        var entry = EntryOf(await ListAsync(host).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken), DiskSkill);

        var script = entry.GetProperty("scripts").EnumerateArray().ShouldHaveSingleItem();
        script.GetProperty("name").GetString().ShouldBe("scripts/pipe.sh");
        script.GetProperty("content").GetString().ShouldBe(string.Empty);
        script.GetProperty("description").GetString().ShouldNotBeNull().ShouldContain("not a regular file");
    }

    [Fact]
    public async Task A_script_over_the_content_limit_is_listed_without_its_content()
    {
        var root = Root("one");
        var skill = WriteSkill(root, DiskSkill, "A skill with a large script.");
        Directory.CreateDirectory(Path.Combine(skill, "scripts"));
        File.WriteAllText(Path.Combine(skill, "scripts", "large.sh"), "echo " + new string('x', 4_096) + "\n");

        await using var host = await StartAsync([root], maxScriptContentLength: 1_024);

        var script = EntryOf(await ListAsync(host), DiskSkill).GetProperty("scripts").EnumerateArray().ShouldHaveSingleItem();
        script.GetProperty("content").GetString().ShouldBe(string.Empty);
        script.GetProperty("description").GetString().ShouldNotBeNull().ShouldContain("exceeds the 1024-byte limit");
    }

    /// <summary>
    /// A file the process may not read fails that one entry's content, not the list: a
    /// deployment mistake under one skill must not take the list away from every tenant.
    /// </summary>
    [Fact]
    public async Task An_unreadable_script_or_resource_does_not_fail_the_list()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes are needed to make a file unreadable.");
            return;
        }

        Assert.SkipWhen(Environment.IsPrivilegedProcess, "A privileged process reads a file whatever its mode.");

        var root = Root("one");
        var skill = WriteSkill(root, DiskSkill, "A skill with unreadable files.");
        Directory.CreateDirectory(Path.Combine(skill, "scripts"));
        Directory.CreateDirectory(Path.Combine(skill, "references"));
        var scriptPath = Path.Combine(skill, "scripts", "locked.sh");
        var resourcePath = Path.Combine(skill, "references", "locked.md");
        File.WriteAllText(scriptPath, "echo locked\n");
        File.WriteAllText(resourcePath, "locked");
        WriteSkill(root, "b-readable", "READABLE-SKILL-1d2e");

        await using var host = await StartAsync([root]);

        File.SetUnixFileMode(scriptPath, UnixFileMode.None);
        File.SetUnixFileMode(resourcePath, UnixFileMode.None);

        try
        {
            var skills = await ListAsync(host);
            Names(skills).ShouldBe([DiskSkill, "b-readable"]);

            var entry = EntryOf(skills, DiskSkill);
            var script = entry.GetProperty("scripts").EnumerateArray().ShouldHaveSingleItem();
            script.GetProperty("content").GetString().ShouldBe(string.Empty);
            script.GetProperty("description").GetString().ShouldNotBeNull().ShouldContain("could not be read");

            var resource = entry.GetProperty("resources").EnumerateArray().ShouldHaveSingleItem();
            resource.GetProperty("content").GetString().ShouldBe(string.Empty);
            resource.GetProperty("description").GetString().ShouldNotBeNull().ShouldContain("could not be read");
        }
        finally
        {
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.SetUnixFileMode(resourcePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>
    /// A skill root the process cannot list: the file source leaves it out, the same as in a run,
    /// and the list answers with the other sources.
    /// </summary>
    [Fact]
    public async Task A_root_that_cannot_be_listed_leaves_the_rest_of_the_list()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes are needed to make a directory unreadable.");
            return;
        }

        Assert.SkipWhen(Environment.IsPrivilegedProcess, "A privileged process lists a directory whatever its mode.");

        var locked = Root("locked");
        WriteSkill(locked, "locked-skill", "Under a root nobody can list.");
        var open = Root("open");
        WriteSkill(open, DiskSkill, "Under a readable root.");

        await using var host = await StartAsync([locked, open], builder => builder.AddSkill(Code(CodeSkill)));

        File.SetUnixFileMode(locked, UnixFileMode.None);

        try
        {
            Names(await ListAsync(host)).ShouldBe([DiskSkill, CodeSkill]);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public void Dispose()
    {
        try
        {
            _scratch.Delete(recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Temp directory cleanup must not change the test's outcome.
        }
    }

    // ---- Harness ----------------------------------------------------------------

    private string Root(string name) => Directory.CreateDirectory(Path.Combine(_scratch.FullName, name)).FullName;

    private static string WriteSkill(string root, string name, string description, string body = "Answer when asked.")
    {
        var skill = Directory.CreateDirectory(Path.Combine(root, name)).FullName;

        File.WriteAllText(Path.Combine(skill, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n{body}\n");

        return skill;
    }

    private static AgentSkillDefinition Code(string name)
        => new()
        {
            TenantId = "default",
            Name = name,
            Description = "A skill registered in code.",
            Instructions = "Answer.",
        };

    private static Task<TraconTestHost> StartAsync(
        IReadOnlyList<string> roots,
        Action<ITraconBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        int? maxScriptContentLength = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseSkillScripts(options =>
                {
                    options.PlatformIsolationAcknowledged = true;
                    options.Interpreters["sh"] = "/bin/sh";

                    foreach (var root in roots)
                    {
                        options.SkillRoots.Add(root);
                    }

                    if (maxScriptContentLength is { } limit)
                    {
                        options.MaxScriptContentLength = limit;
                    }
                });

                configure?.Invoke(builder);
            },
            configureServices: configureServices);

    private static async Task SaveAsync(TraconTestHost host, string tenant, string name, string description = "A stored skill.", bool enabled = true)
        => await host.Services.GetRequiredService<IAgentSkillStore>().SaveAsync(new AgentSkillDefinition
        {
            TenantId = tenant,
            Name = name,
            Description = description,
            Instructions = "Answer.",
            Enabled = enabled,
        });

    private static async Task<JsonElement> ListAsync(TraconTestHost host, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Skills);

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        using var response = await host.Client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static string[] Names(JsonElement skills)
        => [.. skills.EnumerateArray().Select(static skill => skill.GetProperty("name").GetString()!)];

    private static JsonElement EntryOf(JsonElement skills, string name)
        => skills.EnumerateArray().Single(skill => string.Equals(skill.GetProperty("name").GetString(), name, StringComparison.Ordinal));

    private static string? OriginOf(JsonElement skills, string name) => EntryOf(skills, name).GetProperty("origin").GetString();

    private static Uri SkillUri(string name) => new($"/tracon/api/skills/{name}", UriKind.Relative);

    private static async Task RunAsync(TraconTestHost host, string agent)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/agents/{agent}/run", UriKind.Relative),
            new AgentRunRequest { Message = "answer" });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        await foreach (var _ in SseReader.ReadAsync(await response.Content.ReadAsStreamAsync()))
        {
            // Drain the stream so the run completes before the prompt is read.
        }
    }

    private static bool TryMakeFifo(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var mkfifo = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("mkfifo") { ArgumentList = { path }, UseShellExecute = false });

            if (mkfifo is null)
            {
                return false;
            }

            mkfifo.WaitForExit();
            return mkfifo.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>A store whose list fails, as a database that is down would.</summary>
    private sealed class FailingSkillStore : IAgentSkillStore
    {
        public ValueTask<IReadOnlyList<AgentSkillDefinition>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("skill store unavailable");

        public ValueTask<AgentSkillDefinition?> GetAsync(string tenantId, string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<AgentSkillDefinition?>(null);

        public ValueTask<AgentSkillDefinition> SaveAsync(AgentSkillDefinition skill, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("skill store unavailable");

        public ValueTask<bool> DeleteAsync(string tenantId, string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }
}
