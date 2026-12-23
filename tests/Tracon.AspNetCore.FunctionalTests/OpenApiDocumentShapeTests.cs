using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tracon.Api;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The document the host serves says what the server really accepts and returns: the shapes the generator writes
/// loosely are corrected, and a status the server answers for a missing capability is listed.
/// </summary>
/// <remarks>
/// <para>
/// 🚨 <c>OpenApiSnapshotTests</c> proves the committed file equals the document the host produces. It cannot say the
/// document is RIGHT: a snapshot refreshed over a regression is green. These tests compute their answer from the live
/// document, so a correction that stops being applied (or a status that is dropped) turns them red.
/// </para>
/// <para>
/// The second correction is the one with a cost on the other side. A tool that reads the document as a type system
/// (the TypeScript generator, the .NET client generator) reads <c>anyOf</c> and <c>oneOf</c> differently; the generated
/// client tests (<c>ClientSchemaFieldCoverageTests</c>, <c>GeneratedClientMinimalRequestTests</c>) are what prove the
/// rewritten shape still generates a nullable member.
/// </para>
/// </remarks>
public sealed class OpenApiDocumentShapeTests(FullSurfaceOpenApiDocumentFixture openApi)
    : IClassFixture<FullSurfaceOpenApiDocumentFixture>
{
    /// <summary>The operations that answer <c>501</c> when the capability behind them is not registered.</summary>
    public static TheoryData<string> OperationsThatAnswerNotImplemented { get; } = new()
    {
        "TraconVoiceHealth",
        "TraconRefreshMcpTools",
        "TraconListMcpPrompts",
        "TraconGetMcpPrompt",
        "TraconListMcpResources",
        "TraconReadMcpResource",
        "TraconListMcpSkills",
        "TraconStartMcpOAuth",
        "TraconGetWorkflowGraph",
        "TraconListWorkflowRequests",
    };

    /// <summary>
    /// The members of the document that are dictionaries of string to <c>object</c> on the server: the <c>additionalProperties</c>
    /// bag of the message, content and annotation types, and the arguments of a tool call. Each is named, so the list says
    /// what the correction changes, and a member the correction finds that is not named here fails the test.
    /// </summary>
    private static readonly (string Schema, string Member)[] ObjectDictionaryMembers =
    [
        ("AIAnnotationBase", "additionalProperties"),
        ("AIAnnotationCitationAnnotation", "additionalProperties"),
        ("AIContentBase", "additionalProperties"),
        ("AIContentCodeInterpreterToolResultContent", "additionalProperties"),
        ("AIContentDataContent", "additionalProperties"),
        ("AIContentErrorContent", "additionalProperties"),
        ("AIContentFunctionCallContent", "additionalProperties"),
        ("AIContentFunctionCallContent", "arguments"),
        ("AIContentFunctionResultContent", "additionalProperties"),
        ("AIContentHostedFileContent", "additionalProperties"),
        ("AIContentHostedVectorStoreContent", "additionalProperties"),
        ("AIContentImageGenerationToolResultContent", "additionalProperties"),
        ("AIContentInputRequestContent", "additionalProperties"),
        ("AIContentInputResponseContent", "additionalProperties"),
        ("AIContentMcpServerToolResultContent", "additionalProperties"),
        ("AIContentTextContent", "additionalProperties"),
        ("AIContentTextReasoningContent", "additionalProperties"),
        ("AIContentToolApprovalRequestContent", "additionalProperties"),
        ("AIContentToolApprovalResponseContent", "additionalProperties"),
        ("AIContentToolCallContent", "additionalProperties"),
        ("AIContentToolResultContent", "additionalProperties"),
        ("AIContentUriContent", "additionalProperties"),
        ("AIContentUsageContent", "additionalProperties"),
        ("AIContentWebSearchToolResultContent", "additionalProperties"),
        ("ChatMessage", "additionalProperties"),
        ("ToolCallContentCodeInterpreterToolCallContent", "additionalProperties"),
        ("ToolCallContentImageGenerationToolCallContent", "additionalProperties"),
        ("ToolCallContentMcpServerToolCallContent", "additionalProperties"),
        ("ToolCallContentMcpServerToolCallContent", "arguments"),
        ("ToolCallContentWebSearchToolCallContent", "additionalProperties"),
    ];

    /// <summary>The objects that are empty on purpose: a component with no member of its own, not a dictionary.</summary>
    private static readonly string[] KnownEmptyObjects = ["#/components/schemas/AnnotatedRegion"];

    [Fact]
    public async Task No_nullable_member_is_written_with_two_branches_that_both_accept_null()
    {
        var document = await FetchDocumentAsync();
        var schemas = document.GetProperty("components").GetProperty("schemas");
        var wrapped = 0;
        var offenders = new List<string>();

        foreach (var schema in schemas.EnumerateObject())
        {
            if (!schema.Value.TryGetProperty("properties", out var properties))
            {
                continue;
            }

            foreach (var property in properties.EnumerateObject())
            {
                if (!property.Value.TryGetProperty("oneOf", out var branches))
                {
                    continue;
                }

                var accepting = branches.EnumerateArray().Count(branch => AcceptsNull(branch, schemas));

                wrapped++;

                if (accepting > 1)
                {
                    offenders.Add($"{schema.Name}.{property.Name}");
                }
            }
        }

        // A scan that looked at nothing would pass for the wrong reason.
        wrapped.ShouldBeGreaterThan(30);
        offenders.ShouldBeEmpty("a null value matches more than one oneOf branch of: " + string.Join(", ", offenders));
    }

    [Fact]
    public async Task No_enum_component_lists_null_among_its_values()
    {
        var document = await FetchDocumentAsync();
        var carrying = new List<string>();
        var enums = 0;

        foreach (var schema in document.GetProperty("components").GetProperty("schemas").EnumerateObject())
        {
            if (!schema.Value.TryGetProperty("enum", out var values))
            {
                continue;
            }

            enums++;

            if (values.EnumerateArray().Any(static value => value.ValueKind == JsonValueKind.Null))
            {
                carrying.Add(schema.Name);
            }
        }

        enums.ShouldBeGreaterThan(40);
        carrying.ShouldBeEmpty("these enum components list null, so the property that wraps them is nullable twice: " + string.Join(", ", carrying));
    }

    [Fact]
    public async Task Every_nullable_json_element_member_is_written_as_any_of_and_the_free_form_request_members_are_optional()
    {
        var document = await FetchDocumentAsync();
        var schemas = document.GetProperty("components").GetProperty("schemas");

        foreach (var (schema, member) in new[]
                 {
                     ("EvalSuiteSaveRequest", "checks"),
                     ("JobScheduleSaveRequest", "payload"),
                     ("JobTriggerRequest", "payload"),
                 })
        {
            var property = schemas.GetProperty(schema).GetProperty("properties").GetProperty(member);

            property.TryGetProperty("oneOf", out _).ShouldBeFalse($"{schema}.{member} still uses oneOf");
            property.GetProperty("anyOf").GetArrayLength().ShouldBe(2, $"{schema}.{member}");
            RequiredNames(schemas.GetProperty(schema)).Contains(member, StringComparer.Ordinal).ShouldBeFalse($"{schema}.{member} must be optional");
        }

        foreach (var (schema, member) in new[]
                 {
                     ("ModelBinding", "providerSettings"),
                     ("AgentDefinitionRequest", "metadata"),
                     ("AgentSkillRequest", "metadata"),
                 })
        {
            var property = schemas.GetProperty(schema).GetProperty("properties").GetProperty(member);

            AcceptsNull(property, schemas).ShouldBeTrue($"{schema}.{member} must accept null");
            RequiredNames(schemas.GetProperty(schema)).Contains(member, StringComparer.Ordinal).ShouldBeFalse($"{schema}.{member} must be optional");
        }
    }

    [Fact]
    public async Task Every_string_keyed_free_form_dictionary_of_a_tracon_type_declares_what_its_values_are()
    {
        var document = await FetchDocumentAsync();
        var members = TraconDictionaryMembers(document.GetProperty("components").GetProperty("schemas")).ToList();
        var bare = members
            .Where(static member => !member.Property.TryGetProperty("additionalProperties", out _))
            .Select(static member => member.Name)
            .ToList();

        // The generator turns a bare `type: object` into Record<string, never>, which no key may carry a value.
        members.Count.ShouldBeGreaterThanOrEqualTo(5);
        bare.ShouldBeEmpty("a dictionary with no value schema is Record<string, never> in TypeScript: " + string.Join(", ", bare));
    }

    [Fact]
    public async Task The_object_valued_dictionaries_of_the_document_are_exactly_the_named_ones()
    {
        var document = await FetchDocumentAsync();
        var schemas = document.GetProperty("components").GetProperty("schemas");

        // The correction writes `{}` ("any JSON value") as the value schema of every dictionary it finds by CLR type:
        // of JsonElement and of object. The JsonElement ones are members of Tracon types, so what is left over is the
        // object-valued ones. A new one changes the type a generated client gives the member, so it is named here first.
        var jsonElementMembers = TraconDictionaryMembers(schemas)
            .Where(static member => member.Type.GenericTypeArguments is [_, var value] && value == typeof(JsonElement))
            .Select(static member => member.Name);
        var found = schemas.EnumerateObject()
            .Where(static schema => schema.Value.TryGetProperty("properties", out _))
            .SelectMany(static schema => schema.Value.GetProperty("properties").EnumerateObject()
                .Where(static property => TakesAnyValue(property.Value))
                .Select(property => $"{schema.Name}.{property.Name}"))
            .Except(jsonElementMembers, StringComparer.Ordinal)
            .ToList();
        var named = ObjectDictionaryMembers.Select(static entry => $"{entry.Schema}.{entry.Member}").ToList();

        var missing = named.Except(found, StringComparer.Ordinal).ToList();
        var unnamed = found.Except(named, StringComparer.Ordinal).ToList();

        missing.ShouldBeEmpty("a dictionary with no value schema is Record<string, never> in TypeScript: " + string.Join(", ", missing));
        unnamed.ShouldBeEmpty("an object-valued dictionary the list does not name: add it to ObjectDictionaryMembers and name it in the release notes: " + string.Join(", ", unnamed));

        static bool TakesAnyValue(JsonElement property)
            => property.TryGetProperty("additionalProperties", out var values)
                && values.ValueKind == JsonValueKind.Object
                && !values.EnumerateObject().Any();
    }

    [Fact]
    public async Task No_object_in_the_document_is_left_without_a_value_schema()
    {
        // A `type: object` with no member, no value schema and no composition takes no key in a type system that reads the
        // document: the TypeScript generator writes Record<string, never>. A new dictionary of a shape the corrections do
        // not know, at any depth, turns this red.
        var document = await FetchDocumentAsync();
        var bare = new List<string>();

        Scan(document, "#", bare);

        // The allow-list is not stale: each entry is still empty.
        KnownEmptyObjects.ShouldAllBe(path => bare.Contains(path));
        bare.Except(KnownEmptyObjects, StringComparer.Ordinal)
            .ShouldBeEmpty("objects with no value schema: " + string.Join(", ", bare.Except(KnownEmptyObjects, StringComparer.Ordinal)));

        static void Scan(JsonElement node, string path, List<string> bare)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.Object:
                    if (IsBareObject(node))
                    {
                        bare.Add(path);
                    }

                    foreach (var member in node.EnumerateObject())
                    {
                        Scan(member.Value, path + "/" + member.Name, bare);
                    }

                    break;
                case JsonValueKind.Array:
                    var index = 0;

                    foreach (var item in node.EnumerateArray())
                    {
                        Scan(item, path + "[" + index++ + "]", bare);
                    }

                    break;
                default:
                    break;
            }
        }

        static bool IsBareObject(JsonElement node)
        {
            if (!node.TryGetProperty("type", out var type))
            {
                return false;
            }

            var isObject = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Any(static item => item.ValueEquals("object"))
                : type.ValueKind == JsonValueKind.String && type.ValueEquals("object");

            return isObject && !node.EnumerateObject().Any(static entry => entry.Name is
                "properties" or "additionalProperties" or "patternProperties" or "allOf" or "anyOf" or "oneOf" or "$ref" or "enum" or "const");
        }
    }

    [Fact]
    public async Task The_attachment_download_and_the_oauth_callback_list_what_they_answer()
    {
        var document = await FetchDocumentAsync();

        var download = OpenApiTestHelpers.FindByOperationId(document, "TraconDownloadAttachment").GetProperty("responses").GetProperty("200").GetProperty("content");
        var callback = OpenApiTestHelpers.FindByOperationId(document, "TraconMcpOAuthCallback").GetProperty("responses").GetProperty("200").GetProperty("content");

        // The stored media type is the file's own, so the document lists any type next to the octet stream.
        download.TryGetProperty("*/*", out _).ShouldBeTrue("the download lists no wildcard media type");
        download.TryGetProperty("application/octet-stream", out _).ShouldBeTrue();

        // The callback answers a page, which the document used to call "no content".
        callback.TryGetProperty("text/html", out _).ShouldBeTrue("the callback lists no HTML answer");
    }

    [Fact]
    public async Task The_data_subject_export_lists_its_json_document_its_refusals_and_its_header()
    {
        var document = await FetchDocumentAsync();

        var responses = OpenApiTestHelpers.FindByOperationId(document, "TraconExportDataSubject").GetProperty("responses");

        // The export was the one 2xx answer with no body schema, so a typed client had nothing to read the document with.
        var ok = responses.GetProperty("200");

        ok.GetProperty("content").GetProperty("application/json").TryGetProperty("schema", out _).ShouldBeTrue("the export lists no schema");

        // 409 is what an installation with no resolver answers; it is a problem document like the 400.
        responses.GetProperty("409").GetProperty("content").TryGetProperty("application/problem+json", out _).ShouldBeTrue();
        responses.GetProperty("400").GetProperty("content").TryGetProperty("application/problem+json", out _).ShouldBeTrue();

        // The count of conversations the export could not look up travels in a header, and the document names it.
        ok.GetProperty("headers").TryGetProperty("X-Tracon-Unresolved-Conversations", out _).ShouldBeTrue("the document names no header");
    }

    [Fact]
    public async Task The_a2a_operations_list_their_json_answer()
    {
        await using var host = await OpenApiSnapshotTests.StartFullSurfaceHostAsync(
            configureMoreTracon: static builder => builder
                .AddAgent(TestData.Definition("probe"))
                .UseA2A(static options => options.ExposedAgents.Add("probe")),
            configureAfterMap: static app => app.MapTraconA2A());

        using var response = await host.Client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;

        foreach (var operationId in new[] { "TraconA2A_probe", "TraconA2AAgentCard_probe" })
        {
            var content = OpenApiTestHelpers.FindByOperationId(document, operationId).GetProperty("responses").GetProperty("200").GetProperty("content");

            content.TryGetProperty("application/json", out _).ShouldBeTrue($"{operationId} lists no JSON answer");
        }
    }

    [Fact]
    public async Task No_schema_lists_examples_that_are_all_null()
    {
        // The generator reads an <example> as JSON. A C# sample in the XML documentation of a type is not JSON, and its
        // schema is written with "examples": [null]: an empty example in every generated page and tool that shows one.
        var document = await FetchDocumentAsync();
        var offenders = new List<string>();

        Scan(document, "#", offenders);

        offenders.ShouldBeEmpty("schemas that list only null examples: " + string.Join(", ", offenders));

        static void Scan(JsonElement node, string path, List<string> offenders)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var member in node.EnumerateObject())
                    {
                        if (member.NameEquals("examples")
                            && member.Value.ValueKind == JsonValueKind.Array
                            && member.Value.GetArrayLength() > 0
                            && member.Value.EnumerateArray().All(static example => example.ValueKind == JsonValueKind.Null))
                        {
                            offenders.Add(path);
                        }

                        Scan(member.Value, path + "/" + member.Name, offenders);
                    }

                    break;
                case JsonValueKind.Array:
                    var index = 0;

                    foreach (var item in node.EnumerateArray())
                    {
                        Scan(item, path + "[" + index++ + "]", offenders);
                    }

                    break;
                default:
                    break;
            }
        }
    }

    [Fact]
    public async Task Every_openai_compatible_operation_lists_the_403_envelope_the_server_answers_a_refused_role_with()
    {
        // A refused role or policy on a /v1 route is answered with the OpenAI error envelope (the denial shape marker), so
        // an OpenAI client reads it. The chat and responses operations listed it; the four conversations operations did not.
        var document = await FetchDocumentAsync();
        var checkedOperations = 0;
        var missing = new List<string>();

        foreach (var path in document.GetProperty("paths").EnumerateObject().Where(static path => path.Name.StartsWith("/tracon/v1/", StringComparison.Ordinal)))
        {
            foreach (var operation in path.Value.EnumerateObject())
            {
                checkedOperations++;

                var listsEnvelope = operation.Value.GetProperty("responses").TryGetProperty("403", out var forbidden)
                    && forbidden.GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()!
                        .EndsWith("/OpenAIErrorEnvelope", StringComparison.Ordinal);

                if (!listsEnvelope)
                {
                    missing.Add($"{operation.Name.ToUpperInvariant()} {path.Name}");
                }
            }
        }

        checkedOperations.ShouldBeGreaterThanOrEqualTo(6);
        missing.ShouldBeEmpty("operations that do not list the 403 envelope: " + string.Join(", ", missing));
    }

    [Theory]
    [MemberData(nameof(OperationsThatAnswerNotImplemented))]
    public async Task An_operation_that_answers_501_for_a_missing_capability_lists_it(string operationId)
    {
        var document = await FetchDocumentAsync();
        var responses = OpenApiTestHelpers.FindByOperationId(document, operationId).GetProperty("responses");

        responses.TryGetProperty("501", out var notImplemented).ShouldBeTrue($"{operationId} does not list 501");
        notImplemented.GetProperty("content").TryGetProperty("application/problem+json", out _).ShouldBeTrue();
    }

    [Theory]
    [InlineData("TraconOpenAIChatCompletions")]
    [InlineData("TraconOpenAIResponses")]
    public async Task An_openai_compatible_operation_lists_the_501_a_key_gets_while_idempotency_is_off(string operationId)
    {
        // These routes answer every refusal as the OpenAI error envelope, so the 501 is listed as one, not as a problem
        // document (OpenAIFilterDenialShapeTests sends the key and reads the body).
        var document = await FetchDocumentAsync();
        var responses = OpenApiTestHelpers.FindByOperationId(document, operationId).GetProperty("responses");

        responses.TryGetProperty("501", out var notImplemented).ShouldBeTrue($"{operationId} does not list 501");
        notImplemented.GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()
            .ShouldNotBeNull().ShouldEndWith("/OpenAIErrorEnvelope");
    }

    // The members of the document that a Tracon type declares as a free-form dictionary.
    private static IEnumerable<(string Name, Type Type, JsonElement Property)> TraconDictionaryMembers(JsonElement schemas)
    {
        var types = ServerTypes();

        foreach (var schema in schemas.EnumerateObject())
        {
            if (!types.TryGetValue(schema.Name, out var type) || !schema.Value.TryGetProperty("properties", out var properties))
            {
                continue;
            }

            foreach (var member in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(static member => PublishedDocumentCorrections.IsFreeFormDictionary(member.PropertyType)))
            {
                var name = member.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(member.Name);

                if (properties.TryGetProperty(name, out var property))
                {
                    yield return ($"{schema.Name}.{name}", member.PropertyType, property);
                }
            }
        }
    }

    private static IEnumerable<string> RequiredNames(JsonElement schema)
        => schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(static name => name.GetString()!)
            : [];

    private static bool AcceptsNull(JsonElement branch, JsonElement schemas)
    {
        if (branch.TryGetProperty("$ref", out var reference))
        {
            var name = reference.GetString()![(reference.GetString()!.LastIndexOf('/') + 1)..];

            return AcceptsNull(schemas.GetProperty(name), schemas);
        }

        if (branch.TryGetProperty("type", out var type))
        {
            return type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Any(static item => string.Equals(item.GetString(), "null", StringComparison.Ordinal))
                : string.Equals(type.GetString(), "null", StringComparison.Ordinal);
        }

        if (branch.TryGetProperty("enum", out var values))
        {
            return values.EnumerateArray().Any(static value => value.ValueKind == JsonValueKind.Null);
        }

        // `{}` and a schema that only describes itself accept anything, null included.
        return !branch.EnumerateObject().Any(static entry => entry.Name is not ("description" or "title"));
    }

    private static Dictionary<string, Type> ServerTypes()
        => new[]
            {
                typeof(TraconEndpointOptions).Assembly,
                typeof(ModelBinding).Assembly,
                typeof(TraconOptions).Assembly,
            }
            .SelectMany(static assembly => assembly.GetTypes())
            .GroupBy(static type => type.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);

    private Task<JsonElement> FetchDocumentAsync()
        => Task.FromResult(openApi.Document);
}
