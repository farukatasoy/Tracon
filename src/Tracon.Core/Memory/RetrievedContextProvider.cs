using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// A context provider whose messages are reference material, such as a text search. It marks them, so the content guards
/// read them as documents even after history or compaction rewrote their source stamp. Everything else is the inner
/// provider's.
/// </summary>
/// <param name="inner">The provider that retrieves the messages.</param>
/// <param name="turnOnly">
/// Whether the source provides the same messages again on the next turn, so the conversation does not keep them
/// (<see cref="ContextMessageOrigin.TurnOnly"/>).
/// </param>
internal sealed class RetrievedContextProvider(AIContextProvider inner, bool turnOnly = false) : AIContextProvider
{
    /// <inheritdoc />
    public override IReadOnlyList<string> StateKeys => inner.StateKeys;

    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null)
        => base.GetService(serviceType, serviceKey) ?? inner.GetService(serviceType, serviceKey);

    /// <inheritdoc />
    protected override async ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        var given = context.AIContext.Messages?.ToList() ?? [];
        context.AIContext.Messages = given;

        var result = GuardInputMarks.MarkRetrieved(
            given, await inner.InvokingAsync(context, cancellationToken).ConfigureAwait(false));

        return turnOnly ? ContextMessageOrigin.TurnOnly(given, result) : result;
    }

    /// <inheritdoc />
    protected override ValueTask InvokedCoreAsync(InvokedContext context, CancellationToken cancellationToken = default)
        => inner.InvokedAsync(context, cancellationToken);
}
