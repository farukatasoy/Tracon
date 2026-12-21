namespace Tracon;

/// <summary>
/// A user message queued for delivery into a running agent run between model calls.
/// </summary>
public sealed record RunInjection
{
    /// <summary>The maximum number of characters allowed in <see cref="Text"/>.</summary>
    public const int MaxTextLength = 32_768;

    /// <summary>The maximum number of pending (undelivered) injections allowed for a single run.</summary>
    public const int MaxPendingPerRun = 16;

    /// <summary>Gets the unique identifier of this injection.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the run this message is addressed to.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the tenant that owns the run and this injection.</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the user message text to append on the next model call.</summary>
    public required string Text { get; init; }

    /// <summary>Gets the user who submitted this injection, or <see langword="null"/> when unknown.</summary>
    public string? UserId { get; init; }

    /// <summary>Gets when this injection was accepted into the queue.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets when a model call claimed this injection, or <see langword="null"/> while pending.</summary>
    public DateTimeOffset? DeliveredAt { get; init; }
}
