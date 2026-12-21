using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Gives a chunk that carries no message id the id of the message before it, so one streamed answer is one AG-UI message.
/// </summary>
/// <remarks>
/// <para>
/// Microsoft.Extensions.AI reads a chunk with no message id as a continuation of the message before it, unless its role
/// differs. The converter that writes the AG-UI events does not: it opens a text message for every chunk whose id differs
/// from the one before, and a chunk without an id gets one of its own. A provider that streams a word at a time without
/// ids (the example host's echo model, a provider written against the minimum of the abstraction) then produced one
/// assistant message per word, and a front end drew one bubble for each.
/// </para>
/// <para>
/// A chunk that has an id keeps it. Only the missing ones are filled in, and a change of role starts a message of its own,
/// as it does when the chunks are joined into a response.
/// </para>
/// </remarks>
/// <param name="idPrefix">
/// The prefix of a filled-in id: the installation's protocol prefix (<see cref="TraconIdentityOptions.EffectiveProtocolPrefix"/>),
/// so the id is <c>tracon-message-1</c> by default and carries the host's own name when it set one.
/// </param>
internal sealed class AGUIMessageIdStabilizer(string idPrefix)
{
    private string? _current;
    private ChatRole? _role;
    private string? _executorId;
    private int _generated;

    /// <summary>Fills in the message id of a chunk that has none.</summary>
    /// <param name="update">The chunk; its message id is set when it was missing.</param>
    /// <returns>The same chunk.</returns>
    public ChatResponseUpdate Apply(ChatResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);

        var executorId = TryReadExecutorId(update);

        if (update.MessageId is { Length: > 0 } given)
        {
            _current = given;
        }
        else
        {
            var roleChanged = update.Role is { } role && _role is { } previous && role != previous;
            var executorChanged = executorId is not null && _executorId is not null
                && !string.Equals(executorId, _executorId, StringComparison.Ordinal);

            if (_current is null || roleChanged || executorChanged)
            {
                _generated++;
                _current = $"{idPrefix}-message-{_generated}";
            }

            update.MessageId = _current;
        }

        _role = update.Role ?? _role;
        _executorId = executorId ?? _executorId;

        return update;
    }

    internal static string? TryReadExecutorId(ChatResponseUpdate update)
        => update.AdditionalProperties?.TryGetValue("executorId", out var raw) == true
            && raw is string id
            && !string.IsNullOrWhiteSpace(id)
                ? id
                : null;
}
