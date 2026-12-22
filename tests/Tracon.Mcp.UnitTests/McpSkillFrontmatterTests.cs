namespace Tracon.Mcp.UnitTests;

/// <summary>
/// The name and description of a <c>SKILL.md</c> are read the way YAML writes a string, and anything that cannot
/// be read for sure fails, so a check that depends on them fails closed.
/// </summary>
public sealed class McpSkillFrontmatterTests
{
    [Theory]
    [InlineData("name: refunds\ndescription: Refund rules.", "Refund rules.")]
    [InlineData("name: refunds\ndescription: Refund rules.   # for support", "Refund rules.")]
    [InlineData("name: 'refunds'\ndescription: 'It''s the refund rules.'", "It's the refund rules.")]
    [InlineData("name: \"refunds\"\ndescription: \"A \\\"quoted\\\" word\\nand a line.\"", "A \"quoted\" word\nand a line.")]
    [InlineData("name: refunds\ndescription: |\n  First line.\n  Second line.", "First line.\nSecond line.\n")]
    [InlineData("name: refunds\ndescription: >-\n  Folded into\n  one line.\n\n  And another.", "Folded into one line.\nAnd another.")]
    [InlineData("name: refunds\ndescription: A plain value\n  over two lines.", "A plain value over two lines.")]
    [InlineData("name: refunds\nmetadata:\n  description: nested\ndescription: Top level.", "Top level.")]
    public void The_forms_of_a_string_value_are_read(string block, string expected)
    {
        var markdown = $"---\n{block}\n---\nBody.";

        McpSkillFrontmatter.TryRead(markdown, out var name, out var description).ShouldBeTrue();
        name.ShouldBe("refunds");
        description.ShouldBe(expected);
    }

    [Fact]
    public void A_byte_order_mark_and_windows_line_breaks_are_accepted()
    {
        McpSkillFrontmatter
            .TryRead("\uFEFF---\r\nname: refunds\r\ndescription: Refund rules.\r\n---\r\nBody.", out var name, out var description)
            .ShouldBeTrue();
        name.ShouldBe("refunds");
        description.ShouldBe("Refund rules.");
    }

    [Theory]
    [InlineData("name: refunds\ndescription: Refund rules.")]
    [InlineData("---\nname: refunds\ndescription: Refund rules.")]
    [InlineData("---\nname: refunds\n---\n")]
    [InlineData("---\nname: refunds\ndescription: A.\ndescription: B.\n---\n")]
    [InlineData("---\nname: refunds\nname: other\ndescription: A.\n---\n")]
    [InlineData("---\nname:refunds\ndescription: A.\n---\n")]
    [InlineData("---\nname: refunds\ndescription: \"unclosed\n---\n")]
    [InlineData("---\nname: refunds\ndescription: \"a \\q escape\"\n---\n")]
    [InlineData("---\nname: refunds\ndescription: 'closed' and more\n---\n")]
    [InlineData("---\nname: refunds\ndescription:\n---\n")]
    public void Anything_that_cannot_be_read_for_sure_fails(string markdown)
    {
        McpSkillFrontmatter.TryRead(markdown, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void The_file_this_packages_own_server_publishes_is_read()
    {
        // The shape CatalogSkillHandlers renders: every value double quoted, with \\, \", \r and \n escaped.
        const string markdown = "---\nname: \"refunds\"\ndescription: \"C:\\\\temp and \\\"x\\\"\\r\\nnext\"\n---\n\nBody.";

        McpSkillFrontmatter.TryRead(markdown, out var name, out var description).ShouldBeTrue();
        name.ShouldBe("refunds");
        description.ShouldBe("C:\\temp and \"x\"\r\nnext");
    }
}
