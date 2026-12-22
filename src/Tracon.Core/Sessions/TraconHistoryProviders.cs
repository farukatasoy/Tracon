using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// The history providers Tracon itself registers. Only they are known to keep every property of a stored message, the mark
/// of a context provider's message among them (<see cref="ContextMessageOrigin"/>).
/// </summary>
internal static class TraconHistoryProviders
{
    private static readonly ConditionalWeakTable<ChatHistoryProvider, object> Own = [];

    private static readonly object Marker = new();

    /// <summary>Records a provider Tracon registers.</summary>
    /// <typeparam name="TProvider">The provider type.</typeparam>
    /// <param name="provider">The provider.</param>
    /// <returns>The same provider.</returns>
    public static TProvider Register<TProvider>(TProvider provider)
        where TProvider : ChatHistoryProvider
    {
        ArgumentNullException.ThrowIfNull(provider);

        Own.AddOrUpdate(provider, Marker);

        return provider;
    }

    /// <summary>Tells whether a provider is one of Tracon's own.</summary>
    /// <param name="provider">The provider.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    public static bool IsOwn(ChatHistoryProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        return Own.TryGetValue(provider, out _);
    }
}
