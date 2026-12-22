namespace Tracon.Core.UnitTests.Fakes;

/// <summary>A media guard whose decision is set by the test; it records every context it saw.</summary>
internal sealed class StubMediaGuard(
    Func<MediaGuardContext, ContentGuardResult>? decide = null,
    string name = "stub-media") : IMediaContentGuard
{
    /// <summary>The contexts the guard saw, in call order.</summary>
    public List<MediaGuardContext> Seen { get; } = [];

    /// <inheritdoc />
    public string Name => name;

    /// <inheritdoc />
    public ValueTask<ContentGuardResult> InspectAsync(
        MediaGuardContext context,
        CancellationToken cancellationToken = default)
    {
        Seen.Add(context);

        return ValueTask.FromResult(decide?.Invoke(context) ?? ContentGuardResult.Allow);
    }

    /// <summary>A guard that blocks every content of the given media type.</summary>
    public static StubMediaGuard Blocking(string mediaType = "image/png")
        => new(context => string.Equals(context.MediaType, mediaType, StringComparison.OrdinalIgnoreCase)
            ? ContentGuardResult.Block("blocked-media", "Test rule matched.")
            : ContentGuardResult.Allow);
}
