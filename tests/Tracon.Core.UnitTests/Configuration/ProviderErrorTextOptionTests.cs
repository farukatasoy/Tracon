namespace Tracon.Core.UnitTests.Configuration;

/// <summary>
/// The setting that puts a provider's words in a failed run's error message is off until configuration turns it on, reads
/// like any other flag, and stops the host at start when its value is not a flag.
/// </summary>
public sealed class ProviderErrorTextOptionTests
{
    private const string Key = "Tracon:Observability:RecordProviderErrorText";

    private static Dictionary<string, string?> Config(string value)
        => new(StringComparer.Ordinal) { [Key] = value };

    [Fact]
    public void It_is_off_by_default_and_independent_of_the_content_switch()
    {
        var options = new TraconOptions().Observability;

        options.RecordProviderErrorText.ShouldBeFalse();
        options.RecordSensitiveData.ShouldBeFalse();
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void It_binds_from_configuration(string value, bool expected)
    {
        var options = SectionBinding.Bind<TraconOptions>(Config(value)).Observability;

        options.RecordProviderErrorText.ShouldBe(expected);
        options.RecordSensitiveData.ShouldBeFalse("turning the text on does not turn the content switch on");
    }

    [Fact]
    public void A_value_that_is_not_a_flag_fails_at_startup_and_names_the_key()
    {
        var failure = SectionBinding.FailsAtStartup(Config("maybe"));

        failure.Message.ShouldContain(Key);
        failure.Message.ShouldContain("'maybe'");
    }
}
