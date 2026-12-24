using System.Text.Json;
using Tracon.Package.Tests.Infrastructure;

namespace Tracon.Package.Tests;

/// <summary>
/// The version every template and consumer test restores is the one the shared
/// <see cref="TemplateFixture"/> pack produced from the git height - never the
/// <see cref="ReleaseArtifactFixture.Version"/> stamp another fixture forced
/// onto an earlier pack.
/// </summary>
/// <remarks>
/// 🚨 Measured 2026-09-24: the fixture used to take the NEWEST
/// <c>Tracon.&lt;version&gt;.nupkg</c> in the feed. An incremental pack skips the
/// meta package when nothing it packs changed (it has no build output, and the
/// version is not a file input), so on the second run in a row the
/// <c>1.0.0-preview.1</c> left by the previous run's release pack was newer and
/// the fixture resolved it: every template test installed the preview.1 template
/// and restored the LOCAL preview.1 in place of the packages of this commit.
/// </remarks>
public sealed class TemplateFixtureVersionTests(TemplateFixture fixture)
{
    [Fact]
    public void The_fixture_resolves_the_height_version_not_a_forced_release_stamp()
    {
        string.Equals(fixture.Version, ReleaseArtifactFixture.Version, StringComparison.Ordinal).ShouldBeFalse(
            $"The template fixture resolved {fixture.Version}, the version ReleaseArtifactFixture forces, not the one its own pack produced.");

        File.Exists(Path.Combine(RepoPaths.PackageReleaseDirectory, $"Tracon.Templates.{fixture.Version}.nupkg"))
            .ShouldBeTrue($"Tracon.Templates.{fixture.Version}.nupkg is not in the local feed.");
    }

    /// <summary>
    /// A consumer restores into the folder of this run and nowhere else. In the shared folder two worktrees at the same git
    /// height hold one version of each package between them, and each took the other's away.
    /// </summary>
    /// <remarks>
    /// The configuration above the consumer names a fallback folder, as the machine-wide configuration of a Visual Studio
    /// installation does: NuGet reads packages from it too, so the consumer's own configuration has to drop it.
    /// </remarks>
    [Fact]
    public async Task A_consumer_restores_the_packages_into_the_folder_of_this_run()
    {
        using var machine = new TempDirectory();
        var fallback = Directory.CreateDirectory(Path.Combine(machine.Path, "fallback")).FullName;
        await File.WriteAllTextAsync(Path.Combine(machine.Path, "NuGet.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <fallbackPackageFolders>
                <add key="machine" value="{fallback}" />
              </fallbackPackageFolders>
            </configuration>
            """, TestContext.Current.CancellationToken);

        var directory = Directory.CreateDirectory(Path.Combine(machine.Path, "consumer")).FullName;
        await TemplateFixture.WriteLocalNuGetConfigAsync(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "Consumer.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Tracon.Abstractions" Version="{fixture.Version}" />
              </ItemGroup>

            </Project>
            """, TestContext.Current.CancellationToken);

        var restore = await ProcessRunner.RunAsync("dotnet", "restore", directory, TimeSpan.FromMinutes(5));

        restore.ExitCode.ShouldBe(0, restore.Combined);
        Directory.Exists(Path.Combine(fixture.PackagesDirectory, "tracon.abstractions", fixture.Version)).ShouldBeTrue();

        using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(directory, "obj", "project.assets.json"), TestContext.Current.CancellationToken));

        assets.RootElement.GetProperty("packageFolders").EnumerateObject()
            .Select(static folder => Path.TrimEndingDirectorySeparator(folder.Name))
            .ShouldBe([fixture.PackagesDirectory]);
    }
}
