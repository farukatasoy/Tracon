using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>Which parameter values the content guards read, and what a compilation gets back from them.</summary>
public sealed class ParameterValueGuardTests
{
    private static readonly AgentDefinition Definition = new()
    {
        Name = "greeter",
        Instructions = "Greet {{customer}} about {{topic}}.",
        Parameters =
        [
            new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, DefaultValue = "the secret friend" },
            new AgentParameter { Name = "topic", Kind = AgentParameterKind.Text },
        ],
        Model = new ModelBinding { Provider = "fake", Model = "greet-1" },
    };

    [Fact]
    public async Task A_value_the_caller_did_not_write_is_not_read()
    {
        var guard = StubContentGuard.Blocking("secret");

        // The first is the schema's default, the second belongs to no parameter of the schema.
        var verdict = await InspectAsync(guard, Values(("customer", "the secret friend"), ("other", "secret")));

        verdict.ShouldBeNull();
        guard.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Every_value_is_read_and_each_gets_its_own_replacement()
    {
        var guard = new StubContentGuard(static context => context.Text switch
        {
            "blocked" => ContentGuardResult.Block("rule", "reason"),
            "masked" => ContentGuardResult.Mask("[x]", "rule"),
            _ => ContentGuardResult.Allow,
        });

        var verdict = (await InspectAsync(guard, Values(("customer", "blocked"), ("topic", "masked")))).ShouldNotBeNull();

        guard.SeenText.ShouldBe(["blocked", "masked"]);
        guard.SeenSources.ShouldAllBe(static source => source == ContentGuardSource.UserMessage);
        verdict.Failure.ShouldBeNull();
        verdict.Decisions.Select(static decision => decision.Result.Action)
            .ShouldBe([ContentGuardAction.Block, ContentGuardAction.Mask]);
        verdict.Bound["customer"].ShouldBe("[content_blocked]");
        verdict.Bound["topic"].ShouldBe("[x]");

        // The record is read through the verdict; a name nobody inspected stays as it was.
        var recorded = verdict.Recorded(Values(("customer", "blocked"), ("topic", "masked"), ("kept", "as-is"))).ShouldNotBeNull();
        recorded["customer"].ShouldBe("[content_blocked]");
        recorded["topic"].ShouldBe("[x]");
        recorded["kept"].ShouldBe("as-is");
    }

    [Fact]
    public async Task A_guard_that_throws_leaves_no_value_of_the_caller_to_bind_or_record()
    {
        var guard = new StubContentGuard(static context => string.Equals(context.Text, "boom", StringComparison.Ordinal)
            ? throw new InvalidOperationException("The guard is down.")
            : ContentGuardResult.Allow);
        var values = Values(("customer", "Acme"), ("topic", "boom"));

        var verdict = (await InspectAsync(guard, values)).ShouldNotBeNull();

        var failure = verdict.Failure.ShouldNotBeNull().SourceException.ShouldBeOfType<TraconContentGuardException>();
        ProviderFailureGraph.Children(failure).ShouldHaveSingleItem().ShouldBeOfType<InvalidOperationException>();
        verdict.Bound.Values.ShouldAllBe(static value => value == "[content_blocked]");
        verdict.Recorded(values).ShouldBeNull();
    }

    [Fact]
    public async Task A_cancellation_inside_a_guard_is_not_turned_into_a_verdict()
    {
        using var cancellation = new CancellationTokenSource();
        var guard = new StubContentGuard(_ =>
        {
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();

            return ContentGuardResult.Allow;
        });

        await Should.ThrowAsync<OperationCanceledException>(async () => await InspectAsync(
            TestData.ContentGuards(guards: guard), Values(("topic", "anything")), cancellation.Token));
    }

    [Fact]
    public async Task Without_a_guard_nothing_is_done()
    {
        var verdict = await InspectAsync(
            TestData.ContentGuards(), Values(("topic", "anything")), TestContext.Current.CancellationToken);

        verdict.ShouldBeNull();
    }

    private static ValueTask<ParameterVerdict?> InspectAsync(StubContentGuard guard, Dictionary<string, string> values)
        => InspectAsync(TestData.ContentGuards(guards: guard), values, TestContext.Current.CancellationToken);

    private static ValueTask<ParameterVerdict?> InspectAsync(
        ContentGuardPipeline pipeline,
        Dictionary<string, string> values,
        CancellationToken cancellationToken)
        => ParameterValueGuard.InspectAsync(
            pipeline, Definition.Parameters, values, Definition.Name, Definition.Model.Model, runId: null, tenantId: null,
            cancellationToken);

    private static Dictionary<string, string> Values(params (string Name, string Value)[] pairs)
        => pairs.ToDictionary(static pair => pair.Name, static pair => pair.Value, StringComparer.Ordinal);
}
