namespace Tracon;

/// <summary>A tenant that <see cref="ITenantDirectory"/> lists for the platform operators of the installation.</summary>
public sealed record TenantDirectoryEntry
{
    /// <summary>The tenant identifier, the same value the tenant context returns for the tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>The name shown in the user interface, or <see langword="null"/> when none is known.</summary>
    public string? DisplayName { get; init; }
}
