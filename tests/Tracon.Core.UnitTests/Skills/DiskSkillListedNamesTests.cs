namespace Tracon.Core.UnitTests.Skills;

/// <summary>
/// The skill list takes a disk skill's resource and script names from the lists the file
/// source appends to the skill's content. The parse keys on the name attribute alone, so
/// an attribute the file source may add later does not hide an entry.
/// </summary>
public sealed class DiskSkillListedNamesTests
{
    private const string Content = """
        ---
        name: listed
        description: A skill.
        ---
        Body.

        <available_resources>
          <resource name="references/guide.md"/>
          <resource name="references/a&amp;b.md" description="With a description."/>
        </available_resources>

        <available_scripts>
          <script name="scripts/hello.sh">
            <parameters_schema>{"type":"array"}</parameters_schema>
          </script>
          <script name="scripts/described.sh" description="Says hello.">
          </script>
        </available_scripts>
        """;

    [Fact]
    public void Names_are_read_with_or_without_further_attributes_and_unescaped()
    {
        SkillScriptSupport.ListedResourceNames(Content).ShouldBe(["references/guide.md", "references/a&b.md"]);
        SkillScriptSupport.ListedScriptNames(Content).ShouldBe(["scripts/hello.sh", "scripts/described.sh"]);
    }
}
