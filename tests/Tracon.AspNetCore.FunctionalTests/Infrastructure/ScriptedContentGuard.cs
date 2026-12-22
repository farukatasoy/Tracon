using System.Collections.Concurrent;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A content guard whose verdict a test controls through the text: <see cref="BlockedTerm"/> blocks,
/// <see cref="MaskedTerm"/> becomes <see cref="Mask"/> and <see cref="ExplodingTerm"/> makes the guard throw. It keeps
/// what it was asked to read and from which channel.
/// </summary>
internal sealed class ScriptedContentGuard : IContentGuard
{
    public const string BlockedTerm = "forbidden-phrase";
    public const string MaskedTerm = "4539578763621486";
    public const string Mask = "[card]";
    public const string ExplodingTerm = "explode-the-guard";
    public const string ExplodingMessage = "The guard's backend is unreachable.";

    private readonly ConcurrentQueue<Reading> _readings = new();

    private volatile string? _alsoBlocked;

    private volatile string? _onlyTenant;

    /// <summary>A second blocked term a test turns on after a run already let it through.</summary>
    public string? AlsoBlocked
    {
        get => _alsoBlocked;
        set => _alsoBlocked = value;
    }

    private volatile string? _onlyAgent;

    /// <summary>When set, <see cref="AlsoBlocked"/> applies to this agent only.</summary>
    public string? OnlyAgent
    {
        get => _onlyAgent;
        set => _onlyAgent = value;
    }

    /// <summary>When set, <see cref="AlsoBlocked"/> applies to this tenant only.</summary>
    public string? OnlyTenant
    {
        get => _onlyTenant;
        set => _onlyTenant = value;
    }

    private volatile string? _alsoMasked;

    /// <summary>A second masked term a test chooses.</summary>
    public string? AlsoMasked
    {
        get => _alsoMasked;
        set => _alsoMasked = value;
    }

    /// <summary>Every text the guard was asked to read, in call order.</summary>
    public IReadOnlyList<Reading> Readings => [.. _readings];

    public string Name => "scripted";

    public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
    {
        _readings.Enqueue(new Reading(context.Source, context.Text, context.TenantId, context.AgentName));

        if (context.Text.Contains(ExplodingTerm, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(ExplodingMessage);
        }

        if (context.Text.Contains(BlockedTerm, StringComparison.Ordinal)
            || (AlsoBlocked is { } also
                && context.Text.Contains(also, StringComparison.Ordinal)
                && (OnlyTenant is null || string.Equals(OnlyTenant, context.TenantId, StringComparison.Ordinal))
                && (OnlyAgent is null || string.Equals(OnlyAgent, context.AgentName, StringComparison.Ordinal))))
        {
            return ValueTask.FromResult(ContentGuardResult.Block("blocked-term", "Matched the blocked term."));
        }

        if (AlsoMasked is { } masked && context.Text.Contains(masked, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(ContentGuardResult.Mask(context.Text.Replace(masked, Mask, StringComparison.Ordinal), "chosen"));
        }

        return ValueTask.FromResult(context.Text.Contains(MaskedTerm, StringComparison.Ordinal)
            ? ContentGuardResult.Mask(context.Text.Replace(MaskedTerm, Mask, StringComparison.Ordinal), "card")
            : ContentGuardResult.Allow);
    }

    /// <summary>One call of the guard.</summary>
    internal sealed record Reading(ContentGuardSource Source, string Text, string? TenantId, string? AgentName);
}
