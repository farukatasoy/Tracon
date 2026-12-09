using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>A model provider whose every call fails with a provider SDK's own exception, as an outage does.</summary>
internal sealed class OutageModelProvider(string name) : IModelProvider
{
    /// <summary>The text the SDK's exception carries; it names an internal address and must never reach a client.</summary>
    public const string OutageText = "connect to 10.0.0.7:443 refused";

    public string Name { get; } = name;

    public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = "voice-1" }];

    public IChatClient CreateChatClient(ModelBinding binding) => new OutageChatClient();

    private sealed class OutageChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new ProviderSdkOutageException(OutageText);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            if (cancellationToken.IsCancellationRequested)
            {
                yield break;
            }

            throw new ProviderSdkOutageException(OutageText);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // Nothing to release.
        }
    }

    /// <summary>A provider SDK exception: it derives directly from <see cref="Exception"/>, like a real provider's does.</summary>
    private sealed class ProviderSdkOutageException(string message) : Exception(message);
}
