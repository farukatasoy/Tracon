using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Tracon.Api;

/// <summary>
/// Rewrites the shapes the .NET OpenAPI generator writes, and adds what an endpoint's metadata cannot
/// say, so the published document says what the server really accepts and returns.
/// </summary>
/// <remarks>
/// <para>
/// Tracon.AspNetCore does not depend on <c>Microsoft.AspNetCore.OpenApi</c>, so a document transformer
/// cannot ship with it: a consumer's own <c>AddOpenApi()</c> call produces that consumer's document, as
/// the generator wrote it. This class is the one place the repository's own document is corrected. The
/// reference host registers it for its live document, and the test host that writes the committed
/// snapshot links this same file, so both documents come out of the same code.
/// </para>
/// <para>
/// 🚨 It is registered with <c>services.Configure&lt;OpenApiOptions&gt;("v1", Configure)</c> next to a
/// bare <c>AddOpenApi()</c>. Passing the configuration delegate to <c>AddOpenApi</c> makes the XML
/// documentation interceptor skip the call and every schema property loses its description.
/// </para>
/// <list type="number">
/// <item>
/// <description>
/// A nullable enum is written twice as nullable: the shared component lists <c>null</c> among its
/// values, and every nullable property wraps the reference in <c>oneOf</c> with a null branch. A
/// value of <c>null</c> then matches two branches and fails <c>oneOf</c>. The component loses its
/// <c>null</c>; the wrapper already carries the nullability, and a bare reference is correctly
/// non-nullable.
/// </description>
/// </item>
/// <item>
/// <description>
/// A nullable <c>JsonElement</c> is written as <c>oneOf</c> of null and the <c>JsonElement</c>
/// component, which is the empty schema and accepts null by itself. The same value matches both
/// branches. <c>anyOf</c> says "one or more", which is what is meant.
/// </description>
/// </item>
/// <item>
/// <description>
/// A dictionary whose values are <c>JsonElement</c> or <c>object</c> (the <c>AdditionalPropertiesDictionary</c>
/// of the message and content types among them) is written as a bare <c>type: object</c>, which
/// the TypeScript generator turns into <c>Record&lt;string, never&gt;</c> (no key may carry a value).
/// An <c>additionalProperties</c> entry that accepts any value says what the dictionary holds. The
/// property is found by its CLR type: the document no longer shows what the values were, and a
/// shape-based rule would also rewrite objects nobody meant to change. A member the generator
/// writes as the empty schema <c>{}</c> already accepts anything and is left alone. The entry a
/// polymorphic union lists for its concrete base type gets the same rule from the union, because the
/// generator does not hand that entry to a schema transformer.
/// </description>
/// </item>
/// <item>
/// <description>
/// The attachment download answers with the media type the file was stored under, so its <c>200</c>
/// lists <c>*/*</c> next to <c>application/octet-stream</c>. The generator throws when an endpoint
/// declares a wildcard content type, so the entry is added to the finished document instead. Only
/// that one operation is touched.
/// </description>
/// </item>
/// <item>
/// <description>
/// The AG-UI request body lists no required member, yet the server refuses a body without
/// <c>threadId</c>. The component is found by its name, which the generator takes from the AG-UI
/// package's type; the package is not referenced here. <c>runId</c> and <c>messages</c> stay
/// optional because the server fills them in.
/// </description>
/// </item>
/// <item>
/// <description>
/// A type whose XML documentation holds a C# sample under <c>&lt;example&gt;</c> is written with
/// <c>"examples": [null]</c>, because the generator reads the sample as JSON. The empty list of examples is
/// dropped; the sample stays in the XML documentation, where the examples are compiled.
/// </description>
/// </item>
/// </list>
/// </remarks>
internal static class PublishedDocumentCorrections
{
    private const string AttachmentDownloadOperationId = "TraconDownloadAttachment";

    private const string AnyMediaType = "*/*";

    private const string DataSubjectExportOperationId = "TraconExportDataSubject";

    /// <summary>The export's count header under the default identity; a host that names its own passes its name.</summary>
    private const string DefaultUnresolvedConversationsHeader = "X-Tracon-Unresolved-Conversations";

    private const string AgUiRequestSchemaName = "RunAgentInput";

    private const string AgUiThreadMember = "threadId";

    /// <summary>Registers the corrections on the document named <c>v1</c>.</summary>
    /// <param name="options">The OpenAPI options of the host.</param>
    public static void Configure(OpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.AddSchemaTransformer(static (schema, context, _) =>
        {
            if (context.JsonPropertyInfo is { } property)
            {
                DescribeFreeFormDictionary(schema, property.PropertyType);
            }

            DescribeUnionBaseEntry(schema, context.JsonTypeInfo);

            // A C# sample in the XML documentation of a type is read as the JSON example of its schema, and it is not
            // JSON: the schema is written with "examples": [null]. A list of nothing is no example.
            if (schema.Examples is { Count: > 0 } examples && examples.All(static example => example is null))
            {
                schema.Examples = null;
            }

            return Task.CompletedTask;
        });

        options.AddDocumentTransformer(static (document, context, _) =>
        {
            // The live document names the header this installation writes (Tracon:Identity); the snapshot is taken
            // under the default identity.
            var identity = context.ApplicationServices.GetService<IOptions<TraconOptions>>()?.Value.Identity;

            Apply(document, identity?.EffectiveUnresolvedConversationsHeaderName ?? DefaultUnresolvedConversationsHeader);

            return Task.CompletedTask;
        });
    }

    /// <summary>Applies the document-level corrections (all but the dictionary one) to a document in place.</summary>
    /// <param name="document">The generated document.</param>
    /// <param name="unresolvedConversationsHeader">The name of the export's count header the installation writes.</param>
    /// <returns>How many entries each correction changed.</returns>
    public static CorrectionCounts Apply(OpenApiDocument document, string unresolvedConversationsHeader = DefaultUnresolvedConversationsHeader)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(unresolvedConversationsHeader);

        var downloadsWidened = WidenAttachmentDownload(document);
        var headersAdded = AddExportHeader(document, unresolvedConversationsHeader);
        var schemas = document.Components?.Schemas;

        if (schemas is null)
        {
            return new CorrectionCounts(0, 0, downloadsWidened, 0, headersAdded);
        }

        // The enum goes first: once a component has lost its null, a property that wraps it is not a case for the
        // second correction.
        var enumsClosed = CloseNullableEnums(schemas);
        var anyOfRewritten = RewriteNullableAnyValue(schemas);
        var requiredAdded = RequireThreadId(schemas);

        return new CorrectionCounts(enumsClosed, anyOfRewritten, downloadsWidened, requiredAdded, headersAdded);
    }

    /// <summary>Gets whether a CLR type is a dictionary keyed by string whose values can be any JSON value.</summary>
    /// <param name="type">The property type.</param>
    /// <returns>
    /// <see langword="true"/> for <c>IDictionary</c>, <c>IReadOnlyDictionary</c> and <c>Dictionary</c> of string to
    /// <c>JsonElement</c> or <c>object</c>, and for <see cref="AdditionalPropertiesDictionary"/>.
    /// </returns>
    internal static bool IsFreeFormDictionary(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        // Its own class over object values: not a Dictionary<,>, so the definition check below would miss it.
        if (type == typeof(AdditionalPropertiesDictionary))
        {
            return true;
        }

        if (!type.IsGenericType
            || type.GetGenericArguments() is not [var key, var value]
            || key != typeof(string)
            || (value != typeof(JsonElement) && value != typeof(object)))
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();

        return definition == typeof(IReadOnlyDictionary<,>)
            || definition == typeof(IDictionary<,>)
            || definition == typeof(Dictionary<,>);
    }

    // A dictionary written as a bare `type: object` says what its values can be.
    private static void DescribeFreeFormDictionary(OpenApiSchema schema, Type type)
    {
        if (schema.Type is { } written && written.HasFlag(JsonSchemaType.Object) && IsFreeFormDictionary(type))
        {
            schema.AdditionalProperties = new OpenApiSchema();
        }
    }

    // A union over a concrete base type lists the base itself next to its derived types. The generator hands a schema
    // transformer the derived entries only (the base entry carries no discriminator and is not a declared derived type),
    // so its members are described from the union's own type information.
    private static void DescribeUnionBaseEntry(OpenApiSchema union, JsonTypeInfo type)
    {
        if (type.PolymorphismOptions is not { } polymorphism || union.AnyOf is not { } entries)
        {
            return;
        }

        foreach (var entry in entries.OfType<OpenApiSchema>())
        {
            if (entry.Properties is not { } properties || properties.ContainsKey(polymorphism.TypeDiscriminatorPropertyName))
            {
                continue;
            }

            foreach (var member in type.Properties)
            {
                if (properties.TryGetValue(member.Name, out var written) && written is OpenApiSchema memberSchema)
                {
                    DescribeFreeFormDictionary(memberSchema, member.PropertyType);
                }
            }
        }
    }

    // The download answers the stored media type, which no declaration can name: the wildcard is added to the document.
    private static int WidenAttachmentDownload(OpenApiDocument document)
    {
        if (document.Paths is null)
        {
            return 0;
        }

        foreach (var item in document.Paths.Values)
        {
            if (item.Operations is not { } operations)
            {
                continue;
            }

            foreach (var operation in operations.Values)
            {
                if (!string.Equals(operation.OperationId, AttachmentDownloadOperationId, StringComparison.Ordinal)
                    || operation.Responses is null
                    || !operation.Responses.TryGetValue("200", out var response)
                    || response.Content is not { } content
                    || content.ContainsKey(AnyMediaType)
                    || !content.TryGetValue("application/octet-stream", out var stored))
                {
                    continue;
                }

                content[AnyMediaType] = new OpenApiMediaType { Schema = stored.Schema };

                return 1;
            }
        }

        return 0;
    }

    // The data subject export writes the number of conversations it could not look up in a header: a header cannot be
    // declared from endpoint metadata, so the document gets it here.
    private static int AddExportHeader(OpenApiDocument document, string unresolvedConversationsHeader)
    {
        if (document.Paths is null)
        {
            return 0;
        }

        foreach (var item in document.Paths.Values)
        {
            if (item.Operations is not { } operations)
            {
                continue;
            }

            foreach (var operation in operations.Values)
            {
                if (!string.Equals(operation.OperationId, DataSubjectExportOperationId, StringComparison.Ordinal)
                    || operation.Responses is null
                    || !operation.Responses.TryGetValue("200", out var response)
                    || response is not OpenApiResponse { } ok
                    || ok.Headers?.ContainsKey(unresolvedConversationsHeader) == true)
                {
                    continue;
                }

                ok.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
                ok.Headers[unresolvedConversationsHeader] = new OpenApiHeader
                {
                    Description = "How many of the data subject's sessions the document holds without their conversation: an upper "
                        + "bound, 0 when every conversation was looked up. A proxy may drop it.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
                };

                return 1;
            }
        }

        return 0;
    }

    // The AG-UI request needs a thread: the server answers 400 without one.
    private static int RequireThreadId(IDictionary<string, IOpenApiSchema> schemas)
    {
        if (!schemas.TryGetValue(AgUiRequestSchemaName, out var component)
            || component is not OpenApiSchema { Properties: { } properties } schema
            || !properties.ContainsKey(AgUiThreadMember))
        {
            return 0;
        }

        schema.Required ??= new HashSet<string>(StringComparer.Ordinal);

        return schema.Required.Add(AgUiThreadMember) ? 1 : 0;
    }

    // Removes the null entry from the value list of an enum component.
    private static int CloseNullableEnums(IDictionary<string, IOpenApiSchema> schemas)
    {
        var changed = 0;

        foreach (var schema in schemas.Values.OfType<OpenApiSchema>())
        {
            if (schema.Enum is not { Count: > 0 } values)
            {
                continue;
            }

            var before = values.Count;

            for (var index = values.Count - 1; index >= 0; index--)
            {
                if (values[index] is not { } value || value.GetValueKind() == JsonValueKind.Null)
                {
                    values.RemoveAt(index);
                }
            }

            if (values.Count != before)
            {
                changed++;
            }
        }

        return changed;
    }

    // oneOf [null, X] becomes anyOf [null, X] when X accepts null by itself.
    private static int RewriteNullableAnyValue(IDictionary<string, IOpenApiSchema> schemas)
    {
        var changed = 0;

        foreach (var schema in schemas.Values.OfType<OpenApiSchema>())
        {
            if (schema.Properties is null)
            {
                continue;
            }

            foreach (var property in schema.Properties.Values.OfType<OpenApiSchema>())
            {
                if (property.OneOf is not { Count: 2 } branches || property.AnyOf is { Count: > 0 })
                {
                    continue;
                }

                var other = branches.FirstOrDefault(static branch => !IsNullBranch(branch));

                if (other is null || branches.Count(IsNullBranch) != 1 || !AcceptsAnything(Resolve(other, schemas)))
                {
                    continue;
                }

                property.AnyOf = [.. branches];
                property.OneOf = null;
                changed++;
            }
        }

        return changed;
    }

    private static bool IsNullBranch(IOpenApiSchema branch)
        => branch is not OpenApiSchemaReference && branch.Type == JsonSchemaType.Null;

    private static IOpenApiSchema Resolve(IOpenApiSchema schema, IDictionary<string, IOpenApiSchema> schemas)
        => schema is OpenApiSchemaReference { Reference.Id: { Length: > 0 } id } && schemas.TryGetValue(id, out var target)
            ? target
            : schema;

    // The empty schema `{}` (JsonElement): no type, no value list and no keyword that narrows it.
    private static bool AcceptsAnything(IOpenApiSchema schema)
        => schema.Type is null
            && schema.Enum is not { Count: > 0 }
            && schema.OneOf is not { Count: > 0 }
            && schema.AnyOf is not { Count: > 0 }
            && schema.AllOf is not { Count: > 0 }
            && schema.Properties is not { Count: > 0 }
            && schema.Items is null
            && schema.Not is null
            && schema.Format is null
            && schema.Pattern is null
            && schema.Const is null;
}

/// <summary>How many entries each document-level correction of <see cref="PublishedDocumentCorrections"/> changed.</summary>
/// <param name="NullableEnumComponents">Enum components that lost their <c>null</c> value.</param>
/// <param name="AnyOfWrappers">Wrappers rewritten from <c>oneOf</c> to <c>anyOf</c>.</param>
/// <param name="DownloadMediaTypes">Operations whose <c>200</c> gained the <c>*/*</c> media type (0 or 1).</param>
/// <param name="RequiredMembers">Components that gained a <c>required</c> member (0 or 1).</param>
/// <param name="ResponseHeaders">Operations whose <c>200</c> gained the unresolved-conversations header (0 or 1).</param>
internal sealed record CorrectionCounts(int NullableEnumComponents, int AnyOfWrappers, int DownloadMediaTypes, int RequiredMembers, int ResponseHeaders);
