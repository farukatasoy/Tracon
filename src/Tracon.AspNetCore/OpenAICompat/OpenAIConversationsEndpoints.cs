using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Endpoints compatible with the OpenAI Conversations API.
/// </summary>
/// <remarks>
/// <para>
/// <strong>In Tracon a conversation and a session are the same thing.</strong>
/// A conversation identifier is the identifier of a session in the session
/// store; the <c>conversation</c> field in a <c>/v1/responses</c> call uses
/// the same identifier. This is a deliberate modeling decision: opening a
/// second identifier space would cause the same chat to look different from
/// two different places.
/// </para>
/// <para>
/// <c>POST /v1/conversations</c> is an <strong>identifier reservation</strong>:
/// the identifier is generated and returned, and the session is born on the
/// first <c>/v1/responses</c> call. The reason is that a session is bound to
/// an agent; which agent will be used is not yet known when the conversation
/// is created. As a result, a conversation that has not been used yet returns
/// <strong>empty</strong>, not <c>404</c> — this is the one behavior
/// difference from real OpenAI, and it is documented.
/// </para>
/// <para>
/// <c>POST /v1/conversations/{id}/items</c> is <strong>not supported</strong>:
/// writing a message directly to history requires an agent binding and the
/// chat history provider's write path. The correct way to add a message is a
/// <c>/v1/responses</c> call.
/// </para>
/// </remarks>
internal static class OpenAIConversationsEndpoints
{
    private const string ConversationIdPrefix = "conv_";

    /// <summary>Connects the Conversations endpoints.</summary>
    /// <param name="builder">Endpoint group.</param>
    /// <param name="roles">Resolved role policies.</param>
    public static void Map(IEndpointRouteBuilder builder, TraconRolePolicies roles)
    {
        builder.MapPost("/v1/conversations", CreateAsync)
            .RequireRole(roles.Operator)
            .WithMetadata(OpenAIDenialShapeMarker.Instance)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconOpenAICreateConversation")
            .WithTags("Tracon", "OpenAI")
            .WithSummary("Generates a new conversation identifier.")
            .WithDescription(
                "An identifier reservation: the session is born on the first /v1/responses call. " +
                "The returned identifier is used directly in the 'conversation' field.")
            .Produces<ConversationResource>(StatusCodes.Status200OK)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status400BadRequest)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status403Forbidden);

        builder.MapGet("/v1/conversations/{conversationId}", RetrieveAsync)
            .RequireRole(roles.Operator)
            .WithMetadata(OpenAIDenialShapeMarker.Instance)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconOpenAIGetConversation")
            .WithTags("Tracon", "OpenAI")
            .WithSummary("Returns a conversation's metadata.")
            .WithDescription(
                "A conversation identifier is a reservation, so an id that has never carried a " +
                "call is still valid and answers 200 with the current time as its creation time. " +
                "An identifier is local to the calling tenant: one that only another tenant uses " +
                "answers exactly the same way, so the API never reveals what another tenant " +
                "holds. 404 means the caller is refused: the registered authorization handler " +
                "denied the read, or the session belongs to another user.")
            .Produces<ConversationResource>(StatusCodes.Status200OK)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status403Forbidden)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status404NotFound);

        builder.MapDelete("/v1/conversations/{conversationId}", DeleteAsync)
            .RequireRole(roles.Operator)
            .WithMetadata(OpenAIDenialShapeMarker.Instance)
            .RequireApiKeyScope(ApiKeyScope.RunsWrite)
            .WithName("TraconOpenAIDeleteConversation")
            .WithTags("Tracon", "OpenAI")
            .WithSummary("Deletes a conversation and the session underneath it.")
            .WithDescription(
                "Following the OpenAI shape, the response is 200 with a 'deleted' flag rather " +
                "than 204: the flag is false when the calling tenant holds no session under the " +
                "identifier, so a client can tell a real deletion from a no-op. An identifier " +
                "that only another tenant uses deletes nothing and answers false. 404 means the " +
                "caller is refused: the registered authorization handler denied the delete, or " +
                "the session belongs to another user.")
            .Produces<DeletedResource>(StatusCodes.Status200OK)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status403Forbidden)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status404NotFound);

        builder.MapGet("/v1/conversations/{conversationId}/items", ListItemsAsync)
            .RequireRole(roles.Operator)
            .WithMetadata(OpenAIDenialShapeMarker.Instance)
            .RequireApiKeyScope(ApiKeyScope.RunsRead)
            .WithName("TraconOpenAIListConversationItems")
            .WithTags("Tracon", "OpenAI")
            .WithSummary("Lists a conversation's messages in the OpenAI item format.")
            .WithDescription(
                "Items come back oldest first, and one stored message can expand into several " +
                "items — a reply plus its tool calls, for example. An image or a file a user sent " +
                "is listed as an 'input_image' or 'input_file' part of that message, pointing at " +
                "the attachment through the address the attachment endpoint serves (or at the " +
                "remote link the user sent); the bytes are never embedded. '?limit=' trims the list from " +
                "the end and sets 'has_more' to true, which is computed from the real total " +
                "before trimming, so a truncated list never looks complete. There is no cursor " +
                "paging: 'first_id' and 'last_id' describe the returned window only. A " +
                "conversation with no history returns an empty list, and so does an identifier " +
                "that only another tenant uses. 404 means the caller is refused: the registered " +
                "authorization handler denied the read, or the session belongs to another user.")
            .Produces<ItemListResource>(StatusCodes.Status200OK)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status403Forbidden)
            .Produces<OpenAICompatSupport.OpenAIErrorEnvelope>(StatusCodes.Status404NotFound);
    }

    /// <summary>The most characters the body of a conversation create may hold.</summary>
    private const int MaxCreateBodyCharacters = 65_536;

    private static async Task<IResult> CreateAsync(
        HttpContext httpContext,
        ITenantContext tenantContext,
        CancellationToken cancellationToken)
    {
        // The body is optional; OpenAI accepts 'metadata'.
        //
        // Read as raw text; ContentLength is NOT TRUSTED: chunked transfer
        // carries no header and ContentLength is null — measured, the
        // client's metadata was silently getting dropped. The distinction
        // between an empty body and a malformed body is made explicitly here;
        // a malformed body is not silently ignored.
        //
        // The text is decoded in the charset the request declares, as the JSON readers do: decoded as UTF-8
        // whatever it said, a metadata value in another charset lost every character UTF-8 does not share
        // with it, and the answer was still 200.
        JsonElement body = default;

        // The body is 'metadata' and nothing else (sixteen short pairs), so a limit far above any
        // real one is enough; the read stops there instead of holding whatever the server admits.
        var buffer = new char[MaxCreateBodyCharacters + 1];
        int read;

        using (var reader = new StreamReader(httpContext.Request.Body, RequestBodyBinding.DeclaredEncoding(httpContext.Request)))
        {
            read = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        if (read > MaxCreateBodyCharacters)
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status400BadRequest,
                $"Body is too large: a conversation takes at most {MaxCreateBodyCharacters} characters of 'metadata'.");
        }

        var raw = new string(buffer, 0, read);

        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var document = JsonDocument.Parse(raw);
                body = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                return OpenAICompatSupport.Error(
                    StatusCodes.Status400BadRequest,
                    $"Body could not be parsed: {ex.Message}");
            }
        }

        // OpenAI also accepts initial 'items'. Tracon does not
        // seed a session from them, so a non-empty list is refused, not dropped.
        if (body.ValueKind == JsonValueKind.Object &&
            body.TryGetProperty("items", out var items) &&
            items.ValueKind is not JsonValueKind.Null &&
            !(items.ValueKind == JsonValueKind.Array && items.GetArrayLength() == 0))
        {
            return OpenAICompatSupport.Error(
                StatusCodes.Status400BadRequest,
                "Initial 'items' are not supported: a conversation starts empty. " +
                "Send the first turn to /v1/responses with this conversation's id.");
        }

        var metadata = ReadMetadata(body);
        var conversation = new ConversationResource(
            ConversationIdPrefix + TraconId.NewId().ToString("N"),
            "conversation",
            OpenAICompatSupport.UnixNow(),
            metadata);

        return Results.Json(conversation, OpenAICompatSupport.JsonOptions, statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> RetrieveAsync(
        string conversationId,
        HttpContext httpContext,
        ISessionStore sessions,
        ITenantContext tenantContext,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? sessionOwnershipOptions,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        conversationId = SentRouteValue.Of(httpContext, conversationId);

        // A conversation id is local to the calling tenant: an id that only
        // another tenant holds is an unused id here, a reservation like any
        // other. The gate refuses only a store that hands back a record
        // belonging to another tenant.
        if (!await SessionTenantGate
                .MayUseAsync(sessions, conversationId, tenantContext.TenantId, cancellationToken)
                .ConfigureAwait(false))
        {
            return NotFound(conversationId);
        }

        // 🚨 The consumer's own handler is asked HERE too, not only on the
        // /api/sessions route: this surface reaches the very same sessions
        // under a different name, and already had to come back for it
        // once with the ownership boundary. Asked AFTER the tenant is settled
        // and BEFORE any state is read, and the gate's own problem body
        // is deliberately DISCARDED — this endpoint answers in the OpenAI error
        // shape.
        //
        // 🚨 What that does and does NOT buy, on THIS endpoint: a refusal is
        // the only way to get a 404 here, because an identifier nobody in this
        // tenant has used answers 200 — a conversation id is a RESERVATION and
        // the session is born on the first /v1/responses call (see the type
        // remarks). The identity-hiding 404 of /api/sessions/{id} therefore
        // has no equivalent to preserve here.
        if (await RunAuthorizationGate
                .CheckSessionAsync(runAuthorizationHandler, tenantContext, conversationId, attributionContext, SessionAccess.Read, httpContext, cancellationToken)
                .ConfigureAwait(false) is not null)
        {
            return NotFound(conversationId);
        }

        // 🚨 The OpenAI-compatible surface reaches the SAME sessions under a
        // different name, so it needs the same ownership boundary.
        // Leaving it out made `/api/sessions/{id}` answer 404 for another
        // user's session while `/v1/conversations/{id}/items` returned its
        // whole history: one door locked, the one beside it open. The answer
        // is this endpoint's OWN "not found", byte for byte the handler gate's
        // above.
        if (await SessionOwnershipGate
                .DeniesAsync(sessionOwnershipOptions, attributionContext, sessions, conversationId, httpContext, cancellationToken)
                .ConfigureAwait(false))
        {
            return NotFound(conversationId);
        }

        var record = await sessions.GetAsync(conversationId, cancellationToken).ConfigureAwait(false);

        // If there is no record the conversation has not been used yet; the identifier is valid and an empty result is returned.
        var conversation = new ConversationResource(
            conversationId,
            "conversation",
            (record?.CreatedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
            Metadata: null);

        return Results.Json(conversation, OpenAICompatSupport.JsonOptions, statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> DeleteAsync(
        string conversationId,
        HttpContext httpContext,
        ISessionStore sessions,
        SessionDeletion deletion,
        ITenantContext tenantContext,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? sessionOwnershipOptions,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        conversationId = SentRouteValue.Of(httpContext, conversationId);

        if (!await SessionTenantGate
                .MayUseAsync(sessions, conversationId, tenantContext.TenantId, cancellationToken)
                .ConfigureAwait(false))
        {
            return NotFound(conversationId);
        }

        // Same handler gate as RetrieveAsync above, with the access this
        // endpoint actually performs. Checked BEFORE the delete: a denial must
        // leave the conversation, and the session under it, untouched.
        if (await RunAuthorizationGate
                .CheckSessionAsync(runAuthorizationHandler, tenantContext, conversationId, attributionContext, SessionAccess.Delete, httpContext, cancellationToken)
                .ConfigureAwait(false) is not null)
        {
            return NotFound(conversationId);
        }

        // Same boundary as RetrieveAsync above, and the same "not found" body.
        if (await SessionOwnershipGate
                .DeniesAsync(sessionOwnershipOptions, attributionContext, sessions, conversationId, httpContext, cancellationToken)
                .ConfigureAwait(false))
        {
            return NotFound(conversationId);
        }

        // The same deletion DELETE /api/sessions/{id} makes: the session, the copy of its content and
        // its attachments. A conversation that was never used has no record and deletes nothing.
        var deleted = await deletion.DeleteAsync(conversationId, cancellationToken).ConfigureAwait(false);

        return Results.Json(
            new DeletedResource(conversationId, "conversation.deleted", deleted),
            OpenAICompatSupport.JsonOptions,
            statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListItemsAsync(
        string conversationId,
        HttpContext httpContext,
        ISessionStore sessions,
        IAgentCatalog catalog,
        ChatHistoryProvider chatHistory,
        ITenantContext tenantContext,
        [FromServices] IRunAuthorizationHandler? runAuthorizationHandler,
        [FromServices] IRunAttributionContext? attributionContext,
        [FromServices] IOptionsMonitor<TraconSessionOwnershipOptions>? sessionOwnershipOptions,
        ILoggerFactory loggerFactory,
        int? limit,
        CancellationToken cancellationToken)
    {
        // The route value keeps an encoded slash encoded: everything below, the access checks first, acts on the id the caller sent.
        conversationId = SentRouteValue.Of(httpContext, conversationId, segmentsAfter: 1);

        if (!await SessionTenantGate
                .MayUseAsync(sessions, conversationId, tenantContext.TenantId, cancellationToken)
                .ConfigureAwait(false))
        {
            return NotFound(conversationId);
        }

        // Same handler gate as RetrieveAsync above; reading a conversation's
        // items IS reading the session's chat history.
        if (await RunAuthorizationGate
                .CheckSessionAsync(runAuthorizationHandler, tenantContext, conversationId, attributionContext, SessionAccess.Read, httpContext, cancellationToken)
                .ConfigureAwait(false) is not null)
        {
            return NotFound(conversationId);
        }

        // Same boundary as RetrieveAsync above, and the same "not found" body.
        if (await SessionOwnershipGate
                .DeniesAsync(sessionOwnershipOptions, attributionContext, sessions, conversationId, httpContext, cancellationToken)
                .ConfigureAwait(false))
        {
            return NotFound(conversationId);
        }

        var record = await sessions.GetAsync(conversationId, cancellationToken).ConfigureAwait(false);

        var messages = record is null
            ? null
            : await ChatHistoryReader
                .ReadAsync(record, catalog, chatHistory, loggerFactory, cancellationToken)
                .ConfigureAwait(false);

        var items = new List<ItemResource>();

        foreach (var message in messages ?? [])
        {
            items.AddRange(ToItems(message));
        }

        // 🚨 HasMore used to be written as a fixed 'false'; truncated items
        // appeared to silently vanish. The real total is measured BEFORE trimming.
        var hasMore = false;

        if (limit is { } max && max > 0 && items.Count > max)
        {
            items = items[..max];
            hasMore = true;
        }

        var list = new ItemListResource(
            "list",
            items,
            items.Count == 0 ? null : items[0].Id,
            items.Count == 0 ? null : items[^1].Id,
            hasMore);

        return Results.Json(list, OpenAICompatSupport.JsonOptions, statusCode: StatusCodes.Status200OK);
    }

    /// <summary>
    /// Converts a <see cref="ChatMessage"/> into OpenAI item resources.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A single message can produce more than one item: the model can both
    /// call a tool and return text. Order is preserved.
    /// </para>
    /// <para>
    /// An image or a file a user sent is a <see cref="UriContent"/> reference in the stored message, and it is listed
    /// as the <c>input_image</c> or <c>input_file</c> part the OpenAI item format defines, in its place among the
    /// message's other parts. The part points at the reference as stored (the attachment endpoint's address for an
    /// upload, the link itself for a remote image); the bytes are never embedded. An assistant message lists no such
    /// part: the item format has none for a reply.
    /// </para>
    /// </remarks>
    internal static IEnumerable<ItemResource> ToItems(ChatMessage message)
    {
        var isAssistant = message.Role == ChatRole.Assistant;
        var textParts = new List<ItemContent>();

        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    textParts.Add(new ItemContent(isAssistant ? "output_text" : "input_text", text.Text));
                    break;

                case UriContent reference when !isAssistant:
                    textParts.Add(ToAttachmentPart(reference));
                    break;

                case FunctionCallContent call:
                    yield return new ItemResource(
                        Id: "fc_" + TraconId.NewId().ToString("N"),
                        Type: "function_call",
                        Status: "completed",
                        Role: null,
                        Content: null,
                        CallId: call.CallId,
                        Name: call.Name,
                        Arguments: FormatArguments(call),
                        Output: null);
                    break;

                case FunctionResultContent result:
                    yield return new ItemResource(
                        Id: "fco_" + TraconId.NewId().ToString("N"),
                        Type: "function_call_output",
                        Status: result.Exception is null ? "completed" : "incomplete",
                        Role: null,
                        Content: null,
                        CallId: result.CallId,
                        Name: null,
                        Arguments: null,
                        // Never the exception's message: it can carry a connection string or a path, and
                        // the result is what the model was given in its place.
                        Output: result.Result?.ToString());
                    break;

                default:
                    break;
            }
        }

        if (textParts.Count > 0)
        {
            yield return new ItemResource(
                Id: "msg_" + TraconId.NewId().ToString("N"),
                Type: "message",
                Status: "completed",
                Role: message.Role.Value,
                Content: textParts,
                CallId: null,
                Name: null,
                Arguments: null,
                Output: null);
        }
    }

    /// <summary>Builds the part that lists an image or a file by its reference.</summary>
    /// <param name="reference">The stored reference.</param>
    /// <returns>An <c>input_image</c> part for an image, an <c>input_file</c> part for anything else.</returns>
    /// <remarks>
    /// The reference keeps what the part said about itself: an image's <c>detail</c> (the item format requires one, so
    /// <c>auto</c> stands for a part that said none) and a file's name. Both come back from the session store as
    /// JSON, not as the strings they were stored as.
    /// </remarks>
    private static ItemContent ToAttachmentPart(UriContent reference)
    {
        var address = reference.Uri.OriginalString;

        return reference.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? new ItemContent("input_image", ImageUrl: address, Detail: ReadText(reference, "detail") ?? "auto")
            : new ItemContent("input_file", FileUrl: address, FileName: ReadText(reference, AttachmentUriReference.NameProperty));
    }

    private static string? ReadText(AIContent content, string property)
    {
        if (content.AdditionalProperties is not { } properties || !properties.TryGetValue(property, out var value))
        {
            return null;
        }

        var text = value switch
        {
            string literal => literal,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            _ => null,
        };

        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string? FormatArguments(FunctionCallContent call)
        => call.Arguments is null || call.Arguments.Count == 0
            ? null
            : JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions);

    private static IResult NotFound(string conversationId)
        => OpenAICompatSupport.Error(
            StatusCodes.Status404NotFound,
            $"'{conversationId}' was not found.",
            type: TraconErrorTypes.NotFoundError);

    private static Dictionary<string, string>? ReadMetadata(JsonElement body)
    {
        if (body.ValueKind is not JsonValueKind.Object ||
            !body.TryGetProperty("metadata", out var metadata) ||
            metadata.ValueKind is not JsonValueKind.Object)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var property in metadata.EnumerateObject())
        {
            if (property.Value.ValueKind is JsonValueKind.String)
            {
                result[property.Name] = property.Value.GetString()!;
            }
        }

        return result.Count == 0 ? null : result;
    }

    // The responses of this surface are written without their null members, but the published schema marks every
    // member of these two records required (a nullable one is required and nullable), and a client generated from the
    // document reads an absent member as a violation. The members that can be null are written even then.
    [Description("A conversation of the Conversations API.")]
    private sealed record ConversationResource(
        [property: JsonPropertyName("id"), Description("Identifier of the conversation.")] string Id,
        [property: JsonPropertyName("object"), Description("Always `conversation`.")] string Object,
        [property: JsonPropertyName("created_at"), Description("Creation time, in Unix seconds.")] long CreatedAt,
        [property: JsonPropertyName("metadata"), JsonIgnore(Condition = JsonIgnoreCondition.Never), Description("The string key-value pairs the conversation was created with; `null` when there are none.")] IReadOnlyDictionary<string, string>? Metadata);

    [Description("The answer to deleting a conversation.")]
    private sealed record DeletedResource(
        [property: JsonPropertyName("id"), Description("Identifier of the conversation the call named.")] string Id,
        [property: JsonPropertyName("object"), Description("Always `conversation.deleted`.")] string Object,
        [property: JsonPropertyName("deleted"), Description("Whether a conversation was deleted; `false` when none matched.")] bool Deleted);

    [Description("One page of the items of a conversation.")]
    private sealed record ItemListResource(
        [property: JsonPropertyName("object"), Description("Always `list`.")] string Object,
        [property: JsonPropertyName("data"), Description("The items of this page.")] IReadOnlyList<ItemResource> Data,
        [property: JsonPropertyName("first_id"), JsonIgnore(Condition = JsonIgnoreCondition.Never), Description("Identifier of the first item of the page; `null` when the page is empty.")] string? FirstId,
        [property: JsonPropertyName("last_id"), JsonIgnore(Condition = JsonIgnoreCondition.Never), Description("Identifier of the last item of the page; `null` when the page is empty.")] string? LastId,
        [property: JsonPropertyName("has_more"), Description("Whether more items follow this page.")] bool HasMore);

    [Description("One item of a conversation: a message, a tool call or a tool result.")]
    internal sealed record ItemResource(
        [property: JsonPropertyName("id"), Description("Identifier of the item.")] string Id,
        [property: JsonPropertyName("type"), Description("`message`, `function_call` or `function_call_output`.")] string Type,
        [property: JsonPropertyName("status"), Description("`completed`, or `incomplete` for a tool result that carries an error.")] string? Status,
        [property: JsonPropertyName("role"), Description("The role of a message item; `null` for the other kinds.")] string? Role,
        [property: JsonPropertyName("content"), Description("The text parts of a message item; `null` for the other kinds.")] IReadOnlyList<ItemContent>? Content,
        [property: JsonPropertyName("call_id"), Description("Identifier that pairs a tool call with its result; `null` for a message item.")] string? CallId,
        [property: JsonPropertyName("name"), Description("The name of the tool a `function_call` item names; `null` for the other kinds.")] string? Name,
        [property: JsonPropertyName("arguments"), Description("The arguments of a `function_call` item as JSON text; `null` for the other kinds.")] string? Arguments,
        [property: JsonPropertyName("output"), Description("The result of a `function_call_output` item as text; `null` for the other kinds.")] string? Output);

    // A part is one of three shapes (text, an image, a file), and a member that does not belong to the shape the part
    // has is left out of the response, so the published schema marks only the type as required.
    [Description("One part of a message item: text, or an image or a file by reference.")]
    internal sealed record ItemContent(
        [property: JsonPropertyName("type"), Description("The part's type: 'input_text' or 'output_text' for text, 'input_image' for an image, 'input_file' for any other file.")] string Type,
        [property: JsonPropertyName("text"), Description("The text of a text part.")] string? Text = null,
        [property: JsonPropertyName("image_url"), Description("Where an image part's image is: the address the attachment endpoint serves it at, or the remote link the user sent. The bytes are never embedded.")] string? ImageUrl = null,
        [property: JsonPropertyName("detail"), Description("How closely the model was asked to look at an image part: 'auto' when the user did not say.")] string? Detail = null,
        [property: JsonPropertyName("file_url"), Description("Where a file part's file is: the address the attachment endpoint serves it at. The bytes are never embedded.")] string? FileUrl = null,
        [property: JsonPropertyName("filename"), Description("The name a file part was uploaded under, when it had one.")] string? FileName = null);
}
