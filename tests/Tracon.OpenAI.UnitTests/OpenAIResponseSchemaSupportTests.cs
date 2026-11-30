using System.Text.Json;
using Tracon.OpenAI.UnitTests.Infrastructure;

namespace Tracon.OpenAI.UnitTests;

/// <summary>
/// What the OpenAI provider answers to <see cref="IResponseSchemaSupport"/>: the strict flag from the
/// binding's setting, and the strict-mode refusals only for the service they were measured against.
/// </summary>
/// <remarks>
/// The refusals (<c>oneOf</c>, <c>allOf</c>, <c>if</c>, <c>then</c>, <c>dependentRequired</c>,
/// <c>dependentSchemas</c>, an object without <c>additionalProperties: false</c>) were measured against
/// <c>api.openai.com</c> on both API surfaces (2026-10-25). A gateway or a compatible server can accept them, so
/// a provider with another address reports none.
/// </remarks>
public sealed class OpenAIResponseSchemaSupportTests
{
    private static readonly JsonElement OneOf = JsonDocument.Parse(
        """{"type":"object","properties":{"answer":{"oneOf":[{"type":"string"},{"type":"integer"}]}},"required":["answer"]}""")
        .RootElement.Clone();

    [Theory]
    [InlineData(null)]
    [InlineData("https://api.openai.com/v1/")]
    [InlineData("https://API.OPENAI.COM/v1")]
    public void The_refusals_are_listed_for_OpenAI_itself(string? endpoint)
    {
        var provider = Provider(endpoint is null ? null : new Uri(endpoint));

        var shape = provider.DescribeResponseSchema(Strict(), OneOf);

        shape.Strict.ShouldBeTrue();
        shape.StrictUnsupported.ShouldBe(["#/properties/answer: oneOf"]);
    }

    [Fact]
    public void A_provider_built_without_options_is_the_default_OpenAI_service()
    {
        var provider = new OpenAIModelProvider(
            OpenAIProviderNames.ChatCompletions,
            OpenAIApiSurface.ChatCompletions,
            new OpenAIChatClientFactory(TestData.Options()),
            []);

        provider.DescribeResponseSchema(Strict(), OneOf).StrictUnsupported.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("https://my-gateway.example.com/openai/v1")]
    [InlineData("https://notapi.openai.com.example.net/v1")]
    public void A_server_at_another_address_reports_no_refusal_because_none_was_measured_there(string endpoint)
    {
        var provider = Provider(new Uri(endpoint));

        var shape = provider.DescribeResponseSchema(Strict(), OneOf);

        shape.Strict.ShouldBeTrue();
        shape.StrictUnsupported.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_API_surfaces_answer_the_same(bool responses)
    {
        var provider = Provider(endpoint: null, responses);

        provider.DescribeResponseSchema(Strict(), OneOf).StrictUnsupported.ShouldBe(["#/properties/answer: oneOf"]);
    }

    [Fact]
    public void Without_the_setting_the_shape_is_not_strict()
    {
        var shape = Provider(endpoint: null).DescribeResponseSchema(TestData.Binding(), OneOf);

        shape.Strict.ShouldBeFalse();
        shape.EffectiveSchema.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public void A_setting_of_the_wrong_type_is_a_Tracon_exception_that_names_the_key()
    {
        var binding = TestData.Binding(providerSettings: TestData.Settings((OpenAIProviderNames.StrictJsonSchemaSetting, "sometimes")));

        var exception = Should.Throw<TraconException>(() => Provider(endpoint: null).DescribeResponseSchema(binding, OneOf));

        exception.Message.ShouldContain(OpenAIProviderNames.StrictJsonSchemaSetting);
        exception.Message.ShouldNotContain("sometimes");
    }

    /// <summary>
    /// The host's default answers a definition that does not say, in the request and in what the validator describes; a
    /// definition that says, <see langword="false"/> included, keeps its own value.
    /// </summary>
    [Fact]
    public void The_hosts_strict_default_answers_a_definition_that_does_not_say_and_never_one_that_does()
    {
        var options = TestData.Options(static o => o.StrictJsonSchema = true);
        var provider = new OpenAIModelProvider(
            OpenAIProviderNames.ChatCompletions,
            OpenAIApiSurface.ChatCompletions,
            new OpenAIChatClientFactory(options),
            [],
            healthCheckOptions: options);
        var silent = TestData.Binding();
        var refusing = TestData.Binding(providerSettings: TestData.Settings((OpenAIProviderNames.StrictJsonSchemaSetting, false)));

        provider.DescribeResponseSchema(silent, OneOf).Strict.ShouldBeTrue();
        provider.DescribeResponseSchema(refusing, OneOf).Strict.ShouldBeFalse();

        using var strictClient = provider.CreateChatClient(silent);
        using var plainClient = provider.CreateChatClient(refusing);

        strictClient.GetService(typeof(OpenAIStrictResponseSchemaChatClient)).ShouldNotBeNull("the request is sent strict");
        plainClient.GetService(typeof(OpenAIStrictResponseSchemaChatClient)).ShouldBeNull();
        silent.ProviderSettings.ShouldBeEmpty("the definition's own binding is not changed");
    }

    /// <summary>
    /// The definition "says" by the reader's own rule: a key in another letter case keeps its value, and a key with a null
    /// value reads as no value, so the host's default answers it.
    /// </summary>
    [Fact]
    public void A_definitions_value_in_another_letter_case_wins_and_a_null_value_takes_the_hosts_default()
    {
        var options = TestData.Options(static o => o.StrictJsonSchema = true);
        var provider = new OpenAIModelProvider(
            OpenAIProviderNames.ChatCompletions,
            OpenAIApiSurface.ChatCompletions,
            new OpenAIChatClientFactory(options),
            [],
            healthCheckOptions: options);
        var otherCase = TestData.Binding(providerSettings: TestData.Settings(("OpenAI.StrictJsonSchema", false)));
        var nullValue = TestData.Binding(providerSettings: new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [OpenAIProviderNames.StrictJsonSchemaSetting] = JsonDocument.Parse("null").RootElement.Clone(),
        });

        provider.DescribeResponseSchema(otherCase, OneOf).Strict.ShouldBeFalse();
        provider.DescribeResponseSchema(nullValue, OneOf).Strict.ShouldBeTrue();
    }

    [Fact]
    public void Without_the_hosts_default_a_definition_that_does_not_say_is_not_strict()
    {
        var provider = Provider(endpoint: null);

        provider.DescribeResponseSchema(TestData.Binding(), OneOf).Strict.ShouldBeFalse();
    }

    private static ModelBinding Strict()
        => TestData.Binding(providerSettings: TestData.Settings((OpenAIProviderNames.StrictJsonSchemaSetting, true)));

    private static OpenAIModelProvider Provider(Uri? endpoint, bool responses = false)
    {
        var options = TestData.Options(o => o.Endpoint = endpoint);

        return new OpenAIModelProvider(
            responses ? OpenAIProviderNames.Responses : OpenAIProviderNames.ChatCompletions,
            responses ? OpenAIApiSurface.Responses : OpenAIApiSurface.ChatCompletions,
            new OpenAIChatClientFactory(options),
            [],
            healthCheckOptions: options);
    }
}
