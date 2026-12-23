namespace Tracon.Core.UnitTests.Configuration;

/// <summary>
/// Every key of <c>Tracon:ContentGuard:AzureContentSafety</c> reaches <see cref="AzureContentSafetyOptions"/>.
/// </summary>
/// <remarks>
/// <see cref="AzureContentSafetyOptions.CredentialFactory"/> is a delegate; only code can set it, so no key names it.
/// </remarks>
public sealed class AzureContentSafetyOptionsBindingTests
{
    [Fact]
    public void Every_member_of_the_section_is_bound()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:ContentGuard:AzureContentSafety:Endpoint"] = "https://binding-probe.cognitiveservices.azure.com/",
            ["Tracon:ContentGuard:AzureContentSafety:ApiKey"] = "placeholder-not-a-credential",
            ["Tracon:ContentGuard:AzureContentSafety:ApiKeyConfigurationName"] = "Platform:Probe:Key",
            ["Tracon:ContentGuard:AzureContentSafety:Audience"] = "https://cognitiveservices.azure.us/.default",
            ["Tracon:ContentGuard:AzureContentSafety:PromptShields"] = "false",
            ["Tracon:ContentGuard:AzureContentSafety:TextModeration"] = "false",
            ["Tracon:ContentGuard:AzureContentSafety:ImageModeration"] = "false",
            ["Tracon:ContentGuard:AzureContentSafety:SeverityThreshold"] = "2",
            ["Tracon:ContentGuard:AzureContentSafety:HateThreshold"] = "1",
            ["Tracon:ContentGuard:AzureContentSafety:SelfHarmThreshold"] = "3",
            ["Tracon:ContentGuard:AzureContentSafety:SexualThreshold"] = "5",
            ["Tracon:ContentGuard:AzureContentSafety:ViolenceThreshold"] = "6",
            ["Tracon:ContentGuard:AzureContentSafety:RequestTimeout"] = "00:00:45",
            ["Tracon:ContentGuard:AzureContentSafety:MaxRetries"] = "7",
            ["Tracon:ContentGuard:AzureContentSafety:MaxSegmentsPerText"] = "33",
            ["Tracon:ContentGuard:AzureContentSafety:VerdictCacheSize"] = "11",
            ["Tracon:ContentGuard:AzureContentSafety:VerdictCacheDuration"] = "00:03:00",
        };

        var options = SectionBinding.BindWithoutValidation<AzureContentSafetyOptions>(
            values, static (builder, _) => builder.AddAzureContentSafetyGuard());

        options.Endpoint.ShouldBe(new Uri("https://binding-probe.cognitiveservices.azure.com/"));
        options.ApiKey.ShouldBe("placeholder-not-a-credential");
        options.ApiKeyConfigurationName.ShouldBe("Platform:Probe:Key");
        options.Audience.ShouldBe("https://cognitiveservices.azure.us/.default");
        options.PromptShields.ShouldBeFalse();
        options.TextModeration.ShouldBeFalse();
        options.ImageModeration.ShouldBeFalse();
        options.SeverityThreshold.ShouldBe(2);
        options.HateThreshold.ShouldBe(1);
        options.SelfHarmThreshold.ShouldBe(3);
        options.SexualThreshold.ShouldBe(5);
        options.ViolenceThreshold.ShouldBe(6);
        options.RequestTimeout.ShouldBe(TimeSpan.FromSeconds(45));
        options.MaxRetries.ShouldBe(7);
        options.MaxSegmentsPerText.ShouldBe(33);
        options.VerdictCacheSize.ShouldBe(11);
        options.VerdictCacheDuration.ShouldBe(TimeSpan.FromMinutes(3));
        OptionsKeyCoverage.ShouldCoverEveryMember(
            values, "Tracon:ContentGuard:AzureContentSafety", options, nameof(AzureContentSafetyOptions.CredentialFactory));
    }
}
