using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A scripted model provider that keeps files: it records what every model call carried, every upload and every delete.
/// </summary>
/// <remarks>
/// A copy belongs to the key that uploaded it, as it does at a real provider: another key deleting it finds nothing.
/// </remarks>
internal sealed class FileKeepingModelProvider : ITenantCredentialModelProvider, IProviderFileGateway, IDisposable
{
    public const string SetupKey = "setup-key";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _keyOfFile = new(StringComparer.Ordinal);
    private readonly List<(string FileId, string Key, byte[] Bytes, string MediaType, string FileName)> _uploads = [];
    private readonly List<(string FileId, string Key)> _deletes = [];
    private readonly List<(string Key, IReadOnlyList<ChatMessage> Messages)> _calls = [];
    private int _files;

    public FileKeepingModelProvider(string name = "files")
    {
        Name = name;
        Script = new FakeModelProvider(name);
    }

    public string Name { get; }

    public IReadOnlyList<ModelDescriptor> Models => Script.Models;

    /// <summary>Gets the script the answers come from.</summary>
    public FakeModelProvider Script { get; }

    /// <summary>Gets or sets what an upload throws instead of keeping the file.</summary>
    public Exception? UploadFault { get; set; }

    /// <summary>Gets or sets what a model call throws, read from the messages it carries; null answers normally.</summary>
    public Func<IReadOnlyList<ChatMessage>, Exception?>? CallFault { get; set; }

    public IReadOnlyList<(string FileId, string Key, byte[] Bytes, string MediaType, string FileName)> Uploads
    {
        get
        {
            lock (_gate)
            {
                return [.. _uploads];
            }
        }
    }

    public IReadOnlyList<(string FileId, string Key)> Deletes
    {
        get
        {
            lock (_gate)
            {
                return [.. _deletes];
            }
        }
    }

    /// <summary>Gets every model call that reached the provider, with the key it was sent with.</summary>
    public IReadOnlyList<(string Key, IReadOnlyList<ChatMessage> Messages)> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    public IChatClient CreateChatClient(ModelBinding binding)
        => new Recording(this, SetupKey, Script.CreateChatClient(binding));

    public IChatClient CreateChatClient(ModelBinding binding, ModelProviderCredential credential)
        => new Recording(this, credential.ApiKey, Script.CreateChatClient(binding, credential));

    public IProviderFileTarget OpenFiles(ModelProviderCredential? credential)
        => new Target(this, credential?.ApiKey ?? SetupKey);

    public void Dispose() => Script.Dispose();

    /// <summary>The file identifiers a call named.</summary>
    public static IReadOnlyList<string> NamedFiles(IReadOnlyList<ChatMessage> messages)
        => [.. messages.SelectMany(static message => message.Contents).OfType<HostedFileContent>().Select(static file => file.FileId)];

    /// <summary>How many contents of a call carried bytes.</summary>
    public static int InlineCount(IReadOnlyList<ChatMessage> messages)
        => messages.SelectMany(static message => message.Contents).OfType<DataContent>().Count();

    private void Record(string key, IReadOnlyList<ChatMessage> messages)
    {
        lock (_gate)
        {
            _calls.Add((key, messages));
        }

        if (CallFault?.Invoke(messages) is { } fault)
        {
            throw fault;
        }
    }

    private sealed class Recording(FileKeepingModelProvider owner, string key, IChatClient inner) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            owner.Record(key, list);
            return base.GetResponseAsync(list, options, cancellationToken);
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            owner.Record(key, list);

            await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken))
            {
                yield return update;
            }
        }
    }

    private sealed class Target(FileKeepingModelProvider owner, string key) : IProviderFileTarget
    {
        public string Endpoint => $"https://{owner.Name}.files.example/v1/";

        public IReadOnlyDictionary<string, long> MediaTypeLimits { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["image/png"] = 10 * 1024 * 1024,
            ["application/pdf"] = 10 * 1024 * 1024,
        };

        public async Task<ProviderFileUpload> UploadAsync(
            Stream content,
            string mediaType,
            string fileName,
            TimeSpan lifetime,
            CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);

            if (owner.UploadFault is { } fault)
            {
                throw fault;
            }

            lock (owner._gate)
            {
                var id = $"file-{owner.Name}-{++owner._files}";
                owner._keyOfFile[id] = key;
                owner._uploads.Add((id, key, buffer.ToArray(), mediaType, fileName));
                return new ProviderFileUpload(id, DateTimeOffset.UtcNow + lifetime);
            }
        }

        public Task<ProviderFileDeletion> DeleteAsync(string fileId, CancellationToken cancellationToken)
        {
            lock (owner._gate)
            {
                owner._deletes.Add((fileId, key));

                if (!owner._keyOfFile.TryGetValue(fileId, out var holder) || !string.Equals(holder, key, StringComparison.Ordinal))
                {
                    return Task.FromResult(ProviderFileDeletion.NotFound);
                }

                owner._keyOfFile.Remove(fileId);
                return Task.FromResult(ProviderFileDeletion.Deleted);
            }
        }
    }
}
