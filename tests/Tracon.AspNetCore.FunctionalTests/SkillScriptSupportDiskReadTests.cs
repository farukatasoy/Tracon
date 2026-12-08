using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The two reads of the skill roots - the names and hashes a run is compiled from, and the
/// full definitions the skill list shows - find the same skills.
/// </summary>
/// <remarks>
/// The support type takes its runner and options from the container, so the case builds a
/// host; nothing goes through HTTP.
/// </remarks>
public sealed class SkillScriptSupportDiskReadTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("tracon-disk-read-");

    [Fact]
    public async Task Both_reads_find_the_same_names_and_the_first_root_wins()
    {
        var first = Directory.CreateDirectory(Path.Combine(_scratch.FullName, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_scratch.FullName, "second")).FullName;
        Write(first, "shared", "FIRST-ROOT-3c55");
        Write(first, "only-first", "Only under the first root.");
        Write(second, "shared", "SECOND-ROOT-3c55");
        Write(second, "only-second", "Only under the second root.");

        await using var host = await TraconTestHost.StartAsync(builder => builder.UseSkillScripts(options =>
        {
            options.PlatformIsolationAcknowledged = true;
            options.SkillRoots.Add(first);
            options.SkillRoots.Add(second);
        }));

        var support = host.Services.GetRequiredService<SkillScriptSupport>();
        var hashes = await support.ReadDiskSkillsAsync(CancellationToken.None);
        var definitions = await support.ReadDiskSkillDefinitionsAsync(CancellationToken.None);

        definitions.Select(static skill => skill.Name).Order(StringComparer.Ordinal)
            .ShouldBe(hashes.Keys.Order(StringComparer.Ordinal));
        definitions.Count.ShouldBe(3);
        definitions.Single(static skill => string.Equals(skill.Name, "shared", StringComparison.Ordinal)).Description.ShouldBe("FIRST-ROOT-3c55");
        definitions.ShouldAllBe(static skill => skill.Origin == AgentSkillOrigin.Disk);
    }

    public void Dispose()
    {
        try
        {
            _scratch.Delete(recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Temp directory cleanup must not change the test's outcome.
        }
    }

    private static void Write(string root, string name, string description)
    {
        var skill = Directory.CreateDirectory(Path.Combine(root, name));

        File.WriteAllText(Path.Combine(skill.FullName, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\nAnswer.\n");
    }
}
