using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// The refusal the approval pre-check held for a call is claimed at the outermost layer of the tool chain, before any layer
/// that decides the call.
/// </summary>
/// <remarks>
/// A gate that refuses first (the budget, a fresh authorization refusal of a call whose held refusal is the validator's) never
/// asks for the held refusal; the claim at the chain's entry is what ends it with its call. The behaviour of the claim is in
/// <c>ToolGateRefusalsTests</c>; this pins where it is made, so a refactor that drops the call from the chain is caught.
/// </remarks>
public sealed class ToolGateRefusalClaimSiteTests
{
    [Fact]
    public void The_recording_layer_claims_the_held_refusal_before_it_runs_the_call()
    {
        var path = Path.Combine(FindRepositoryRoot(), "src", "Tracon.Core", "Tools", "CallRecordingAIFunction.cs");
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path);
        var root = tree.GetCompilationUnitRoot();

        var claims = FindCalls(root, "ToolGateRefusals", "Claim");
        var invokes = root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(static call => call.Expression is MemberAccessExpressionSyntax
            {
                Expression: BaseExpressionSyntax,
                Name.Identifier.ValueText: "InvokeCoreAsync",
            })
            .ToList();

        claims.ShouldNotBeEmpty("the outermost layer of the tool chain claims the held refusal");
        invokes.ShouldNotBeEmpty("the outermost layer invokes the wrapped tool");
        claims[0].SpanStart.ShouldBeLessThan(invokes[0].SpanStart, "the claim comes before the call reaches any deciding layer");
    }

    [Fact]
    public void Only_the_pre_check_releases_a_held_refusal_and_only_after_every_gate_allowed_the_call()
    {
        // Ending a refusal anywhere else (a refusing branch, a layer of the chain, a reader of the pending requests) could take
        // the refusal from the refused call itself, and the chain would then decide the call again with no one having approved it.
        var root = FindRepositoryRoot();
        var sites = new List<string>();
        var preCheckPath = Path.Combine(root, "src", "Tracon.Core", "Approvals", "ToolApprovalPreCheck.cs");
        List<InvocationExpressionSyntax>? preCheckReleases = null;
        List<InvocationExpressionSyntax>? preCheckHolds = null;

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
            var unit = tree.GetCompilationUnitRoot();
            var releases = FindCalls(unit, "ToolGateRefusals", "Release");

            if (releases.Count > 0)
            {
                sites.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
            }

            if (string.Equals(file, preCheckPath, StringComparison.Ordinal))
            {
                preCheckReleases = releases;
                preCheckHolds = FindCalls(unit, "ToolGateRefusals", "Hold");
            }
        }

        sites.ShouldBe(["src/Tracon.Core/Approvals/ToolApprovalPreCheck.cs"]);
        preCheckReleases.ShouldNotBeNull().ShouldHaveSingleItem("one call");
        preCheckHolds.ShouldNotBeNull().ShouldNotBeEmpty();
        preCheckReleases[0].SpanStart.ShouldBeGreaterThan(
            preCheckHolds.Max(static h => h.SpanStart),
            "after every branch that refuses");
    }

    private static List<InvocationExpressionSyntax> FindCalls(
        CompilationUnitSyntax unit,
        string typeName,
        string methodName)
    {
        var hasUsingStatic = unit.Usings.Any(u =>
            u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
            && u.Name is not null
            && (string.Equals(u.Name.ToString(), typeName, StringComparison.Ordinal)
                || u.Name.ToString().EndsWith("." + typeName, StringComparison.Ordinal)));

        var declaredInType = unit.DescendantNodes()
            .OfType<TypeDeclarationSyntax>()
            .Any(t => string.Equals(t.Identifier.ValueText, typeName, StringComparison.Ordinal));

        var matches = new List<InvocationExpressionSyntax>();

        foreach (var invocation in unit.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            switch (invocation.Expression)
            {
                case MemberAccessExpressionSyntax member
                    when string.Equals(member.Name.Identifier.ValueText, methodName, StringComparison.Ordinal)
                         && IsTargetType(member.Expression, typeName):
                    matches.Add(invocation);
                    break;

                case IdentifierNameSyntax id
                    when (hasUsingStatic || declaredInType)
                         && string.Equals(id.Identifier.ValueText, methodName, StringComparison.Ordinal):
                    matches.Add(invocation);
                    break;
            }
        }

        return matches;
    }

    private static bool IsTargetType(ExpressionSyntax expression, string typeName) => expression switch
    {
        IdentifierNameSyntax id => string.Equals(id.Identifier.ValueText, typeName, StringComparison.Ordinal),
        MemberAccessExpressionSyntax member => string.Equals(member.Name.Identifier.ValueText, typeName, StringComparison.Ordinal),
        _ => false,
    };

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tracon.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException(
                $"Repository root not found. Searched upwards from '{AppContext.BaseDirectory}' for Tracon.slnx.");
    }
}
