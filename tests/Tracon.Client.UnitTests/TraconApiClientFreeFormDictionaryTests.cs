using System.Net;
using System.Text;
using System.Text.Json;
using Tracon.Client.Generated;

namespace Tracon.Client.UnitTests;

/// <summary>
/// The free-form members of the message and content types are dictionaries on the typed client, so the arguments of
/// a tool call and the additional properties of a message are read and written by key.
/// </summary>
public sealed class TraconApiClientFreeFormDictionaryTests
{
    private const string RunId = "01a1340e-ad31-75e4-b64b-e3d0a26ab0a1";

    [Fact]
    public void The_arguments_of_a_function_call_round_trip_by_key()
    {
        const string Json = """{"$type":"functionCall","callId":"call-1","name":"get_weather","arguments":{"city":"Ankara","days":3}}""";

        var call = JsonSerializer.Deserialize<AIContentFunctionCallContent>(Json).ShouldNotBeNull();

        IDictionary<string, object> arguments = call.Arguments.ShouldNotBeNull();
        ((JsonElement)arguments["city"]).GetString().ShouldBe("Ankara");
        ((JsonElement)arguments["days"]).GetInt32().ShouldBe(3);

        var written = JsonSerializer.SerializeToElement(call);

        written.GetProperty("arguments").GetRawText().ShouldBe("""{"city":"Ankara","days":3}""");
    }

    [Fact]
    public void A_null_value_is_a_null_reference_and_a_nested_value_is_a_json_element()
    {
        const string Json = """{"$type":"functionCall","callId":"call-1","name":"get_weather","arguments":{"unit":null,"filter":{"tags":["a"],"limit":null}}}""";

        var call = JsonSerializer.Deserialize<AIContentFunctionCallContent>(Json).ShouldNotBeNull();
        IDictionary<string, object> arguments = call.Arguments.ShouldNotBeNull();

        // A JSON null is not a JsonElement of kind Null: a cast of it throws, so a reader tests before it casts.
        arguments["unit"].ShouldBeNull();

        var filter = arguments["filter"].ShouldBeOfType<JsonElement>();
        filter.GetProperty("tags")[0].GetString().ShouldBe("a");
        filter.GetProperty("limit").ValueKind.ShouldBe(JsonValueKind.Null);

        var written = JsonSerializer.SerializeToElement(call);

        written.GetProperty("arguments").GetRawText().ShouldBe("""{"unit":null,"filter":{"tags":["a"],"limit":null}}""");
    }

    [Fact]
    public async Task A_run_input_read_through_the_client_carries_its_free_form_members_by_key()
    {
        using var http = new HttpClient(new RunInputHandler()) { BaseAddress = new Uri("https://example.test/tracon/") };
        var client = new TraconApiClient(http);

        var input = await client.TraconGetRunInputAsync(Guid.Parse(RunId), TestContext.Current.CancellationToken);

        var message = input.Messages.ShouldHaveSingleItem();
        IDictionary<string, object> properties = message.AdditionalProperties.ShouldNotBeNull();
        ((JsonElement)properties["channel"]).GetString().ShouldBe("web");
        properties["region"].ShouldBeNull();

        // The client reads a content element as the AIContent base, which keeps every member it does not name.
        var call = message.Contents.ShouldNotBeNull().ShouldHaveSingleItem();
        ((JsonElement)call.AdditionalProperties["arguments"]).GetProperty("city").GetString().ShouldBe("Ankara");
    }

    private sealed class RunInputHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = $$$"""
                {"runId":"{{{RunId}}}","createdAt":"2026-01-01T00:00:00Z","messages":[{"role":"user","additionalProperties":{"channel":"web","region":null},"contents":[{"$type":"functionCall","callId":"call-1","name":"get_weather","arguments":{"city":"Ankara"}}]}]}
                """;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
