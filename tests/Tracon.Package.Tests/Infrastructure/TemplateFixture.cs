namespace Tracon.Package.Tests.Infrastructure;

/// <summary>
/// The one-time setup shared by all template tests: packs the solution
/// (populating <c>artifacts/package/release</c> as a local NuGet feed),
/// resolves the package version, and installs the packed template with
/// <c>dotnet new install</c>.
/// </summary>
/// <remarks>
/// The generated projects resolve Tracon from the local feed. Installing the
/// packed template is intentional: it verifies the version stamped into the
/// package instead of bypassing that behavior through a source-directory
/// install or an explicit <c>--TraconVersion</c> argument.
/// <para>
/// 🚨 <strong>The run has a package folder and a template store of its own.</strong> MinVer derives the version from the
/// git height, so every pack between two commits - and every pack of another worktree at the same height - produces the
/// SAME version string. NuGet extracts a version into a package folder ONCE and never unpacks a rebuilt <c>.nupkg</c> of
/// that version again. In the shared folder (<c>~/.nuget/packages</c>, or <c>NUGET_PACKAGES</c>) a consumer test therefore
/// compiled against the first pack of the day, and deleting the version from there first, as this fixture used to, took
/// the packages of a run in another worktree away under it. The template store (<c>~/.templateengine</c>) is per user too:
/// one run uninstalled the template another was about to use.
/// </para>
/// </remarks>
public sealed class TemplateFixture : IAsyncLifetime
{
    private static readonly TimeSpan PackTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The version shared by all Tracon packages in the solution.</summary>
    public string Version { get; private set; } = string.Empty;

    private readonly TempDirectory _run = new();

    /// <summary>The package folder of this run: every consumer project of these tests restores into it.</summary>
    public string PackagesDirectory => Path.Combine(_run.Path, "packages");

    private string TemplatePackagePath { get; set; } = string.Empty;

    // The template store of this run, in place of the user's.
    private string HiveOption => $"--debug:custom-hive \"{Path.Combine(_run.Path, "templates")}\"";

    // The folder the repository's own restore filled. Read as a package SOURCE, it saves a run that starts with an empty
    // package folder the download of every third-party package.
    private static string SharedPackagesDirectory
        => Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    public async ValueTask InitializeAsync()
    {
        // TraconSkipCleanWorkingTreeCheck: same reasoning as
        // ReleaseArtifactFixture - this pack backs a local test feed, it is
        // never what a `v*` tag actually publishes.
        var packResult = await ProcessRunner.RunAsync(
            "dotnet",
            $"pack \"{RepoPaths.PackableSolutionFilter}\" -c Release -p:TraconSkipCleanWorkingTreeCheck=true",
            timeout: PackTimeout);

        if (packResult.ExitCode != 0)
        {
            throw new InvalidOperationException($"'dotnet pack' failed:{Environment.NewLine}{packResult.Combined}");
        }

        Version = await ResolvePackedVersionAsync();
        TemplatePackagePath = Path.Combine(
            RepoPaths.PackageReleaseDirectory,
            $"Tracon.Templates.{Version}.nupkg");

        if (!File.Exists(TemplatePackagePath))
        {
            throw new InvalidOperationException($"Packed template not found: '{TemplatePackagePath}'.");
        }

        // Every consumer project restores into this run's folder from here on; the pack above used the shared one.
        ProcessRunner.OutsideRepositoryEnvironment =
            new Dictionary<string, string>(StringComparer.Ordinal) { ["NUGET_PACKAGES"] = PackagesDirectory };

        var installResult = await ProcessRunner.RunAsync(
            "dotnet",
            $"new install \"{TemplatePackagePath}\" {HiveOption}",
            timeout: InstallTimeout);

        if (installResult.ExitCode != 0)
        {
            throw new InvalidOperationException($"'dotnet new install' failed:{Environment.NewLine}{installResult.Combined}");
        }
    }

    public ValueTask DisposeAsync()
    {
        _run.Dispose();

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Writes a <c>NuGet.config</c> to the given directory that declares the
    /// local package feed (<c>artifacts/package/release</c>) alongside nuget.org.
    /// </summary>
    /// <remarks>
    /// The Tracon packages come from the local feed only. The shared package folder is the third source, for everything
    /// else, and it holds Tracon packages of earlier packs under versions this run may produce again. The fallback folders
    /// are cleared because a Visual Studio installation adds one for the whole machine, and NuGet reads packages from it.
    /// </remarks>
    public static async Task WriteLocalNuGetConfigAsync(string directory)
    {
        Directory.CreateDirectory(SharedPackagesDirectory);

        var content = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                <add key="tracon-local" value="{RepoPaths.PackageReleaseDirectory}" />
                <add key="shared-packages" value="{SharedPackagesDirectory}" />
              </packageSources>
              <fallbackPackageFolders>
                <clear />
              </fallbackPackageFolders>
              <packageSourceMapping>
                <clear />
                <packageSource key="tracon-local">
                  <package pattern="Tracon" />
                  <package pattern="Tracon.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
                <packageSource key="shared-packages">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """;

        await File.WriteAllTextAsync(Path.Combine(directory, "NuGet.config"), content);
    }

    /// <summary>
    /// Runs <c>dotnet new tracon-api</c>; a <c>NuGet.config</c> pointing at the
    /// packed version is written to the target directory beforehand.
    /// </summary>
    /// <remarks>
    /// <c>--no-update-check</c> is required, not an optimization. Without it the
    /// command asks the package source for a newer template version AFTER it
    /// wrote the project, and does not exit until the source answers. Measured
    /// 2026-12-20: one run hung for the whole two-minute timeout with "was
    /// created successfully" already printed; against a source that accepts the
    /// connection and stays silent the command never exits, and with the flag
    /// it opens no connection at all. <c>dotnet new sln</c>, <c>install</c> from
    /// a local package and <c>uninstall</c> open none either way.
    /// <c>TemplateNetworkTests</c> keeps this closed.
    /// </remarks>
    public async Task<ProcessResult> NewAsync(
        string name,
        string outputDirectory,
        string extraArgs = "",
        IReadOnlyDictionary<string, string>? environment = null)
    {
        if (string.IsNullOrEmpty(Version))
        {
            throw new InvalidOperationException("The packed template fixture has not been initialized.");
        }

        Directory.CreateDirectory(outputDirectory);
        await WriteLocalNuGetConfigAsync(outputDirectory);

        return await ProcessRunner.RunAsync(
            "dotnet",
            $"new tracon-api -n {name} -o \"{outputDirectory}\" --skip-restore --no-update-check {HiveOption} {extraArgs}",
            timeout: InstallTimeout,
            environment: environment);
    }

    private static string MetaProjectPath => Path.Combine(RepoPaths.Root, "src", "Tracon", "Tracon.csproj");

    /// <summary>The version the pack above stamped: MinVer's answer for this commit.</summary>
    /// <remarks>
    /// 🚨 <strong>Asked of MinVer, never read off the newest file in the feed.</strong>
    /// An incremental pack SKIPS the meta package when nothing it packs changed
    /// (it has no build output, and the version is not a file input), so its
    /// <c>.nupkg</c> keeps the timestamp of an older pack. Measured 2026-09-24:
    /// on the second run in a row the <c>Tracon.1.0.0-preview.1.nupkg</c> left
    /// by the previous run's <see cref="ReleaseArtifactFixture"/> was the newest
    /// file, this fixture resolved <c>1.0.0-preview.1</c>, installed that
    /// template, and every template test restored the LOCAL preview.1 in place of
    /// the packages of this commit. <c>TemplateFixtureVersionTests</c> keeps this closed.
    /// The query runs in the same environment as the pack, so an ambient
    /// <c>MinVerVersionOverride</c> reaches both.
    /// </remarks>
    private static async Task<string> ResolvePackedVersionAsync()
    {
        var result = await ProcessRunner.RunAsync(
            "dotnet",
            $"msbuild \"{MetaProjectPath}\" -t:MinVer -getProperty:PackageVersion -p:Configuration=Release -nologo",
            timeout: InstallTimeout);

        var version = result.StandardOutput.Trim();

        if (result.ExitCode != 0 || version.Length == 0 || version.Contains(' ', StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"MinVer did not report the package version of '{MetaProjectPath}':{Environment.NewLine}{result.Combined}");
        }

        if (!File.Exists(Path.Combine(RepoPaths.PackageReleaseDirectory, $"Tracon.{version}.nupkg")))
        {
            throw new InvalidOperationException(
                $"The pack reported version {version}, but 'Tracon.{version}.nupkg' is not under '{RepoPaths.PackageReleaseDirectory}'.");
        }

        return version;
    }
}
