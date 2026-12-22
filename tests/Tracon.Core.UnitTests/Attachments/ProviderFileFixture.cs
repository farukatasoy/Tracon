using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Attachments;

/// <summary>A scripted file service: it keeps uploads in memory and records every delete.</summary>
internal sealed class FakeFileGateway : IProviderFileGateway, IModelProvider
{
    private readonly Lock _gate = new();
    private readonly List<(string FileId, byte[] Bytes)> _uploads = [];
    private readonly List<(string FileId, string Endpoint, string? Key)> _deletes = [];
    private int _files;

    public string Name { get; init; } = "files";

    public IReadOnlyList<ModelDescriptor> Models => [];

    public string Endpoint { get; set; } = "https://files.example/v1/";

    /// <summary>Gets or sets what an upload waits for or throws before it keeps the file.</summary>
    public Func<CancellationToken, Task>? Upload { get; set; }

    /// <summary>Gets or sets what deleting a given file does; null deletes it.</summary>
    public Func<string, ProviderFileDeletion>? Delete { get; set; }

    public IReadOnlyList<(string FileId, byte[] Bytes)> Uploads
    {
        get
        {
            lock (_gate)
            {
                return [.. _uploads];
            }
        }
    }

    public IReadOnlyList<(string FileId, string Endpoint, string? Key)> Deletes
    {
        get
        {
            lock (_gate)
            {
                return [.. _deletes];
            }
        }
    }

    public IProviderFileTarget OpenFiles(ModelProviderCredential? credential) => new Target(this, credential?.ApiKey);

    public IChatClient CreateChatClient(ModelBinding binding) => throw new NotSupportedException();

    private sealed class Target(FakeFileGateway owner, string? key) : IProviderFileTarget
    {
        public string Endpoint => owner.Endpoint;

        public IReadOnlyDictionary<string, long> MediaTypeLimits { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["application/pdf"] = 1000,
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

            if (owner.Upload is { } upload)
            {
                await upload(cancellationToken);
            }

            lock (owner._gate)
            {
                var id = $"file-{++owner._files}";
                owner._uploads.Add((id, buffer.ToArray()));
                return new ProviderFileUpload(id, ExpiresAt: null);
            }
        }

        public Task<ProviderFileDeletion> DeleteAsync(string fileId, CancellationToken cancellationToken)
        {
            // Recorded before the script runs: a delete that throws was still sent.
            lock (owner._gate)
            {
                owner._deletes.Add((fileId, Endpoint, key));
            }

            return Task.FromResult(owner.Delete?.Invoke(fileId) ?? ProviderFileDeletion.Deleted);
        }
    }
}

/// <summary>A chat client that keeps every call and throws what the test scripts for it.</summary>
internal sealed class ScriptedFileChatClient : IChatClient
{
    public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

    /// <summary>Gets or sets what a call throws, from the number of the call (1 based).</summary>
    public Func<int, Exception?> Fault { get; set; } = static _ => null;

    /// <summary>Gets or sets whether a stream answers one update before it fails.</summary>
    public bool AnswerBeforeFault { get; set; }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Calls.Add([.. messages]);

        return Fault(Calls.Count) is { } fault
            ? Task.FromException<ChatResponse>(fault)
            : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer")));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls.Add([.. messages]);
        await Task.Yield();
        var fault = Fault(Calls.Count);

        if (fault is not null && !AnswerBeforeFault)
        {
            throw fault;
        }

        yield return new ChatResponseUpdate(ChatRole.Assistant, "answer");

        if (fault is not null)
        {
            throw fault;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>One tenant's attachment and a resolver over it.</summary>
internal sealed class ProviderFileFixture
{
    public const string Tenant = "tenant-a";

    private ProviderFileFixture(ManualClock clock)
    {
        Clock = clock;
        Attachments = new InMemoryAttachmentStore();
        Files = new InMemoryProviderFileStore(Attachments, clock);
    }

    public ManualClock Clock { get; }

    public InMemoryAttachmentStore Attachments { get; }

    public InMemoryProviderFileStore Files { get; }

    public FakeFileGateway Gateway { get; } = new();

    public Guid AttachmentId { get; private set; }

    public static async Task<ProviderFileFixture> CreateAsync(int size = 200, string mediaType = "application/pdf")
    {
        var fixture = new ProviderFileFixture(new ManualClock());
        fixture.AttachmentId = await fixture.AddAsync(size, mediaType);
        return fixture;
    }

    public async Task<Guid> AddAsync(int size = 200, string mediaType = "application/pdf")
        => (await Attachments.SaveAsync(new AttachmentContent
        {
            TenantId = Tenant,
            FileName = "report.pdf",
            MediaType = mediaType,
            Data = Enumerable.Range(0, size).Select(static i => (byte)(i % 251)).ToArray(),
        })).Id;

    public ProviderFileResolver Resolver(ModelProviderCredential? credential = null, long minimumBytes = 64, IProviderFileStore? files = null)
        => new(files ?? Files, Attachments, Gateway, Gateway.Name, credential, minimumBytes);

    public ChatMessage Message(ChatRole? role = null, Guid? attachmentId = null)
        => new(role ?? ChatRole.User,
        [
            new TextContent("read this"),
            new UriContent(AttachmentUriReference.Create("/tracon", attachmentId ?? AttachmentId), "application/pdf"),
        ]);

    public async Task<IReadOnlyList<ChatMessage>> SendAsync(
        ProviderFileResolver? resolver,
        ChatMessage? message = null,
        CancellationToken cancellationToken = default)
    {
        using var inner = new ScriptedFileChatClient();
        using var client = new AttachmentResolvingChatClient(inner, Attachments, new FixedTenantContext(Tenant), resolver);

        await client.GetResponseAsync([message ?? Message()], cancellationToken: cancellationToken);

        return inner.Calls.ShouldHaveSingleItem();
    }

    public ProviderFileKey Key(string? fileEndpoint = null)
        => new()
        {
            TenantId = Tenant,
            AttachmentId = AttachmentId,
            Provider = Gateway.Name,
            CredentialScope = ProviderCredentialScope.Setup,
            Endpoint = fileEndpoint ?? Gateway.Endpoint,
        };
}
