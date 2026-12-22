namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// The parameter values of a run are handed to every tool and workflow node as one object. Code that casts it cannot write to it.
/// </summary>
/// <remarks>The empty set is shared by every run of the process, so a write to it would have reached runs of other tenants.</remarks>
public sealed class ParameterValueSetReadOnlyTests
{
    private static readonly AgentParameter[] Schema = [new AgentParameter { Name = "tone", Kind = AgentParameterKind.Text, DefaultValue = "plain" }];

    public static TheoryData<string> Sources() => ["resolved", "resolved, empty", "selected", "selected, empty", "given by a caller"];

    [Theory]
    [MemberData(nameof(Sources))]
    public void The_values_cannot_be_written_through_a_cast(string source)
    {
        var supplied = new Dictionary<string, string>(StringComparer.Ordinal) { ["tone"] = "formal" };
        var values = source switch
        {
            "resolved" => ParameterValueSet.Resolve(Schema, supplied),
            "resolved, empty" => ParameterValueSet.Resolve([], supplied),
            "selected" => ParameterValueSet.Intersect(Schema, supplied),
            "selected, empty" => ParameterValueSet.Intersect(Schema, null),
            _ => ParameterValueSet.AsReadOnly(supplied)!,
        };

        (values is Dictionary<string, string>).ShouldBeFalse();
        Should.Throw<NotSupportedException>(() => ((IDictionary<string, string>)values)["tone"] = "changed");
        values.Count.ShouldBe(source.EndsWith("empty", StringComparison.Ordinal) ? 0 : 1);
    }
}
