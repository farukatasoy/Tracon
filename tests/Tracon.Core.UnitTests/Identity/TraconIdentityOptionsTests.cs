using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Core.UnitTests.Identity;

/// <summary>
/// The wire identity: one name derives every header, sub-protocol, key prefix and implementation name; a value set on
/// its own wins; a value the HTTP stack would refuse, or one that splits a header, stops the host.
/// </summary>
public sealed class TraconIdentityOptionsTests
{
    [Fact]
    public void The_default_identity_keeps_every_name_the_library_always_sent()
    {
        var identity = new TraconIdentityOptions();

        identity.EffectiveHeaderPrefix.ShouldBe("X-Tracon");
        identity.EffectiveTenantHeaderName.ShouldBe("X-Tracon-Tenant");
        identity.EffectiveTargetTenantHeaderName.ShouldBe("X-Tracon-Target-Tenant");
        identity.EffectiveUnresolvedConversationsHeaderName.ShouldBe("X-Tracon-Unresolved-Conversations");
        identity.EffectiveWebhookEventHeaderName.ShouldBe(WebhookSigner.EventHeader);
        identity.EffectiveWebhookDeliveryHeaderName.ShouldBe(WebhookSigner.DeliveryHeader);
        identity.EffectiveWebhookTimestampHeaderName.ShouldBe(WebhookSigner.TimestampHeader);
        identity.EffectiveWebhookSignatureHeaderName.ShouldBe(WebhookSigner.SignatureHeader);
        identity.EffectiveUserAgent.ShouldBe("Tracon/1.0");
        identity.EffectiveApiKeyPrefix.ShouldBe("ap_");
        identity.EffectiveVoiceSubProtocol.ShouldBe(VoiceConversationProtocol.SubProtocol);
        identity.EffectiveVoiceTokenSubProtocolPrefix.ShouldBe(VoiceConversationProtocol.TokenSubProtocolPrefix);
        identity.EffectiveMcpServerName.ShouldBe("tracon");
        identity.EffectiveAGUIRunEventName.ShouldBe("tracon.run");
        identity.EffectiveAGUIClientCallWithheldEventName.ShouldBe(RunEventCustomTypes.ClientCallWithheld, "the default wire name is the stored type");
        identity.EffectiveMcpClientName.ShouldBe("tracon");
        identity.EffectiveMcpServerVersion.ShouldBe("1.0.0");
        identity.EffectiveMcpClientVersion.ShouldBe("1.0.0");
        identity.EffectiveMcpToolNamePrefix.ShouldBe("tracon");
    }

    [Fact]
    public void One_name_derives_every_surface()
    {
        var identity = new TraconIdentityOptions { Name = "acme-ai" };

        identity.EffectiveTenantHeaderName.ShouldBe("X-Acme-Ai-Tenant");
        identity.EffectiveTargetTenantHeaderName.ShouldBe("X-Acme-Ai-Target-Tenant");
        identity.EffectiveWebhookSignatureHeaderName.ShouldBe("X-Acme-Ai-Signature");
        identity.EffectiveUserAgent.ShouldBe("Acme-Ai/1.0");
        identity.EffectiveApiKeyPrefix.ShouldBe("acme_ai_");
        identity.EffectiveVoiceSubProtocol.ShouldBe("acme-ai.voice.v1");
        identity.EffectiveVoiceTokenSubProtocolPrefix.ShouldBe("acme-ai.token.");
        identity.EffectiveMcpServerName.ShouldBe("acme-ai");
        identity.EffectiveAGUIRunEventName.ShouldBe("acme-ai.run");
        identity.EffectiveAGUIClientCallWithheldEventName.ShouldBe("acme-ai.client_call_withheld");
        identity.EffectiveMcpClientName.ShouldBe("acme-ai");
        identity.EffectiveMcpToolNamePrefix.ShouldBe("acme-ai");
    }

    [Fact]
    public void The_default_name_in_another_letter_case_still_keeps_the_ap_prefix()
        => new TraconIdentityOptions { Name = "Tracon" }.EffectiveApiKeyPrefix.ShouldBe("ap_");

    [Fact]
    public void A_value_set_on_its_own_wins_over_the_derived_one()
    {
        var identity = new TraconIdentityOptions
        {
            Name = "acme",
            HeaderPrefix = "X-Corp-",
            ProtocolPrefix = "corp",
            ApiKeyPrefix = "ck_",
            UserAgent = "Corp-Hooks/2.1 (+https://corp.example)",
            McpServerName = "corp-server",
            McpServerVersion = "7",
            McpClientName = "corp-client",
            McpClientVersion = "8",
        };

        identity.EffectiveHeaderPrefix.ShouldBe("X-Corp", "the trailing '-' is trimmed");
        identity.EffectiveTargetTenantHeaderName.ShouldBe("X-Corp-Target-Tenant");
        identity.EffectiveVoiceSubProtocol.ShouldBe("corp.voice.v1");
        identity.EffectiveAGUIRunEventName.ShouldBe("corp.run");
        identity.EffectiveApiKeyPrefix.ShouldBe("ck_");
        identity.EffectiveUserAgent.ShouldBe("Corp-Hooks/2.1 (+https://corp.example)");
        identity.EffectiveMcpServerName.ShouldBe("corp-server");
        identity.EffectiveMcpServerVersion.ShouldBe("7");
        identity.EffectiveMcpClientName.ShouldBe("corp-client");
        identity.EffectiveMcpClientVersion.ShouldBe("8");
    }

    [Fact]
    public void Every_value_is_read_from_the_identity_section()
    {
        using var provider = BuildTracon(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:Identity:Name"] = "acme",
            ["Tracon:Identity:HeaderPrefix"] = "X-Corp",
            ["Tracon:Identity:ProtocolPrefix"] = "corp",
            ["Tracon:Identity:ApiKeyPrefix"] = "ck_",
            ["Tracon:Identity:UserAgent"] = "Corp/3",
            ["Tracon:Identity:McpServerName"] = "s",
            ["Tracon:Identity:McpServerVersion"] = "2",
            ["Tracon:Identity:McpClientName"] = "c",
            ["Tracon:Identity:McpClientVersion"] = "3",
        });

        var identity = provider.GetRequiredService<IOptions<TraconOptions>>().Value.Identity;

        identity.Name.ShouldBe("acme");
        identity.HeaderPrefix.ShouldBe("X-Corp");
        identity.ProtocolPrefix.ShouldBe("corp");
        identity.ApiKeyPrefix.ShouldBe("ck_");
        identity.UserAgent.ShouldBe("Corp/3");
        identity.McpServerName.ShouldBe("s");
        identity.McpServerVersion.ShouldBe("2");
        identity.McpClientName.ShouldBe("c");
        identity.McpClientVersion.ShouldBe("3");
    }

    [Theory]
    [InlineData("Name", "", "Identity.Name")]
    [InlineData("Name", "   ", "Identity.Name")]
    [InlineData("Name", "acme corp", "Identity.Name")]
    [InlineData("Name", "1acme", "Identity.Name")]
    [InlineData("Name", "acme\r\nX-Injected: 1", "Identity.Name")]
    [InlineData("Name", "abcdefghijklmnopqrstuvwxyzabcdefg", "Identity.Name")]
    [InlineData("Name", "abcdefghijklmnopqrstuvw", "Identity.ApiKeyPrefix")]
    [InlineData("HeaderPrefix", "X Acme", "Identity.HeaderPrefix")]
    [InlineData("HeaderPrefix", "X-Acme\n", "Identity.HeaderPrefix")]
    [InlineData("ProtocolPrefix", "Acme", "Identity.ProtocolPrefix")]
    [InlineData("ProtocolPrefix", "acme.v1", "Identity.ProtocolPrefix")]
    [InlineData("ApiKeyPrefix", "acme", "Identity.ApiKeyPrefix")]
    [InlineData("ApiKeyPrefix", "Acme_", "Identity.ApiKeyPrefix")]
    [InlineData("ApiKeyPrefix", "_", "Identity.ApiKeyPrefix")]
    [InlineData("ApiKeyPrefix", "abcdefghijklmnopq_", "Identity.ApiKeyPrefix")]
    [InlineData("UserAgent", "Acme/1.0\r\nX-Injected: 1", "Identity.UserAgent")]
    [InlineData("UserAgent", "Acme/", "Identity.UserAgent")]
    [InlineData("UserAgent", "  ", "Identity.UserAgent")]
    [InlineData("McpServerName", "  ", "Identity.McpServerName")]
    [InlineData("McpClientVersion", "1\u00070", "Identity.McpClientVersion")]
    public void A_value_outside_its_rule_stops_the_host(string member, string value, string named)
    {
        var options = new TraconOptions();
        typeof(TraconIdentityOptions).GetProperty(member)!.SetValue(options.Identity, value);

        var result = new TraconOptionsValidator().Validate(null, options);

        result.Failed.ShouldBeTrue($"{member} = '{value}'");
        result.FailureMessage.ShouldContain(named);
    }

    [Fact]
    public void A_null_name_or_identity_stops_the_host()
    {
        new TraconOptionsValidator().Validate(null, new TraconOptions { Identity = { Name = null! } }).Failed.ShouldBeTrue();
        new TraconOptionsValidator().Validate(null, new TraconOptions { Identity = null! }).Failed.ShouldBeTrue();
    }

    [Fact]
    public void A_long_name_passes_once_it_sets_a_short_key_prefix()
    {
        var options = new TraconOptions { Identity = { Name = "abcdefghijklmnopqrstuvw", ApiKeyPrefix = "ab_" } };

        new TraconOptionsValidator().Validate(null, options).Succeeded.ShouldBeTrue();
        new TraconOptionsValidator().Validate(null, new TraconOptions { Identity = { Name = "abcdefghijklmno" } }).Succeeded
            .ShouldBeTrue("a fifteen-letter name derives a sixteen-character prefix, the longest allowed");
    }

    [Fact]
    public void Valid_values_pass()
    {
        var options = new TraconOptions
        {
            Identity =
            {
                Name = "Acme-AI2",
                HeaderPrefix = "X-Corp-",
                ProtocolPrefix = "corp-2",
                ApiKeyPrefix = "ck_2_",
                UserAgent = "Corp-Hooks/2.1 (+https://corp.example)",
                McpServerName = "Corp Server",
                McpClientVersion = "2026.12",
            },
        };

        new TraconOptionsValidator().Validate(null, options).Succeeded.ShouldBeTrue();
        new TraconOptionsValidator().Validate(null, new TraconOptions()).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void An_invalid_value_in_configuration_fails_where_the_options_are_read()
    {
        using var provider = BuildTracon(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:Identity:ApiKeyPrefix"] = "acme",
        });

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<TraconOptions>>().Value)
            .Message.ShouldContain("Identity.ApiKeyPrefix");
    }

    [Fact]
    public async Task A_store_built_by_the_container_issues_keys_with_the_identity_prefix()
    {
        using var provider = BuildTracon(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Tracon:Identity:Name"] = "acme",
        });

        var created = await provider.GetRequiredService<IApiKeyStore>()
            .CreateAsync(new ApiKeyDraft { TenantId = "default", Name = "ci", Scopes = [ApiKeyScope.RunsRead] });

        created.PlaintextKey.ShouldStartWith("acme_default_");
        created.Record.KeyPrefix.ShouldBe(created.PlaintextKey[..14]);
    }

    [Fact]
    public void The_generator_refuses_an_empty_prefix_and_keeps_ap_by_default()
    {
        Should.Throw<ArgumentException>(() => ApiKeyGenerator.Generate("default", " "));

        var generated = ApiKeyGenerator.Generate("default");

        generated.PlaintextKey.ShouldStartWith("ap_default_");
        generated.KeyPrefix.ShouldBe(generated.PlaintextKey[..12], "the display prefix of a default key keeps its length");
        ApiKeyGenerator.HasKeyShape(generated.PlaintextKey).ShouldBeTrue();
        ApiKeyGenerator.HasKeyShape(generated.PlaintextKey, "acme_").ShouldBeFalse();
    }

    private static ServiceProvider BuildTracon(Dictionary<string, string?> configValues)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();
        var services = new ServiceCollection();
        services.AddTracon(configuration.GetSection(TraconOptions.SectionName));

        return services.BuildServiceProvider();
    }
}
