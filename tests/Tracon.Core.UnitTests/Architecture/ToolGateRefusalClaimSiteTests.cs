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
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Tracon.Core", "Tools", "CallRecordingAIFunction.cs"));

        var claim = source.IndexOf("ToolGateRefusals.Claim(", StringComparison.Ordinal);
        var invoke = source.IndexOf("base.InvokeCoreAsync(", StringComparison.Ordinal);

        claim.ShouldBeGreaterThan(-1, "the outermost layer of the tool chain claims the held refusal");
        claim.ShouldBeLessThan(invoke, "the claim comes before the call reaches any deciding layer");
    }

    [Fact]
    public void Only_the_pre_check_releases_a_held_refusal_and_only_after_every_gate_allowed_the_call()
    {
        // Ending a refusal anywhere else (a refusing branch, a layer of the chain, a reader of the pending requests) could take
        // the refusal from the refused call itself, and the chain would then decide the call again with no one having approved it.
        var root = FindRepositoryRoot();
        var sites = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(static file => File.ReadAllText(file).Contains("ToolGateRefusals.Release(", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .ToList();

        sites.ShouldBe(["src/Tracon.Core/Approvals/ToolApprovalPreCheck.cs"]);

        var source = File.ReadAllText(Path.Combine(root, "src", "Tracon.Core", "Approvals", "ToolApprovalPreCheck.cs"));
        var release = source.IndexOf("ToolGateRefusals.Release(", StringComparison.Ordinal);

        source.IndexOf("ToolGateRefusals.Release(", release + 1, StringComparison.Ordinal).ShouldBe(-1, "one call");
        release.ShouldBeGreaterThan(source.LastIndexOf("ToolGateRefusals.Hold(", StringComparison.Ordinal), "after every branch that refuses");
    }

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
