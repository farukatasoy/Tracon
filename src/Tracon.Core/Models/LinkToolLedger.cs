using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The turn's ledger of completed tool calls as one link of a fallback chain uses it, carried down to the tools the
/// link's own pipeline adds.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="FallbackChatClient"/> wraps the tools of the options it is given. A <see cref="ChatClientSlot.Turn"/> ring of
/// an agent extension sits below it and can add a tool, which the ledger would then not know: the call ran on the first
/// link, and again on the next one. The ledger therefore travels in the request's
/// <see cref="ChatOptions.AdditionalProperties"/> to <see cref="ToolGovernanceChatClient"/>, right above the tool-call loop
/// and below every ring, which wraps what is not wrapped yet and takes the ledger out of the request.
/// </para>
/// <para>
/// One instance stands for one link, and every tool it wraps writes under it. A ring that sends the turn inward twice gets
/// its tool wrapped twice, and the second wrapper must not take the first one's result for the result of another link: a
/// question the same link asks again runs again.
/// </para>
/// <para>
/// A ring that sends new options instead of a changed copy drops the ledger with everything else it did not copy. The
/// tools of the request then still carry it, when the agent has any of its own (<see cref="Take"/>).
/// </para>
/// </remarks>
/// <param name="playback">The ledger of the turn, shared by every link.</param>
internal sealed class LinkToolLedger(RecordedToolPlayback playback)
{
    private const string PropertyName = "tracon.link_tool_ledger";

    /// <summary>Puts the ledger into a request.</summary>
    /// <param name="options">The options of the link, already a copy.</param>
    internal void Attach(ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.AdditionalProperties = options.AdditionalProperties?.Clone() ?? [];
        options.AdditionalProperties[PropertyName] = this;
    }

    /// <summary>Takes the ledger out of a request.</summary>
    /// <param name="options">The options of the request. When they carry the ledger they are replaced by a copy without it.</param>
    /// <returns>The ledger, or <see langword="null"/> when no fallback chain sent the request.</returns>
    internal static LinkToolLedger? Take(ref ChatOptions? options)
    {
        if (options?.AdditionalProperties is { } properties
            && properties.TryGetValue(PropertyName, out var value)
            && value is LinkToolLedger ledger)
        {
            options = options.Clone();
            options.AdditionalProperties!.Remove(PropertyName);

            if (options.AdditionalProperties.Count == 0)
            {
                options.AdditionalProperties = null;
            }

            return ledger;
        }

        foreach (var tool in options?.Tools ?? [])
        {
            if (tool.GetService<RecordedToolPlayback.PlaybackFunction>()?.Owner is LinkToolLedger carried)
            {
                return carried;
            }
        }

        return null;
    }

    /// <summary>Wraps every tool with a server-side body that this ledger does not hold yet.</summary>
    /// <param name="options">The options of the request.</param>
    /// <returns><paramref name="options"/> itself when no tool changes; otherwise a copy.</returns>
    /// <remarks>
    /// A function around a tool of the ledger (a ring that wraps the agent's own tool) is left alone: the body inside it
    /// already runs once, and a second entry for the same call would answer a later question that nobody asked before.
    /// </remarks>
    internal ChatOptions? Apply(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools)
        {
            return options;
        }

        List<AITool>? wrapped = null;

        for (var index = 0; index < tools.Count; index++)
        {
            // A client-side declaration and a hosted tool have no body to guard.
            if (tools[index] is AIFunction function
                && !ReferenceEquals(function.GetService<RecordedToolPlayback.PlaybackFunction>()?.Owner, this))
            {
                wrapped ??= [.. tools];
                wrapped[index] = playback.WrapFor(function, this);
            }
        }

        if (wrapped is null)
        {
            return options;
        }

        var copy = options.Clone();
        copy.Tools = wrapped;

        return copy;
    }
}
