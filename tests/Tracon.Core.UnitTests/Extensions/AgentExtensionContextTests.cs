using Microsoft.Agents.AI;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Extensions;

/// <summary>What <see cref="AgentExtensionContext.DescribeTool"/> accepts, and what it refuses.</summary>
public sealed class AgentExtensionContextTests
{
    [Fact]
    public void A_declaration_is_kept_by_its_name()
    {
        var context = Context();
        var options = new ExtensionToolOptions
        {
            Effect = ToolEffect.Destructive,
            RequiresApproval = true,
            Timeout = TimeSpan.FromSeconds(1),
            MaxOutputBytes = 4_096,
        };

        context.DescribeTool("cancel_order", options);

        context.Tools.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<string, ExtensionToolOptions>("cancel_order", options));
    }

    [Fact]
    public void An_undeclared_member_keeps_the_value_an_undeclared_tool_gets()
    {
        var options = new ExtensionToolOptions();

        options.Effect.ShouldBe(ToolEffect.External);
        options.RequiresApproval.ShouldBeFalse();
        options.Timeout.ShouldBeNull();
        options.MaxOutputBytes.ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_name_is_refused(string name)
        => Should.Throw<ArgumentException>(() => Context().DescribeTool(name, new ExtensionToolOptions())).ParamName.ShouldBe("name");

    [Fact]
    public void A_null_argument_is_refused()
    {
        var context = Context();

        Should.Throw<ArgumentNullException>(() => context.DescribeTool(null!, new ExtensionToolOptions()));
        Should.Throw<ArgumentNullException>(() => context.DescribeTool("probe", null!));
    }

    [Fact]
    public void A_name_described_twice_is_refused()
    {
        var context = Context();
        context.DescribeTool("probe", new ExtensionToolOptions());

        Should.Throw<ArgumentException>(() => context.DescribeTool("probe", new ExtensionToolOptions { RequiresApproval = true }))
            .Message.ShouldContain("'probe'");
        context.Tools["probe"].RequiresApproval.ShouldBeFalse();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void A_timeout_below_a_millisecond_is_refused(int seconds)
        => Should.Throw<ArgumentOutOfRangeException>(
            () => Context().DescribeTool("probe", new ExtensionToolOptions { Timeout = TimeSpan.FromSeconds(seconds) }));

    [Fact]
    public void A_value_out_of_range_is_refused()
    {
        var context = Context();

        Should.Throw<ArgumentOutOfRangeException>(
            () => context.DescribeTool("probe", new ExtensionToolOptions { Timeout = TimeSpan.MaxValue }));
        Should.Throw<ArgumentOutOfRangeException>(
            () => context.DescribeTool("probe", new ExtensionToolOptions { MaxOutputBytes = 1 }));
        Should.Throw<ArgumentOutOfRangeException>(
            () => context.DescribeTool("probe", new ExtensionToolOptions { Effect = (ToolEffect)99 }));
        context.Tools.ShouldBeEmpty();
    }

    private static AgentExtensionContext Context()
        => new(TestData.Definition(), "tenant-a", NoServices.Instance, new ChatClientAgentOptions(), harnessAgentOptions: null);
}
