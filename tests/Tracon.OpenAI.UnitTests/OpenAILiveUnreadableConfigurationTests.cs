using Tracon.OpenAI.UnitTests.Infrastructure;
using Tracon.ProviderCore.Tests;

namespace Tracon.OpenAI.UnitTests;

/// <summary>
/// A value under <c>Tracon:Providers:OpenAI:Live</c> that the binder cannot read stops the host at startup
/// and is named by its full key.
/// </summary>
/// <remarks>
/// <para>
/// <c>UseOpenAILive</c> registers its own check: the live options are not the provider options, and
/// <c>UseOpenAI</c> registers the check only for those. Every case goes through the container a host builds
/// (<c>UseOpenAI(key).UseOpenAILive(section)</c>) and <c>IAsyncStartupValidator</c>. The probe reflects over
/// <see cref="OpenAILiveOptions"/>, so a scalar added later is covered the day it is added.
/// </para>
/// <para>
/// The probe has no exemption list: the binder reads every scalar of <see cref="OpenAILiveOptions"/>.
/// The properties it skips are text and an address; the address has its own case, because the shared
/// probe also serves providers whose endpoint reader lets a relative address through to the validator.
/// </para>
/// </remarks>
public sealed class OpenAILiveUnreadableConfigurationTests
{
    private static readonly ProviderConfiguration<OpenAILiveOptions> Provider = new(
        OpenAILiveOptions.SectionName,
        new Dictionary<string, string?>(StringComparer.Ordinal),
        static (builder, section) => builder.UseOpenAI(TestData.ApiKey).UseOpenAILive(section),
        static (builder, configure) => builder.UseOpenAILive(configure));

    [Fact]
    public void Every_scalar_stops_the_host_when_its_text_cannot_be_read()
        => UnreadableProviderConfiguration.EveryScalarStopsTheHost(Provider);

    [Fact]
    public void A_valid_configuration_starts_cleanly()
        => Provider.StartsCleanly([]).Model.ShouldBe(new OpenAILiveOptions().Model);

    [Fact]
    public void A_timeout_of_30s_is_refused_and_named()
    {
        var failure = Provider.FailsAtStartup((nameof(OpenAILiveOptions.Timeout), "30s"));

        failure.Message.ShouldContain(
            "Tracon:Providers:OpenAI:Live:Timeout is '30s', which is not a time span written [days.]hh:mm:ss, such as 00:00:30 or 2.00:00:00 (hours run from 0 to 23; a bare number is not accepted). " +
            "Write a valid value, or remove the key to keep the default.");
    }

    [Fact]
    public void An_unreadable_character_limit_is_refused_and_named()
    {
        var failure = Provider.FailsAtStartup((nameof(OpenAILiveOptions.MaxAppendCharacters), "1k"));

        failure.Message.ShouldContain("Tracon:Providers:OpenAI:Live:MaxAppendCharacters is '1k', which is not a 32-bit whole number.");
    }

    [Fact]
    public void An_endpoint_that_is_not_an_absolute_address_is_refused_and_named()
    {
        // Uri.TryCreate(text, UriKind.Absolute) alone kept the default for this text, and the live session
        // went to api.openai.com while the operator believed it went to their own gateway.
        var failure = Provider.FailsAtStartup((nameof(OpenAILiveOptions.Endpoint), "gateway.internal/v1"));

        failure.Message.ShouldContain(
            "Tracon:Providers:OpenAI:Live:Endpoint is 'gateway.internal/v1', which is not an absolute address such as https://example.com/.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_text_means_not_given_and_the_host_starts(string blank)
        => UnreadableProviderConfiguration.BlankTextKeepsEveryDefault(Provider, blank);

    [Fact]
    public void A_readable_value_with_white_space_around_it_is_read()
    {
        var options = Provider.StartsCleanly(
        [
            (nameof(OpenAILiveOptions.Timeout), " 00:01:30 "),
            (nameof(OpenAILiveOptions.MaxAppendCharacters), " 800 "),
        ]);

        options.Timeout.ShouldBe(TimeSpan.FromSeconds(90));
        options.MaxAppendCharacters.ShouldBe(800);
    }

    [Fact]
    public void A_timeout_assigned_in_the_configure_callback_after_binding_wins_over_an_unreadable_value()
    {
        var options = Provider.StartsCleanly(
            [(nameof(OpenAILiveOptions.Timeout), "30s")],
            static options => options.Timeout = TimeSpan.FromSeconds(45));

        options.Timeout.ShouldBe(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void Every_scalar_assigned_in_code_after_binding_wins_over_an_unreadable_value()
        => UnreadableProviderConfiguration.CodeAssignedScalarsWinOverUnreadableText(Provider);

    [Theory]
    [InlineData(nameof(OpenAILiveOptions.Voice))]
    public void A_text_of_only_white_space_stops_the_host(string member)
        => UnreadableProviderConfiguration.WhiteSpaceTextStopsTheHost(Provider, member);
}
