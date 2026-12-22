namespace Tracon;

/// <summary>The context of an <see cref="IMediaContentGuard"/> call.</summary>
/// <remarks>
/// The context carries <strong>one piece of binary content</strong>. The same fields as <see cref="ContentGuardContext"/>
/// say where it came from.
/// </remarks>
public sealed record MediaGuardContext
{
    /// <summary>The direction of the check.</summary>
    public required ContentGuardDirection Direction { get; init; }

    /// <summary>The bytes to check.</summary>
    public required ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>
    /// The media type the content declares, such as <c>image/png</c>. It is the sender's claim, not a measurement: a guard
    /// that depends on the format reads the bytes too.
    /// </summary>
    public required string MediaType { get; init; }

    /// <summary>
    /// The run identifier. <see langword="null"/> if called outside a run's scope.
    /// </summary>
    public Guid? RunId { get; init; }

    /// <summary>The run's tenant. <see langword="null"/> if unknown.</summary>
    public string? TenantId { get; init; }

    /// <summary>The name of the agent executing the run. <see langword="null"/> if unknown.</summary>
    public string? AgentName { get; init; }

    /// <summary>The identifier of the model being called. <see langword="null"/> if unknown.</summary>
    public string? ModelId { get; init; }

    /// <summary>The source of the content, classified the same way as for text.</summary>
    public ContentGuardSource Source { get; init; }

    /// <summary>
    /// The name of the tool whose result carries the content. <see langword="null"/> when <see cref="Source"/> is not
    /// <see cref="ContentGuardSource.ToolResult"/> or the name could not be resolved.
    /// </summary>
    public string? ToolName { get; init; }
}
