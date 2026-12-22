using System.Runtime.InteropServices;
using Tracon.Package.Tests.Infrastructure;

namespace Tracon.Package.Tests;

/// <summary>
/// A tool whose method is an instance method runs from a published, trimmed, Native AOT executable. The code the
/// generator writes for it finds its target in the call's service scope without reflection; a generator unit test
/// never crosses the packed <c>analyzers/dotnet/cs/</c> boundary and never trims, so only a real
/// <c>PackageReference</c> consumer shows that.
/// </summary>
[Collection(RepositoryTreeGate.Name)]
public sealed class InstanceToolAotPackageTests(TemplateFixture fixture)
{
    [Fact]
    public async Task An_instance_method_tool_publishes_under_Native_AOT_without_a_trim_warning_and_runs()
    {
        using var dir = new TempDirectory();

        await InstanceToolAotConsumerProject.WriteAsync(fixture.Version, dir.Path);

        var rid = RuntimeInformation.RuntimeIdentifier;
        var publishDirectory = Path.Combine(dir.Path, "publish");

        // Restore and publish run as ONE command: a separate `dotnet restore` does not reliably add the
        // RID-specific ILCompiler runtime package to the consumer's package cache (the same constraint
        // ObjectToolAotPackageTests works under).
        var publishResult = await ProcessRunner.RunAsync(
            "dotnet",
            $"publish -c Release -r {rid} -o \"{publishDirectory}\"",
            dir.Path,
            TimeSpan.FromMinutes(10));

        publishResult.ExitCode.ShouldBe(0, publishResult.Combined);
        publishResult.Combined.ShouldNotContain("IL2026", Case.Sensitive, publishResult.Combined);
        publishResult.Combined.ShouldNotContain("IL3050", Case.Sensitive, publishResult.Combined);

        var executable = Path.Combine(publishDirectory, OperatingSystem.IsWindows() ? "Consumer.exe" : "Consumer");
        File.Exists(executable).ShouldBeTrue($"Expected a published executable at '{executable}'.{Environment.NewLine}{publishResult.Combined}");

        var runResult = await ProcessRunner.RunAsync(executable, string.Empty, dir.Path, TimeSpan.FromMinutes(1));

        runResult.ExitCode.ShouldBe(0, runResult.Combined);
        runResult.Combined.ShouldContain(InstanceToolAotConsumerProject.ExitedOkPrefix + "A via ", Case.Sensitive, runResult.Combined);
    }
}
