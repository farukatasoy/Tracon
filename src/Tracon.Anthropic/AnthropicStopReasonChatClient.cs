using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Reads the two Anthropic stop reasons the SDK's adapter does not report as what
/// they are: <c>model_context_window_exceeded</c> and <c>pause_turn</c>.
/// </summary>
/// <remarks>
/// <para>
/// Measured (Anthropic SDK 13.23.0, the adapter decompiled 2026-12-21; the mapping is the one the first measure found): <c>ToFinishReason</c> maps
/// <c>end_turn</c> and <c>stop_sequence</c> to <see cref="ChatFinishReason.Stop"/>,
/// <c>max_tokens</c> and <c>model_context_window_exceeded</c> to
/// <see cref="ChatFinishReason.Length"/>, <c>tool_use</c> to
/// <see cref="ChatFinishReason.ToolCalls"/> and <c>refusal</c> to
/// <see cref="ChatFinishReason.ContentFilter"/>; any other reason (<c>pause_turn</c>)
/// passes through as a finish reason of its own name. The stop reason itself is still on
/// the raw representation: the response's <see cref="Message"/>, and the
/// <see cref="RawMessageDeltaEvent"/> of a stream.
/// </para>
/// <para>
/// <c>model_context_window_exceeded</c>: the answer was cut off because the conversation
/// filled the context window. The adapter reports plain <see cref="ChatFinishReason.Length"/>,
/// which would blame the output limit. Reported as
/// <see cref="TraconFinishReasons.ContextWindowExceeded"/> instead, so the registry's
/// finish-reason ring treats it as a cut-off answer and names the window.
/// </para>
/// <para>
/// <c>pause_turn</c>: the API paused a long turn of its own server tools (web search, for
/// one) before the model finished. The turn is not over. As the API documents, the paused
/// response is sent back as it is, as the last assistant message, and the model continues
/// where it stopped; this repeats up to <see cref="MaxPauseContinuations"/> times. The
/// blocks are sent back from the API's own JSON, which the adapter passes on as it is: the
/// continuation carries exactly what the API paused on, not a conversion of it. A turn still paused after the
/// last continuation fails with <see cref="AnthropicTurnPausedException"/>.
/// </para>
/// <para>
/// Sits directly on the adapter, inside <see cref="AnthropicProviderSettingsChatClient"/>, so
/// every continuation goes out with the same settings as the call it continues. Every call
/// is a model call of its own, and its usage counts.
/// </para>
/// </remarks>
internal sealed class AnthropicStopReasonChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    /// <summary>How many times a paused turn is continued before the call fails.</summary>
    internal const int MaxPauseContinuations = 5;

    private const string PauseTurn = "pause_turn";
    private const string ContextWindowExceeded = "model_context_window_exceeded";

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var history = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var response = await base.GetResponseAsync(history, options, cancellationToken).ConfigureAwait(false);
        List<ContentBlockParam>? paused = null;

        for (var continuation = 0; IsPaused(response, out var message); continuation++)
        {
            if (continuation == MaxPauseContinuations)
            {
                throw new AnthropicTurnPausedException(MaxPauseContinuations);
            }

            // The turn so far, as one assistant message: the next call continues it.
            paused ??= [];
            paused.AddRange(message.Content.Select(static block => new ContentBlockParam(block.Json)));

            var next = await base.GetResponseAsync(
                [.. history, AsItIs(paused)],
                options,
                cancellationToken).ConfigureAwait(false);

            response = Merge(response, next);
        }

        if (response.RawRepresentation is Message { StopReason: { } stop }
            && string.Equals(stop.Raw(), ContextWindowExceeded, StringComparison.Ordinal))
        {
            response.FinishReason = TraconFinishReasons.ContextWindowExceeded;
        }

        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        List<ContentBlockParam>? paused = null;

        for (var continuation = 0; ; continuation++)
        {
            var events = new List<RawMessageStreamEvent>();
            string? stopReason = null;

            var request = paused is null ? history : [.. history, AsItIs(paused)];

            await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken)
                .ConfigureAwait(false))
            {
                if (update.RawRepresentation is RawMessageStreamEvent streamEvent)
                {
                    events.Add(streamEvent);

                    if (streamEvent.Value is RawMessageDeltaEvent delta)
                    {
                        stopReason = delta.Delta.StopReason?.Raw();
                    }
                }

                // The adapter writes its mapped reason on the stop event and on the
                // usage update after it. A paused segment is not the end of the turn,
                // and the window's cut is not a plain stop.
                if (string.Equals(stopReason, PauseTurn, StringComparison.Ordinal))
                {
                    update.FinishReason = null;
                }
                else if (string.Equals(stopReason, ContextWindowExceeded, StringComparison.Ordinal))
                {
                    update.FinishReason = TraconFinishReasons.ContextWindowExceeded;
                }

                yield return update;
            }

            if (!string.Equals(stopReason, PauseTurn, StringComparison.Ordinal))
            {
                yield break;
            }

            if (continuation == MaxPauseContinuations)
            {
                throw new AnthropicTurnPausedException(MaxPauseContinuations);
            }

            paused ??= [];
            paused.AddRange(await AggregatedBlocksAsync(events).ConfigureAwait(false));
        }
    }

    private static bool IsPaused(ChatResponse response, [NotNullWhen(true)] out Message? message)
    {
        message = response.RawRepresentation as Message;

        return message?.StopReason is { } reason && string.Equals(reason.Raw(), PauseTurn, StringComparison.Ordinal);
    }

    /// <summary>The paused turn as one assistant message the adapter sends unchanged.</summary>
    /// <remarks>
    /// The adapter passes a content whose raw representation is a
    /// <see cref="ContentBlockParam"/> through as it is (measured on the decompiled
    /// <c>CreateMessageParams</c>), and converts everything else itself.
    /// </remarks>
    private static ChatMessage AsItIs(List<ContentBlockParam> blocks)
        => new(ChatRole.Assistant, [.. blocks.Select(static block => new AIContent { RawRepresentation = block })]);

    /// <summary>Joins a continuation onto the turn it continues: one assistant message, both usages.</summary>
    private static ChatResponse Merge(ChatResponse turn, ChatResponse continuation)
    {
        var usage = turn.Usage;

        if (continuation.Usage is { } more)
        {
            usage = new UsageDetails();
            usage.Add(turn.Usage ?? new UsageDetails());
            usage.Add(more);
        }

        return new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [.. turn.Messages.SelectMany(static message => message.Contents), .. continuation.Messages.SelectMany(static message => message.Contents)])
        {
            MessageId = continuation.Messages.LastOrDefault()?.MessageId,
            CreatedAt = continuation.CreatedAt,
        })
        {
            CreatedAt = continuation.CreatedAt,
            FinishReason = continuation.FinishReason,
            ModelId = continuation.ModelId,
            RawRepresentation = continuation.RawRepresentation,
            ResponseId = continuation.ResponseId,
            Usage = usage,
        };
    }

    /// <summary>The blocks of one streamed message, as the API's JSON.</summary>
    /// <remarks>
    /// The SDK's own <c>MessageContentAggregator</c> builds the message from the stream's events, and its blocks are sent
    /// back the way a buffered turn's are (<see cref="ContentBlockParam"/> over the block's own JSON). Measured on the same
    /// stream as the code that stood here (an earlier SDK release; the aggregator is the code 13.23.0 has): thinking with its signature in pieces, redacted thinking, a text with
    /// two streamed citations and a block of a type the SDK has no name for come out as the JSON the API wrote, and a server
    /// tool's call with its input streamed in pieces is merged by the aggregator itself. The first version of this client
    /// rebuilt the blocks by hand because the aggregator of that time threw on a server tool's first
    /// <c>input_json_delta</c>.
    /// </remarks>
    private static async Task<IEnumerable<ContentBlockParam>> AggregatedBlocksAsync(List<RawMessageStreamEvent> events)
    {
        var message = await events.ToAsyncEnumerable().Aggregate().ConfigureAwait(false);

        return message.Content.Select(static block => new ContentBlockParam(block.Json));
    }
}

/// <summary>
/// The Anthropic API paused a turn more times than Tracon continues one.
/// </summary>
/// <remarks>
/// Thrown by the provider's own client, so the model-call boundary records it like any
/// other provider failure: error type <c>upstream_error</c>, class
/// <see cref="RunErrorClass.ProviderError"/>, and this type's name as the fault. The run
/// does not complete with a half-done turn.
/// </remarks>
internal sealed class AnthropicTurnPausedException(int continuations)
    : Exception(
        $"The Anthropic API paused the turn again after {continuations} continuations (stop reason 'pause_turn'); " +
        "the model did not finish its answer.");
