using Tracon.Cli.FunctionalTests.Infrastructure;

namespace Tracon.Cli.FunctionalTests;

/// <summary>
/// The commands that call a server, and the one that writes the gate skill, refuse an argument they do not take before they do
/// anything, as the database commands do.
/// </summary>
/// <remarks>
/// They used to skip it. <c>tracon eval --min-pas-rate 0.9</c> ran the suite without its quality gate and exited <c>0</c>, so a
/// pipeline read a misspelled gate as a passed one.
/// </remarks>
[Collection(nameof(CliTestGroup))]
public sealed class CommandArgumentRuleTests : IDisposable
{
    // Nothing listens here: a command that goes on to its request exits 2, not 1.
    private const string ClosedPort = "http://127.0.0.1:1/tracon/";

    private readonly string _root = Directory.CreateTempSubdirectory("tracon-cli-arguments-").FullName;

    public static TheoryData<string, string> Refused()
        => new()
        {
            { $"eval --url {ClosedPort} --suite smoke --min-pas-rate 0.9", "Unknown option '--min-pas-rate'" },
            { $"eval --url {ClosedPort} --suite smoke --model gpt", "Unknown option '--model'" },
            { $"eval --url {ClosedPort} --suite smoke --min-pass-rate", "--min-pass-rate needs a value" },
            { $"eval --url {ClosedPort} --suite smoke --min-pass-rate --json", "--min-pass-rate needs a value" },
            { $"eval --url {ClosedPort} --suite smoke --min-pass-rate=0.9", "Write '--min-pass-rate <value>'" },
            { $"eval --url {ClosedPort} --suite smoke --max-failures 1 --max-failures 9", "'--max-failures' is given more than once" },
            { $"eval --url {ClosedPort} --suite smoke canary-argument-value", "belongs to no option" },
            { $"health --url {ClosedPort} --jsn", "Unknown option '--jsn'" },
            { $"health --url {ClosedPort} status", "belongs to no option" },
            { $"export --url {ClosedPort} --agents support", "Unknown option '--agents'" },
            { $"export --url {ClosedPort} --types agents --types skills", "'--types' is given more than once" },
            { $"export --url {ClosedPort} --agent", "--agent needs a value" },
            { $"import --url {ClosedPort} --file FILE --aply", "Unknown option '--aply'" },
            { $"import --url {ClosedPort} --file FILE --apply yes", "--apply takes no value" },
            { "agent-skill --output ROOT --forse", "Unknown option '--forse'" },
            { "agent-skill --output ROOT --format --json", "--format needs a value" },
        };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task An_argument_the_command_does_not_take_is_a_usage_error_and_nothing_is_done(string command, string message)
    {
        var file = Path.Combine(_root, "bundle.json");
        await File.WriteAllTextAsync(file, "{}", TestContext.Current.CancellationToken);

        var result = await CliRunner.RunAsync(
            [.. command.Split(' ').Select(argument => argument switch { "FILE" => file, "ROOT" => _root, _ => argument })]);

        result.ExitCode.ShouldBe(1, result.Combined);
        result.StandardError.ShouldContain(message, Case.Sensitive);
        result.Combined.ShouldNotContain("canary-argument-value");
        Directory.GetFileSystemEntries(_root).ShouldBe([file], "the command wrote nothing");
    }

    [Fact]
    public async Task The_options_of_export_that_repeat_are_still_read_every_time()
    {
        await using var host = await RealHttpHost.StartAsync();

        var result = await CliRunner.RunAsync(
            "export", "--url", host.BaseAddress.ToString(), "--agent", "no-such-a", "--agent", "no-such-b", "--workflow", "no-such-c");

        // The server read all three names: it answers for them, and the command reports its answer.
        result.ExitCode.ShouldNotBe(1, result.Combined);
        result.StandardError.ShouldNotContain("more than once");
    }

    [Theory]
    [InlineData("health")]
    [InlineData("eval")]
    [InlineData("export")]
    [InlineData("import")]
    [InlineData("agent-skill")]
    public async Task Help_after_a_command_prints_the_usage_and_does_nothing(string command)
    {
        var result = await CliRunner.RunAsync(command, "--output", _root, "--help");

        result.ExitCode.ShouldBe(0, result.Combined);
        result.StandardOutput.ShouldContain("Usage:");
        result.StandardError.ShouldBeEmpty();
        Directory.GetFileSystemEntries(_root).ShouldBeEmpty();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
