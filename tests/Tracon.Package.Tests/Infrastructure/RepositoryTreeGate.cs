namespace Tracon.Package.Tests.Infrastructure;

/// <summary>
/// Groups every test that packs or builds a project INSIDE this repository's
/// own <c>src/</c> tree, as opposed to an isolated temp consumer project.
/// </summary>
/// <remarks>
/// xUnit runs different collections in parallel by default. <see cref="PackCleanlinessGateTests"/>
/// dirties the real working tree (an untracked marker file) for the span of a
/// single pack/build call; a concurrently running <c>dotnet pack</c> against
/// the same tree - <see cref="ReleaseArtifactFixture"/>'s, for instance -
/// would observe that marker and fail with TRACON0004 for a reason that
/// has nothing to do with it. Members of this collection run sequentially
/// relative to each other. Every OTHER test class in this project builds only
/// in isolated temp directories outside this repository (a <c>dotnet pack</c>
/// there is not even inside a git work tree, so the gate does not apply) and
/// does not need this collection.
/// <para>
/// A Native AOT publish is a member although its project is outside the
/// repository: the path of the symbol file in a packed assembly points into
/// this repository's <c>artifacts/obj</c>, and <c>ilc</c> reads that file.
/// A pack that recompiles the project at the same time made the publish fail,
/// once as a file in use and once as a crash of <c>ilc</c>.
/// </para>
/// <para>
/// The collection owns the one <see cref="ReleaseArtifactFixture"/> pack.
/// <see cref="ReleaseArtifactTests"/> reads its packages, and
/// <see cref="MixedVersionGraphTests"/> restores its release stamp next to
/// the <see cref="TemplateFixture"/> stamp; as a class fixture each of the two
/// would pack the whole solution again.
/// </para>
/// </remarks>
[CollectionDefinition(Name)]
public sealed class RepositoryTreeGate : ICollectionFixture<ReleaseArtifactFixture>
{
    public const string Name = "Repository tree";
}
