using System.Text;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Shared helper that runs <see cref="ChatMessage"/> lists through
/// <see cref="ContentGuardPipeline"/> and builds a masked copy.
/// </summary>
/// <remarks>
/// <see cref="ContentGuardingChatClient"/> (the request going to the model, using
/// <see cref="MaskAsync"/> with <see cref="ContentGuardPipeline.InspectAsync"/>)
/// and <see cref="RunRecordingAgent"/> (the run record — the <c>RunStarted</c>
/// event and <see cref="IRunInputStore"/>, using <see cref="PreviewAsync"/> with
/// <see cref="ContentGuardPipeline.PreviewAsync"/>) share the SAME
/// message-scanning logic: both must keep the recorded input equal to what the
/// model actually saw. If the guard result diverges between the two, masked or
/// blocked content is left raw in permanent storage.
/// </remarks>
internal static class ContentGuardMessageMasker
{
    /// <summary>
    /// The fixed replacement for a tool result that cannot be normalized into
    /// inspectable text. This text is the final replacement itself — it is
    /// never handed to a guard's pattern match, because there is no real
    /// text to match a pattern against; the whole point is that Tracon
    /// could not read the content it is protecting.
    /// </summary>
    internal const string UninspectableToolResultText = "[Tool result could not be inspected]";

    /// <summary>What the recorded input holds in place of content a guard did not allow.</summary>
    internal const string ContentBlockedText = "[content_blocked]";

    /// <summary>The OpenAI Responses name of the system role, which arrives as written.</summary>
    private static readonly ChatRole DeveloperRole = new("developer");

    /// <summary>
    /// Inspects every message in the given direction and RECORDS A DECISION
    /// (<see cref="ContentGuardPipeline.InspectAsync"/>).
    /// </summary>
    /// <returns>The caller's OWN list if nothing changed (allocation-free path).</returns>
    public static ValueTask<IReadOnlyList<ChatMessage>> MaskAsync(
        ContentGuardPipeline pipeline,
        ContentGuardDirection direction,
        IReadOnlyList<ChatMessage> messages,
        string? modelId,
        CancellationToken cancellationToken)
    {
        var callIdToToolName = BuildToolNameMap(messages);

        return RewriteAsync(
            messages,
            pipeline,
            message => RewriteMessageAsync(
                pipeline, direction, message, modelId, callIdToToolName, recordDecision: true, cancellationToken));
    }

    /// <summary>
    /// Inspects every message in the given direction but does NOT RECORD A DECISION
    /// (<see cref="ContentGuardPipeline.PreviewAsync"/>) — see that method's
    /// docs: this is the only way <c>RunRecordingAgent.BeginRunAsync</c> can
    /// call it safely before the run row exists yet.
    /// </summary>
    /// <returns>The caller's OWN list if nothing changed (allocation-free path).</returns>
    public static ValueTask<IReadOnlyList<ChatMessage>> PreviewAsync(
        ContentGuardPipeline pipeline,
        ContentGuardDirection direction,
        IReadOnlyList<ChatMessage> messages,
        string? modelId,
        CancellationToken cancellationToken)
    {
        var callIdToToolName = BuildToolNameMap(messages);

        return RewriteAsync(
            messages,
            pipeline,
            message => RewriteMessageAsync(
                pipeline, direction, message, modelId, callIdToToolName, recordDecision: false, cancellationToken));
    }

    /// <summary>
    /// Builds a <c>CallId</c> → tool name lookup from every <see cref="FunctionCallContent"/>
    /// in the message list.
    /// </summary>
    /// <remarks>
    /// <see cref="FunctionResultContent"/> carries only a <c>CallId</c>, not the tool's
    /// name — the name lives on the earlier <see cref="FunctionCallContent"/> that
    /// requested the call. The map is built <strong>only if the list contains at
    /// least one <see cref="FunctionResultContent"/></strong>: a plain text-only
    /// conversation (the common case) allocates nothing.
    /// </remarks>
    /// <returns>
    /// The lookup, or <see langword="null"/> if no message carries a tool result.
    /// A missed lookup (a many-turn conversation whose earlier
    /// <see cref="FunctionCallContent"/> fell out of context) is expected and is
    /// <strong>not</strong> an error — the caller falls back to a <see langword="null"/>
    /// tool name while <see cref="ContentGuardSource.ToolResult"/> still applies.
    /// </returns>
    private static Dictionary<string, string>? BuildToolNameMap(IReadOnlyList<ChatMessage> messages)
    {
        var hasToolResult = false;

        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is FunctionResultContent)
                {
                    hasToolResult = true;
                    break;
                }
            }

            if (hasToolResult)
            {
                break;
            }
        }

        if (!hasToolResult)
        {
            return null;
        }

        Dictionary<string, string>? callIdToToolName = null;

        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                {
                    (callIdToToolName ??= new Dictionary<string, string>(StringComparer.Ordinal))[call.CallId] = call.Name;
                }
            }
        }

        return callIdToToolName;
    }

    private static async ValueTask<IReadOnlyList<ChatMessage>> RewriteAsync(
        IReadOnlyList<ChatMessage> messages,
        ContentGuardPipeline pipeline,
        Func<ChatMessage, ValueTask<ChatMessage?>> rewriteAsync)
    {
        List<ChatMessage>? rebuilt = null;

        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];

            var replacement = await rewriteAsync(message).ConfigureAwait(false);

            if (replacement is null)
            {
                rebuilt?.Add(message);
                continue;
            }

            if (rebuilt is null)
            {
                rebuilt = new List<ChatMessage>(messages.Count);

                for (var earlier = 0; earlier < index; earlier++)
                {
                    rebuilt.Add(messages[earlier]);
                }
            }

            rebuilt.Add(replacement);
        }

        return rebuilt ?? messages;
    }

    private static async ValueTask<ChatMessage?> RewriteMessageAsync(
        ContentGuardPipeline pipeline,
        ContentGuardDirection direction,
        ChatMessage message,
        string? modelId,
        IReadOnlyDictionary<string, string>? callIdToToolName,
        bool recordDecision,
        CancellationToken cancellationToken)
    {
        List<AIContent>? contents = null;

        // The text of an instruction Tracon or the framework wrote for its own model call is not read (see
        // ContentGuardingChatClient); binary content in it is nobody's instruction, so the media guards still see it.
        var inspectText = !GuardInputMarks.IsAuthoredInstruction(message);
        var reference = GuardInputMarks.IsRetrievedContext(message);

        for (var index = 0; index < message.Contents.Count; index++)
        {
            var replacement = await RewriteContentAsync(
                message.Contents[index], pipeline, direction, message.Role, callIdToToolName, modelId,
                recordDecision, inspectText, reference, cancellationToken)
                .ConfigureAwait(false);

            if (replacement is null)
            {
                continue;
            }

            contents ??= [.. message.Contents];
            contents[index] = replacement;
        }

        if (contents is null)
        {
            return null;
        }

        var clone = message.Clone();
        clone.Contents = contents;

        // 🚨 The raw representation is DELIBERATELY dropped — see
        // ContentGuardingChatClient for the same rationale.
        clone.RawRepresentation = null;

        return clone;
    }

    /// <summary>
    /// Decides the replacement for one piece of content. Shared by the input
    /// path (<see cref="MaskAsync"/>/<see cref="PreviewAsync"/>) and
    /// <see cref="ContentGuardingChatClient"/>'s output path, so the
    /// fail-closed rule below lives in exactly one place.
    /// </summary>
    /// <remarks>
    /// <see cref="FunctionResultContent"/> that <see cref="ToolResultText.TryGetText"/>
    /// cannot normalize is <strong>unconditionally</strong> replaced with
    /// <see cref="UninspectableToolResultText"/> — it never reaches a guard's
    /// pattern match. Routing it through the guard chain the same way real text
    /// is routed would mean testing a fixed English sentence against every
    /// guard's pattern instead of the tool's real, unexamined output; that
    /// sentence essentially never matches, so the real content would reach the
    /// model and permanent storage completely unmasked despite guards being
    /// registered — the opposite of "content that cannot be inspected is not
    /// let through" (see <see cref="ContentGuardPipeline"/>'s own remarks).
    /// <para>
    /// That replacement is for a result no one can read, not for one that
    /// merely is not a string. An MCP tool answers with <see cref="AIContent"/>
    /// blocks, and <see cref="ToolResultText"/> reads those — so remote tool
    /// output is inspected here, as it must be. Narrowing it back would not
    /// harden anything: it would silently swap every MCP tool's output for a
    /// fixed sentence and leave the guards nothing to examine.
    /// </para>
    /// </remarks>
    /// <param name="content">The content to inspect.</param>
    /// <param name="pipeline">The guard pipeline.</param>
    /// <param name="direction">The direction of the inspection.</param>
    /// <param name="role">
    /// The role of the message the content came from. Drives source
    /// classification for content that is not a tool result (see
    /// <see cref="ClassifySource"/>).
    /// </param>
    /// <param name="callIdToToolName">
    /// The <c>CallId</c> → tool name lookup built by <see cref="BuildToolNameMap"/>,
    /// or <see langword="null"/> if the caller has none (for example, the output
    /// path, which never inspects a tool result).
    /// </param>
    /// <param name="modelId">The identity of the model being called.</param>
    /// <param name="recordDecision">Whether the decision should be recorded.</param>
    /// <param name="inspectText">
    /// Whether the text guards read this content. <see langword="false"/> for an instruction of Tracon's or the
    /// framework's own model call, whose binary content the media guards still inspect.
    /// </param>
    /// <param name="reference">Whether the message is reference material a context provider retrieved.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The replacement content, or <see langword="null"/> if unchanged.</returns>
    public static async ValueTask<AIContent?> RewriteContentAsync(
        AIContent content,
        ContentGuardPipeline pipeline,
        ContentGuardDirection direction,
        ChatRole? role,
        IReadOnlyDictionary<string, string>? callIdToToolName,
        string? modelId,
        bool recordDecision,
        bool inspectText,
        bool reference,
        CancellationToken cancellationToken)
    {
        inspectText &= pipeline.HasTextGuards;

        AIContent? materialized = null;

        // A one-shot content sequence in a tool result can be read once. With a media guard it is read here, and the
        // model receives the very items the guard inspected.
        if (pipeline.HasMediaGuards &&
            content is FunctionResultContent { Result: IEnumerable<AIContent> sequence } lazy &&
            sequence is not IReadOnlyList<AIContent>)
        {
            materialized = content = new FunctionResultContent(lazy.CallId, sequence.ToList())
            {
                Exception = lazy.Exception,
                AdditionalProperties = lazy.AdditionalProperties,
            };
        }

        if (inspectText &&
            content is FunctionResultContent { Result: var result } &&
            !TryReadToolResult(result, pipeline, out _))
        {
            if (recordDecision)
            {
                await ContentGuardPipeline.RecordUninspectableToolResultAsync(direction, cancellationToken).ConfigureAwait(false);
            }

            return WriteText(content, UninspectableToolResultText);
        }

        var (source, toolName) = ClassifySource(content, role, reference, callIdToToolName);

        if (pipeline.HasMediaGuards &&
            !await InspectMediaAsync(content, pipeline, direction, source, toolName, modelId, recordDecision, cancellationToken)
                .ConfigureAwait(false))
        {
            return WriteText(content, ContentBlockedText);
        }

        if (inspectText && TextFiles.Find(content) is { } file)
        {
            return await RewriteTextFileAsync(file, pipeline, direction, source, modelId, recordDecision, cancellationToken)
                .ConfigureAwait(false) ?? materialized;
        }

        if (!inspectText || ReadInspectableText(content, pipeline) is not { Length: > 0 } text)
        {
            return materialized;
        }

        var rewritten = recordDecision
            ? await pipeline.InspectAsync(direction, text, source, toolName, modelId, cancellationToken).ConfigureAwait(false)
            : await pipeline.PreviewAsync(direction, text, source, toolName, modelId, cancellationToken).ConfigureAwait(false);

        return rewritten is null ? materialized : WriteText(content, rewritten);
    }

    /// <summary>
    /// Gives a text file to the text guards: a file a model reads is text. A file that cannot be read the way the model
    /// reads it is not let through.
    /// </summary>
    /// <returns>The replacement content, or <see langword="null"/> if unchanged.</returns>
    private static async ValueTask<AIContent?> RewriteTextFileAsync(
        DataContent file,
        ContentGuardPipeline pipeline,
        ContentGuardDirection direction,
        ContentGuardSource source,
        string? modelId,
        bool recordDecision,
        CancellationToken cancellationToken)
    {
        if (!TextFiles.TryRead(file, out var text))
        {
            if (!recordDecision)
            {
                return new TextContent(ContentBlockedText);
            }

            await pipeline.BlockUninspectableTextFileAsync(direction, cancellationToken).ConfigureAwait(false);
        }

        // An attached file is reference material; a file the model wrote stays the model's.
        var fileSource = source == ContentGuardSource.ModelOutput ? source : ContentGuardSource.Document;

        var rewritten = recordDecision
            ? await pipeline.InspectAsync(direction, text, fileSource, toolName: null, modelId, cancellationToken).ConfigureAwait(false)
            : await pipeline.PreviewAsync(direction, text, fileSource, toolName: null, modelId, cancellationToken).ConfigureAwait(false);

        if (rewritten is null)
        {
            return null;
        }

        var mediaType = file.MediaType.Split(';', 2)[0].Trim();

        return new DataContent(Encoding.UTF8.GetBytes(rewritten), mediaType)
        {
            Name = file.Name,
            AdditionalProperties = file.AdditionalProperties,
        };
    }

    /// <summary>Gives every piece of binary content a content item carries to the media guards.</summary>
    /// <returns>
    /// <see langword="false"/> only when <paramref name="recordDecision"/> is off and a guard does not allow an item; a
    /// recording inspection throws instead.
    /// </returns>
    private static async ValueTask<bool> InspectMediaAsync(
        AIContent content,
        ContentGuardPipeline pipeline,
        ContentGuardDirection direction,
        ContentGuardSource source,
        string? toolName,
        string? modelId,
        bool recordDecision,
        CancellationToken cancellationToken)
    {
        if (CollectMedia(content) is not { } media)
        {
            return true;
        }

        foreach (var item in media)
        {
            if (recordDecision)
            {
                await pipeline
                    .InspectMediaAsync(direction, item.Data, item.MediaType, source, toolName, modelId, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (await pipeline
                .PreviewMediaAsync(direction, item.Data, item.MediaType, source, toolName, modelId, cancellationToken)
                .ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The binary content a content item carries: inline bytes, a <c>data:</c> address, and the same inside a tool result
    /// or a hosted tool's outputs. An external address and a provider file id carry no bytes.
    /// </summary>
    private static List<DataContent>? CollectMedia(AIContent content)
    {
        List<DataContent>? media = null;

        Collect(content);

        return media;

        void Collect(object? value)
        {
            switch (value)
            {
                case DataContent data:
                    (media ??= []).Add(data);
                    break;

                // An attachment reference is a relative address, and a relative address has no scheme to read.
                case UriContent { Uri: { IsAbsoluteUri: true, Scheme: "data" } } uri:
                    (media ??= []).Add(new DataContent(uri.Uri.OriginalString, uri.MediaType));
                    break;

                case FunctionResultContent function:
                    Collect(function.Result);
                    break;

                case CodeInterpreterToolResultContent code:
                    Collect(code.Outputs);
                    break;

                case ImageGenerationToolResultContent image:
                    Collect(image.Outputs);
                    break;

                case McpServerToolResultContent mcp:
                    Collect(mcp.Outputs);
                    break;

                case WebSearchToolResultContent search:
                    Collect(search.Outputs);
                    break;

                case IEnumerable<AIContent> items:
                    foreach (var item in items)
                    {
                        Collect(item);
                    }

                    break;
            }
        }
    }

    /// <summary>The text the text guards read.</summary>
    private static string? ReadInspectableText(AIContent content, ContentGuardPipeline pipeline)
        => content is FunctionResultContent { Result: var result } && TryReadToolResult(result, pipeline, out var text)
            ? text
            : ReadText(content);

    /// <summary>
    /// Reads a tool result as the text guards see it: a text file in it as its text, not as base64. With a media guard
    /// registered, its image, audio and video bytes are left to that guard: the text guards read a short mark in their
    /// place.
    /// </summary>
    /// <returns><see langword="false"/> when the result, or a text file in it, cannot be read.</returns>
    private static bool TryReadToolResult(object? result, ContentGuardPipeline pipeline, out string? text)
    {
        var readable = result;

        if (result is DataContent or UriContent or IReadOnlyList<AIContent>)
        {
            var items = result is AIContent single ? [single] : (IReadOnlyList<AIContent>)result;
            List<AIContent>? replaced = null;

            for (var index = 0; index < items.Count; index++)
            {
                if (TextFiles.Find(items[index]) is not { } file)
                {
                    continue;
                }

                if (!TextFiles.TryRead(file, out var fileText))
                {
                    text = null;

                    return false;
                }

                replaced ??= [.. items];
                replaced[index] = new TextContent(fileText);
            }

            readable = replaced ?? result;
        }

        if (pipeline.HasMediaGuards && WithoutBinaryMedia(readable) is { } redacted)
        {
            readable = redacted;
        }

        return ToolResultText.TryGetText(readable, out text);
    }

    private static object? WithoutBinaryMedia(object? result) => result switch
    {
        DataContent data when IsBinaryMedia(data) => Mark(data),
        IReadOnlyList<AIContent> items when items.Any(static item => item is DataContent data && IsBinaryMedia(data))
            => items.Select(static item => item is DataContent data && IsBinaryMedia(data) ? (AIContent)Mark(data) : item).ToList(),
        _ => null,
    };

    private static bool IsBinaryMedia(DataContent data)
        => data.HasTopLevelMediaType("image") || data.HasTopLevelMediaType("audio") || data.HasTopLevelMediaType("video");

    private static TextContent Mark(DataContent data) => new($"[binary content: {data.MediaType}]");

    /// <summary>
    /// Classifies where a piece of inspectable text came from.
    /// </summary>
    /// <remarks>
    /// A <see cref="FunctionResultContent"/> is always <see cref="ContentGuardSource.ToolResult"/>
    /// regardless of the message's role — this is deliberate: the source
    /// classification must not depend on tool-name resolution succeeding
    /// (see <see cref="ContentGuardContext.ToolName"/>). Reference material — a run's document, and what a context
    /// provider retrieved — is <see cref="ContentGuardSource.Document"/> although a user message carries it. A system or
    /// developer message of the request is untrusted text like a user's: an agent's instructions do not travel in the
    /// message list. Everything else is classified by the message's role: a previous turn's assistant text
    /// replayed as history is still <see cref="ContentGuardSource.ModelOutput"/>
    /// even though it is being sent to the model again (direction
    /// <see cref="ContentGuardDirection.Input"/>) — the classification tracks
    /// where the text originated, not which way it is currently travelling.
    /// </remarks>
    private static (ContentGuardSource Source, string? ToolName) ClassifySource(
        AIContent content, ChatRole? role, bool reference, IReadOnlyDictionary<string, string>? callIdToToolName)
    {
        if (content is FunctionResultContent { CallId: var callId })
        {
            var toolName = callIdToToolName is not null && callIdToToolName.TryGetValue(callId, out var name)
                ? name
                : null;

            return (ContentGuardSource.ToolResult, toolName);
        }

        if (reference || DocumentChannelMessageBuilder.TryGetSummary(content, out _))
        {
            return (ContentGuardSource.Document, null);
        }

        if (role == ChatRole.User || role == ChatRole.System || role == DeveloperRole)
        {
            return (ContentGuardSource.UserMessage, null);
        }

        if (role == ChatRole.Assistant)
        {
            return (ContentGuardSource.ModelOutput, null);
        }

        return (ContentGuardSource.Unknown, null);
    }

    /// <summary>
    /// Reads inspectable text; <see langword="null"/> for content that is not
    /// text at all (an attachment, a function call). A <see cref="FunctionResultContent"/>
    /// that cannot be normalized is handled by <see cref="RewriteContentAsync"/>
    /// BEFORE this is reached — it is never routed here.
    /// </summary>
    /// <remarks>
    /// <see cref="FunctionResultContent"/> is deliberately covered: a tool
    /// result is part of the content the model sees, and malicious text returned
    /// by a remote MCP tool enters exactly through here.
    /// </remarks>
    public static string? ReadText(AIContent content) => content switch
    {
        TextContent text => text.Text,
        FunctionResultContent { Result: var result } when ToolResultText.TryGetText(result, out var text) => text,
        _ => null,
    };

    public static AIContent WriteText(AIContent content, string text) => content switch
    {
        FunctionResultContent result => new FunctionResultContent(result.CallId, text) { Exception = result.Exception },

        // A masked document stays a document, with a mark built from the
        // masked text so neither the raw name nor the raw hash survives the guard.
        TextContent when DocumentChannelMessageBuilder.TryGetSummary(content, out _) => DocumentChannelMessageBuilder.BuildMasked(text),
        _ => new TextContent(text),
    };
}
