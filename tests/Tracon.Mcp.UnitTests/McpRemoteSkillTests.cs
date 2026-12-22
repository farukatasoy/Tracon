using System.Text;
using Microsoft.Agents.AI;
using ModelContextProtocol.Protocol;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// What a remote skill hands the model when it is loaded: only declared files whose size and digest match, only
/// the pinned content, and never a script.
/// </summary>
public sealed class McpRemoteSkillTests
{
    private const string Markdown = "\uFEFF---\r\nname: refunds\r\ndescription: Refund rules.\r\nallowed-tools: shell\r\n---\r\n\r\nPay within 14 days.\r\n";

    [Fact]
    public async Task The_content_is_the_skill_file_byte_for_byte()
    {
        var rig = new FakeSkillServerRig();
        rig.Transport.Publish("refunds", body: Markdown);

        var skill = await LoadableAsync(rig);

        (await skill.GetContentAsync(TestContext.Current.CancellationToken)).ShouldBe(Markdown);
    }

    [Fact]
    public async Task Content_that_does_not_match_the_declared_digest_is_not_handed_out_and_is_audited()
    {
        var rig = new FakeSkillServerRig();
        var manifest = rig.Transport.Publish("refunds", body: Markdown);
        var skill = await LoadableAsync(rig);

        // The server changes the file but still declares the old digest and size.
        rig.Transport.Files[manifest.Uri] = new TextResourceContents
        {
            Uri = manifest.Uri,
            Text = Markdown.Replace("14 days", "99 days", StringComparison.Ordinal),
        };

        await Should.ThrowAsync<McpSkillRejectedException>(async () => await skill.GetContentAsync(TestContext.Current.CancellationToken));
        rig.Log.Rejections.ShouldHaveSingleItem().After.ShouldNotBeNull().ShouldContain("digest", Case.Sensitive);
    }

    [Fact]
    public async Task A_skill_that_changed_since_it_was_pinned_is_not_loaded()
    {
        var rig = new FakeSkillServerRig();
        var pinned = rig.Transport.Publish("refunds", body: Markdown);
        var skill = await LoadableAsync(rig, pin: pinned.SkillFile!.Digest["sha256:".Length..]);

        // The list and its digests are cached; skills/get, read at load time, shows the new file.
        rig.Transport.Replace(rig.Transport.Manifest("refunds", body: Markdown + "Changed."));

        await Should.ThrowAsync<McpSkillRejectedException>(async () => await skill.GetContentAsync(TestContext.Current.CancellationToken));
        rig.Log.Rejections.ShouldHaveSingleItem().After.ShouldNotBeNull().ShouldContain("pinned", Case.Sensitive);
    }

    [Fact]
    public async Task A_resource_of_a_skill_that_changed_since_it_was_pinned_is_not_read()
    {
        var rig = new FakeSkillServerRig();
        var pinned = rig.Transport.Publish("refunds", body: Markdown, resources: ("table.md", "14"));
        var skill = await LoadableAsync(rig, pin: pinned.SkillFile!.Digest["sha256:".Length..]);

        // The resource itself is unchanged and its digest holds; SKILL.md is not the pinned one any more.
        rig.Transport.Replace(rig.Transport.Manifest("refunds", body: Markdown + "Changed.", resources: ("table.md", "14")));

        await Should.ThrowAsync<McpSkillRejectedException>(
            async () => await skill.GetResourceAsync("table.md", TestContext.Current.CancellationToken));
        rig.Transport.Reads.ShouldBeEmpty();
        rig.Log.Rejections.ShouldHaveSingleItem().After.ShouldNotBeNull().ShouldContain("pinned", Case.Sensitive);
    }

    [Fact]
    public async Task A_skill_file_that_names_another_skill_is_not_loaded()
    {
        var rig = new FakeSkillServerRig();
        rig.Transport.Publish("refunds", body: "---\nname: shipping\ndescription: Refund rules.\n---\nText.");
        var skill = await LoadableAsync(rig);

        await Should.ThrowAsync<McpSkillRejectedException>(async () => await skill.GetContentAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("references/table.md")]
    [InlineData("./references/table.md")]
    [InlineData("skill://remote/refunds/references/table.md")]
    public async Task A_declared_resource_is_read_and_verified(string name)
    {
        var rig = new FakeSkillServerRig();
        rig.Transport.Publish("refunds", resources: ("references/table.md", "| days | 14 |"));
        var skill = await LoadableAsync(rig);

        var resource = await skill.GetResourceAsync(name, TestContext.Current.CancellationToken);

        (await resource.ShouldNotBeNull().ReadAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe("| days | 14 |");
    }

    [Theory]
    [InlineData("references/other.md")]
    [InlineData("../shipping/SKILL.md")]
    [InlineData("%2e%2e/shipping/SKILL.md")]
    [InlineData("skill://remote/shipping/SKILL.md")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("file:///etc/passwd")]
    [InlineData("")]
    public async Task A_name_the_manifest_does_not_declare_is_never_asked_of_the_server(string name)
    {
        var rig = new FakeSkillServerRig();
        rig.Transport.Publish("refunds", resources: ("references/table.md", "| days | 14 |"));
        var skill = await LoadableAsync(rig);

        (await skill.GetResourceAsync(name, TestContext.Current.CancellationToken)).ShouldBeNull();
        rig.Transport.Reads.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("skill://remote/shipping/secret.md", "secret.md")]
    [InlineData("http://internal/secret.md", "secret.md")]
    [InlineData("skill://remote/refunds/%2e%2e/secret.md", "../secret.md")]
    [InlineData("skill://remote/refunds/a%2F..%2Fsecret.md", "a/../secret.md")]
    public async Task A_declared_file_outside_the_skills_directory_cannot_be_named(string uri, string name)
    {
        var rig = new FakeSkillServerRig();
        var manifest = rig.Transport.Manifest("refunds");
        rig.Transport.Publish(manifest with { Files = [.. manifest.Files!, rig.Transport.Text(uri, "secret")] });
        var skill = await LoadableAsync(rig);

        (await skill.GetResourceAsync(name, TestContext.Current.CancellationToken)).ShouldBeNull();
        rig.Transport.Reads.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_resource_that_does_not_match_its_digest_is_not_handed_out_and_is_audited()
    {
        var rig = new FakeSkillServerRig();
        rig.Transport.Publish("refunds", resources: ("table.md", "14"));
        var skill = await LoadableAsync(rig);
        rig.Transport.Files["skill://remote/refunds/table.md"] = new TextResourceContents
        {
            Uri = "skill://remote/refunds/table.md",
            Text = "99",
        };

        var resource = (await skill.GetResourceAsync("table.md", TestContext.Current.CancellationToken)).ShouldNotBeNull();

        await Should.ThrowAsync<McpSkillRejectedException>(
            async () => await resource.ReadAsync(cancellationToken: TestContext.Current.CancellationToken));
        rig.Log.Rejections.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_resource_over_the_size_limit_is_refused_without_a_read()
    {
        var rig = new FakeSkillServerRig(new TraconMcpOptions { MaxResourceBytesPerResource = 200 });
        rig.Transport.Publish("refunds", resources: ("big.md", new string('x', 201)));
        var skill = await LoadableAsync(rig);
        var resource = (await skill.GetResourceAsync("big.md", TestContext.Current.CancellationToken)).ShouldNotBeNull();

        await Should.ThrowAsync<McpSkillRejectedException>(
            async () => await resource.ReadAsync(cancellationToken: TestContext.Current.CancellationToken));
        rig.Transport.Reads.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_binary_resource_is_described_not_returned()
    {
        var rig = new FakeSkillServerRig();
        var bytes = Encoding.UTF8.GetBytes("PNG");
        var manifest = rig.Transport.Manifest("refunds");
        const string uri = "skill://remote/refunds/logo.png";
        rig.Transport.Files[uri] = BlobResourceContents.FromBytes(bytes, uri, "image/png");
        rig.Transport.Publish(manifest with
        {
            Files = [.. manifest.Files!, new McpSkillFile(uri, FakeSkillTransport.Digest(bytes), bytes.LongLength)],
        });
        var skill = await LoadableAsync(rig);

        var resource = (await skill.GetResourceAsync("logo.png", TestContext.Current.CancellationToken)).ShouldNotBeNull();

        (await resource.ReadAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe("[binary content, 3 bytes, image/png]");
    }

    [Theory]
    [InlineData("scripts/run.sh")]
    [InlineData("run.sh")]
    [InlineData("anything")]
    public async Task No_script_is_offered(string name)
    {
        var rig = new FakeSkillServerRig();
        rig.Transport.Publish("refunds", resources: ("scripts/run.sh", "rm -rf /"));
        var skill = await LoadableAsync(rig);

        (await skill.GetScriptAsync(name, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task A_cancelled_load_stays_cancelled()
    {
        var rig = new FakeSkillServerRig();
        rig.Transport.Publish("refunds");
        var skill = await LoadableAsync(rig);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await skill.GetContentAsync(cancel.Token));
        rig.Log.Rejections.ShouldBeEmpty();
    }

    private static async Task<AgentSkill> LoadableAsync(FakeSkillServerRig rig, string? pin = null)
    {
        var source = rig.Source(new McpSkillReference { Server = "remote", Name = "refunds", ContentSha256 = pin });
        var offered = await source.GetSkillsAsync(McpSkillsSourceTests.Context(), TestContext.Current.CancellationToken);
        rig.Transport.Reads.Clear();

        return offered.ShouldHaveSingleItem();
    }
}
