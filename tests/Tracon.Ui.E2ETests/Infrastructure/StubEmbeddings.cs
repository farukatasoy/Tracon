using Microsoft.Extensions.AI;

namespace Tracon.Ui.E2ETests.Infrastructure;

/// <summary>An embedding generator of three dimensions that gives every text the same vector.</summary>
/// <remarks>
/// The console tests prove what the screen sends and shows, not how well a model ranks, so one vector is enough; a test
/// reads which chunk came back, never its distance.
/// </remarks>
internal sealed class StubEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 3;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
            values.Select(static _ => new Embedding<float>(new float[] { 0.1f, 0.2f, 0.3f }))));

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
