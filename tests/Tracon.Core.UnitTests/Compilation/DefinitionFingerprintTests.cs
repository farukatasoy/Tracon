using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// The compiled-agent cache key measures a definition's CONTENT. These tests
/// hold the property the version number lost the moment a name could be
/// deleted and recreated.
/// </summary>
public sealed class DefinitionFingerprintTests
{
    [Fact]
    public void Identical_content_produces_the_same_fingerprint()
    {
        AgentDefinitionCompiler.CreateDefinitionFingerprint(TestData.Definition("a"))
            .ShouldBe(AgentDefinitionCompiler.CreateDefinitionFingerprint(TestData.Definition("a")));
    }

    [Fact]
    public void A_recreated_name_at_version_one_does_not_reuse_the_deleted_definitions_entry()
    {
        // The exact shape of the defect: both definitions are version 1, both
        // carry the same name, and only the content differs. Keyed by version
        // the two were indistinguishable.
        var deleted = TestData.Definition("a") with { Version = 1, Instructions = "old" };
        var recreated = TestData.Definition("a") with { Version = 1, Instructions = "new" };

        AgentDefinitionCompiler.CreateDefinitionFingerprint(recreated)
            .ShouldNotBe(AgentDefinitionCompiler.CreateDefinitionFingerprint(deleted), StringComparer.Ordinal);
    }

    [Fact]
    public void A_changed_model_binding_changes_the_fingerprint()
    {
        // The manual-test case that found this: the recreated agent named a
        // different model and the run kept calling the deleted one.
        var before = TestData.Definition("a") with { Model = new ModelBinding { Provider = "fake", Model = "model-one" } };
        var after = TestData.Definition("a") with { Model = new ModelBinding { Provider = "fake", Model = "model-two" } };

        AgentDefinitionCompiler.CreateDefinitionFingerprint(after)
            .ShouldNotBe(AgentDefinitionCompiler.CreateDefinitionFingerprint(before), StringComparer.Ordinal);
    }

    [Fact]
    public void A_changed_loop_reviewer_or_its_version_pin_changes_the_fingerprint()
    {
        // The compiled loop holds the reviewer's NAME and pin. An entry compiled for one reviewer must not
        // serve an agent whose definition now names another, or the same one at another version.
        static AgentDefinition Reviewed(string reviewer, int? version) => TestData.Definition("a") with
        {
            Harness = new HarnessSettings
            {
                Loop = new LoopSettings
                {
                    Criteria = [new LoopCriterion { Kind = "agentReview", ReviewerAgent = reviewer, ReviewerAgentVersion = version }],
                },
            },
        };

        var before = AgentDefinitionCompiler.CreateDefinitionFingerprint(Reviewed("draft-reviewer", null));

        AgentDefinitionCompiler.CreateDefinitionFingerprint(Reviewed("style-reviewer", null)).ShouldNotBe(before, StringComparer.Ordinal);
        AgentDefinitionCompiler.CreateDefinitionFingerprint(Reviewed("draft-reviewer", 2)).ShouldNotBe(before, StringComparer.Ordinal);
    }

    [Fact]
    public void Every_framework_provider_setting_changes_the_fingerprint()
    {
        // A nested setting is part of the record's content: an entry compiled for one value must not serve another.
        var baseline = TestData.Definition("a") with
        {
            Memory = new MemorySettings { EnableTextSearch = true },
            Compaction = new CompactionSettings { Strategy = CompactionStrategyKind.ContextWindow },
            Harness = new HarnessSettings(),
            Skills = new SkillSettings(),
        };
        AgentDefinition[] changed =
        [
            baseline with { Memory = baseline.Memory! with { TextSearchTime = TextSearchTime.OnDemand } },
            baseline with { Memory = baseline.Memory! with { TextSearchCitationsPrompt = "cite" } },
            baseline with { Compaction = baseline.Compaction! with { ToolEvictionThreshold = 0.5 } },
            baseline with { Compaction = baseline.Compaction! with { TruncationThreshold = 0.7 } },
            baseline with { Harness = baseline.Harness! with { Modes = [new AgentModeSettings { Name = "a", Instructions = "b" }] } },
            baseline with { Harness = baseline.Harness! with { Modes = [new AgentModeSettings { Name = "a", Instructions = "c" }] } },
            baseline with { Harness = baseline.Harness! with { DefaultMode = "a" } },
            baseline with { Skills = baseline.Skills! with { InstructionPrompt = "{skills}" } },
        ];

        var fingerprints = changed.Select(AgentDefinitionCompiler.CreateDefinitionFingerprint)
            .Append(AgentDefinitionCompiler.CreateDefinitionFingerprint(baseline))
            .ToList();

        fingerprints.Distinct(StringComparer.Ordinal).Count().ShouldBe(fingerprints.Count);
    }

    [Fact]
    public void A_pin_on_a_callable_agent_and_its_version_change_the_fingerprint()
    {
        // The compiled agent holds the version of each callee it runs. An entry compiled for the callee's
        // current version must not serve a definition that now pins one, and one pinned to 1 must not serve 2.
        static AgentDefinition Calling(int? version) => TestData.Definition("a") with
        {
            CallableAgents = [new CallableAgentReference { Name = "researcher", Version = version }],
        };

        var current = AgentDefinitionCompiler.CreateDefinitionFingerprint(Calling(null));
        var first = AgentDefinitionCompiler.CreateDefinitionFingerprint(Calling(1));

        first.ShouldNotBe(current, StringComparer.Ordinal);
        AgentDefinitionCompiler.CreateDefinitionFingerprint(Calling(2)).ShouldNotBe(first, StringComparer.Ordinal);
    }

    [Fact]
    public void A_changed_sub_agent_call_mode_changes_the_fingerprint()
    {
        // The mode decides which tools the compiled agent carries. A cache entry compiled for
        // background tasks must not serve an agent whose definition now says Tool, and back.
        var background = TestData.Definition("a") with { SubAgents = new SubAgentSettings() };
        var tool = TestData.Definition("a") with { SubAgents = new SubAgentSettings { CallMode = SubAgentCallMode.Tool } };

        AgentDefinitionCompiler.CreateDefinitionFingerprint(tool)
            .ShouldNotBe(AgentDefinitionCompiler.CreateDefinitionFingerprint(background), StringComparer.Ordinal);
    }

    [Fact]
    public void Every_field_of_the_record_reaches_the_fingerprint()
    {
        // Structural guard. The fingerprint hashes the serialized record rather
        // than a hand-written field list precisely so that a field added to
        // AgentDefinition later cannot be forgotten here. This test fails if
        // someone replaces the serialization with such a list: it walks the
        // record's own properties and demands that changing any one of them
        // changes the fingerprint.
        var baseline = TestData.Definition("a");
        var baselineFingerprint = AgentDefinitionCompiler.CreateDefinitionFingerprint(baseline);

        foreach (var mutated in Mutations(baseline))
        {
            AgentDefinitionCompiler.CreateDefinitionFingerprint(mutated.Definition)
                .ShouldNotBe(baselineFingerprint, StringComparer.Ordinal, $"changing {mutated.Field} left the fingerprint unchanged");
        }
    }

    private static IEnumerable<(string Field, AgentDefinition Definition)> Mutations(AgentDefinition baseline)
    {
        yield return (nameof(AgentDefinition.Name), baseline with { Name = "other-name" });
        yield return (nameof(AgentDefinition.DisplayName), baseline with { DisplayName = "Other" });
        yield return (nameof(AgentDefinition.Description), baseline with { Description = "Other." });
        yield return (nameof(AgentDefinition.Instructions), baseline with { Instructions = "Other." });
        yield return (
            nameof(AgentDefinition.InstructionsByCulture),
            baseline with { InstructionsByCulture = new Dictionary<string, string>(StringComparer.Ordinal) { ["tr"] = "Merhaba." } });
        yield return (nameof(AgentDefinition.Model), baseline with { Model = new ModelBinding { Provider = "fake", Model = "other" } });
        yield return (nameof(AgentDefinition.ToolNames), baseline with { ToolNames = ["a_tool"] });
        yield return (nameof(AgentDefinition.SkillNames), baseline with { SkillNames = ["a_skill"] });
        yield return (nameof(AgentDefinition.Skills), baseline with { Skills = new SkillSettings { DisableReadApproval = true } });
        yield return (nameof(AgentDefinition.Workspace), baseline with { Workspace = new WorkspaceSettings { Enabled = true } });
        yield return (nameof(AgentDefinition.CallableAgents), baseline with { CallableAgents = ["other-agent"] });
        yield return (nameof(AgentDefinition.SubAgents), baseline with { SubAgents = new SubAgentSettings { ChildDeadline = TimeSpan.FromSeconds(7) } });
        yield return (nameof(AgentDefinition.McpResourceUris), baseline with { McpResourceUris = ["server:res://a"] });
        yield return (nameof(AgentDefinition.Harness), baseline with { Harness = new HarnessSettings() });
        yield return (nameof(AgentDefinition.Compaction), baseline with { Compaction = new CompactionSettings() });
        yield return (nameof(AgentDefinition.Memory), baseline with { Memory = new MemorySettings() });
        yield return (nameof(AgentDefinition.Origin), baseline with { Origin = AgentDefinitionOrigin.Code });
        yield return (nameof(AgentDefinition.Version), baseline with { Version = baseline.Version + 1 });
        yield return (nameof(AgentDefinition.TenantId), baseline with { TenantId = "other-tenant" });
        yield return (nameof(AgentDefinition.UpdatedAt), baseline with { UpdatedAt = DateTimeOffset.UnixEpoch });
        yield return (
            nameof(AgentDefinition.Metadata),
            baseline with { Metadata = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal) { ["k"] = System.Text.Json.JsonDocument.Parse("1").RootElement } });
        yield return (
            nameof(AgentDefinition.Parameters),
            baseline with { Parameters = [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text }] });
        yield return (nameof(AgentDefinition.SharedInstructionsName), baseline with { SharedInstructionsName = "house-rules" });
        yield return (nameof(AgentDefinition.PersistPartialMessagesOnCancellation), baseline with { PersistPartialMessagesOnCancellation = true });
        yield return (nameof(AgentDefinition.AllowMessageInjection), baseline with { AllowMessageInjection = true });
    }
}
