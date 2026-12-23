using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>A setup that cannot work stops the host at start instead of failing the first inspection.</summary>
public sealed class AzureContentSafetyOptionsValidatorTests
{
    [Fact]
    public void An_endpoint_and_a_key_pass()
        => Validate(Valid()).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("ftp://safety.example.test/")]
    [InlineData("https://safety.example.test/?x=1")]
    [InlineData("https://safety.example.test/#part")]
    public void A_missing_or_unusable_endpoint_fails(string? endpoint)
    {
        var options = Valid();
        options.Endpoint = endpoint is null ? null : new Uri(endpoint);

        Validate(options).FailureMessage.ShouldNotBeNull().ShouldContain("AzureContentSafetyOptions.Endpoint");
    }

    [Fact]
    public void A_missing_credential_fails()
    {
        var options = Valid();
        options.ApiKey = " ";

        Validate(options).FailureMessage.ShouldNotBeNull().ShouldContain("must give a credential");
    }

    [Fact]
    public void A_configuration_name_with_a_value_is_a_credential()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Secrets:Safety", "key")])
            .Build();
        var options = Valid();
        options.ApiKey = null;
        options.ApiKeyConfigurationName = "Secrets:Safety";

        new AzureContentSafetyOptionsValidator(configuration).Validate(null, options).Succeeded.ShouldBeTrue();
        new AzureContentSafetyOptionsValidator().Validate(null, options).Failed.ShouldBeTrue();
    }

    [Fact]
    public void An_audience_of_white_space_fails()
    {
        var options = Valid();
        options.Audience = "  ";

        Validate(options).FailureMessage.ShouldNotBeNull().ShouldContain("AzureContentSafetyOptions.Audience");
    }

    [Fact]
    public void A_credential_factory_needs_https_and_refuses_a_key_name()
    {
        var options = Valid();
        options.ApiKey = null;
        options.CredentialFactory = static () => new FixedCredential();
        Validate(options).Succeeded.ShouldBeTrue();

        options.Endpoint = new Uri("http://safety.example.test/");
        Validate(options).FailureMessage.ShouldNotBeNull().ShouldContain("https");

        options.Endpoint = new Uri("http://127.0.0.1:5000/");
        Validate(options).Succeeded.ShouldBeTrue();

        options.ApiKeyConfigurationName = "Secrets:Safety";
        Validate(options).FailureMessage.ShouldNotBeNull().ShouldContain("cannot be used with");
    }

    [Fact]
    public void All_three_checks_off_fails()
    {
        var options = Valid();
        options.PromptShields = false;
        options.TextModeration = false;
        options.ImageModeration = false;

        Validate(options).FailureMessage.ShouldNotBeNull().ShouldContain("inspect nothing");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(6, true)]
    [InlineData(7, false)]
    public void A_threshold_is_from_one_to_six(int threshold, bool valid)
    {
        var options = Valid();
        options.SeverityThreshold = threshold;
        Validate(options).Succeeded.ShouldBe(valid);

        options = Valid();
        options.ViolenceThreshold = threshold;
        Validate(options).Succeeded.ShouldBe(valid);
    }

    [Theory]
    [InlineData(nameof(AzureContentSafetyOptions.RequestTimeout))]
    [InlineData(nameof(AzureContentSafetyOptions.MaxRetries))]
    [InlineData(nameof(AzureContentSafetyOptions.MaxSegmentsPerText))]
    [InlineData(nameof(AzureContentSafetyOptions.VerdictCacheSize))]
    [InlineData(nameof(AzureContentSafetyOptions.VerdictCacheDuration))]
    public void A_value_out_of_range_names_its_member(string member)
    {
        var options = Valid();

        switch (member)
        {
            case nameof(AzureContentSafetyOptions.RequestTimeout):
                options.RequestTimeout = TimeSpan.Zero;
                break;
            case nameof(AzureContentSafetyOptions.MaxRetries):
                options.MaxRetries = 11;
                break;
            case nameof(AzureContentSafetyOptions.MaxSegmentsPerText):
                options.MaxSegmentsPerText = 0;
                break;
            case nameof(AzureContentSafetyOptions.VerdictCacheSize):
                options.VerdictCacheSize = -1;
                break;
            default:
                options.VerdictCacheDuration = TimeSpan.Zero;
                break;
        }

        Validate(options).FailureMessage.ShouldNotBeNull().ShouldContain($"AzureContentSafetyOptions.{member}");
    }

    [Fact]
    public void A_bad_setup_stops_the_host_at_start()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddTracon().AddAzureContentSafetyGuard();
        using var provider = services.BuildServiceProvider();

        var exception = Should.Throw<OptionsValidationException>(() => provider.RunStartupValidation());

        exception.Message.ShouldContain("AzureContentSafetyOptions.Endpoint");
    }

    private static AzureContentSafetyOptions Valid()
        => new() { Endpoint = new Uri("https://safety.example.test/"), ApiKey = "key" };

    private static ValidateOptionsResult Validate(AzureContentSafetyOptions options)
        => new AzureContentSafetyOptionsValidator().Validate(null, options);

    private sealed class FixedCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new("token", DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
