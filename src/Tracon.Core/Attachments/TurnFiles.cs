using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Tells which files of a model request belong to the turn that is running. A provider refuses such a file when its API
/// cannot carry it, and sends a note in place of an older one.
/// </summary>
/// <remarks>
/// <para>
/// A file belongs to this turn when the caller's input holds it and no answer follows it. That is enough for the first
/// call of a turn. A later call may read the same message back from the history: the turn goes on after an approval, or a
/// loop asks again. Such a message is marked before the pipeline sees it (<see cref="Mark"/>), so every call of the turn
/// treats the file alike. The mark is on a copy, and never reaches the history.
/// </para>
/// <para>
/// A workflow hands an earlier step's answer to the next agent as a user message. The step marks what it answers
/// (<see cref="AnswerProperty"/>), and the mark travels with the message.
/// </para>
/// </remarks>
internal static class TurnFiles
{
    /// <summary>The <see cref="ChatMessage.AdditionalProperties"/> key of a message an agent of a workflow step answered with.</summary>
    public const string AnswerProperty = "tracon.stepAnswer";

    private const string FileProperty = "tracon.turnFile";

    // Compared by reference: what arrives over a wire or out of a store is another instance.
    private static readonly string FileToken = new("turn".AsSpan());

    /// <summary>Tells whether the files of a message belong to the turn that is running.</summary>
    /// <param name="message">The message.</param>
    /// <param name="index">Its index in the request.</param>
    /// <param name="lastAnswer">What <see cref="LastAnswer"/> gave for the request.</param>
    /// <returns><see langword="true"/> for a message of this turn.</returns>
    public static bool BelongToTurn(ChatMessage message, int index, int lastAnswer)
        => (index > lastAnswer && message.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External)
            || (message.AdditionalProperties?.TryGetValue(FileProperty, out var value) == true && ReferenceEquals(value, FileToken));

    /// <summary>The index of the last message that holds an answer, or <c>-1</c>.</summary>
    /// <param name="messages">The request.</param>
    /// <returns>The index.</returns>
    /// <remarks>
    /// A message that only calls tools or asks for input is part of the turn that is running, and a context provider adds
    /// its own messages after the input, an assistant one included.
    /// </remarks>
    public static int LastAnswer(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];

            if ((message.Role == ChatRole.Assistant || message.AdditionalProperties?.ContainsKey(AnswerProperty) == true)
                && message.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.AIContextProvider
                && !message.Contents.Any(static content => content is ToolCallContent or InputRequestContent)
                && message.Contents.Any(static content => content is TextContent or DataContent or UriContent))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>Marks the messages of a request whose files are this turn's although they were read from the history.</summary>
    /// <param name="request">The request of one turn of the agent.</param>
    /// <param name="ledger">The files the earlier calls of the run counted to the turn; <see langword="null"/> outside a recorded run.</param>
    /// <returns>The request itself when nothing is to be marked.</returns>
    public static IReadOnlyList<ChatMessage> Mark(IReadOnlyList<ChatMessage> request, TurnFileLedger? ledger)
    {
        List<ChatMessage>? marked = null;
        int? lastAnswer = null;
        bool? goesOn = null;

        // Indexed: every turn passes here and almost none has a file, so the common case allocates nothing.
        for (var index = 0; index < request.Count; index++)
        {
            var message = request[index];

            if (message.Role != ChatRole.User || !HoldsFile(message))
            {
                continue;
            }

            lastAnswer ??= LastAnswer(request);

            if (BelongToTurn(message, index, lastAnswer.Value))
            {
                ledger?.Add(message);

                continue;
            }

            if (message.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.ChatHistory)
            {
                continue;
            }

            if (ledger?.Holds(message) != true)
            {
                if (index <= lastAnswer.Value || !(goesOn ??= OnlyAnswersPendingCalls(request)))
                {
                    continue;
                }

                ledger?.Add(message);
            }

            var copy = message.Clone();
            copy.AdditionalProperties = message.AdditionalProperties is { } existing ? new AdditionalPropertiesDictionary(existing) : [];
            copy.AdditionalProperties[FileProperty] = FileToken;
            marked ??= [.. request];
            marked[index] = copy;
        }

        return marked ?? request;
    }

    /// <summary>Whether a content item is a file: inline bytes, an address or a provider's file.</summary>
    /// <param name="content">The content.</param>
    /// <returns><see langword="true"/> for a file.</returns>
    public static bool IsFile(AIContent content) => content is DataContent or UriContent or HostedFileContent;

    private static bool HoldsFile(ChatMessage message)
    {
        for (var index = 0; index < message.Contents.Count; index++)
        {
            if (IsFile(message.Contents[index]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the input of this turn brings only answers to what an earlier run left open (an approval, a client tool's
    /// result), so the turn that asked goes on. A user's new message starts a new turn.
    /// </summary>
    private static bool OnlyAnswersPendingCalls(IReadOnlyList<ChatMessage> request)
    {
        var answers = false;

        foreach (var message in request)
        {
            if (message.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.External || message.Role == ChatRole.System)
            {
                continue;
            }

            if (message.Contents.Count == 0 || !message.Contents.All(static content => content is InputResponseContent or ToolResultContent))
            {
                return false;
            }

            answers = true;
        }

        return answers;
    }
}

/// <summary>
/// The provider client's own answer to whether it can send a request's files, asked before anything of the turn runs.
/// </summary>
/// <remarks>
/// The refusal comes from right above the provider's client, below the tool-call loop. A turn that goes on after an
/// approval runs the approved tool first, and a stream that has already told about the tool cannot move to the next
/// fallback link. The attachment ring, above the loop, asks this first in such a turn.
/// </remarks>
internal interface ITurnFileCheck
{
    /// <summary>Refuses a request that holds a file of the running turn the provider cannot send.</summary>
    /// <param name="messages">The request, its attachments resolved.</param>
    /// <exception cref="TraconAttachmentUnsupportedException">A file of the turn cannot be sent.</exception>
    void Check(IReadOnlyList<ChatMessage> messages);
}

/// <summary>The files a run counted to its own turn, so a later call of the run finds them again in the history.</summary>
/// <remarks>
/// A file is known by what it names, not by its instance: a history read from a store holds other objects.
/// </remarks>
internal sealed class TurnFileLedger
{
    private readonly Lock _gate = new();
    private readonly List<AIContent> _files = [];

    /// <summary>Counts the files of a message to the turn.</summary>
    /// <param name="message">The message.</param>
    public void Add(ChatMessage message)
    {
        lock (_gate)
        {
            foreach (var content in message.Contents)
            {
                if (TurnFiles.IsFile(content) && !_files.Exists(known => IsSame(known, content)))
                {
                    _files.Add(content);
                }
            }
        }
    }

    /// <summary>Tells whether a message holds a file of the turn.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="true"/> when one of its files was counted.</returns>
    public bool Holds(ChatMessage message)
    {
        lock (_gate)
        {
            return _files.Count > 0 && message.Contents.Any(content => _files.Exists(known => IsSame(known, content)));
        }
    }

    private static bool IsSame(AIContent known, AIContent content)
        => ReferenceEquals(known, content) || (known, content) switch
        {
            (UriContent left, UriContent right) => left.Uri == right.Uri
                && string.Equals(left.MediaType, right.MediaType, StringComparison.OrdinalIgnoreCase),
            (HostedFileContent left, HostedFileContent right) => string.Equals(left.FileId, right.FileId, StringComparison.Ordinal),
            (DataContent left, DataContent right) => string.Equals(left.MediaType, right.MediaType, StringComparison.OrdinalIgnoreCase)
                && left.Data.Length == right.Data.Length
                && left.Data.Span.SequenceEqual(right.Data.Span),
            _ => false,
        };
}
