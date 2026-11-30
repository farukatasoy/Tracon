using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// An application's own tenant scope, in one of the two shapes a host gives it, that counts what Tracon asks of it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="HostTenantShape.RequestBound"/> is the mixed host: the request's tenant is kept on the request
/// (<c>HttpContext.Items</c>), and only <see cref="Begin"/> writes an <c>AsyncLocal</c> override. Work that outlives its
/// request reads no tenant unless Tracon opens the scope for it. <see cref="HostTenantShape.AsyncLocal"/> is the shape of a
/// framework that keeps the current tenant in an <c>AsyncLocal</c> its middleware opens: the value flows into everything the
/// request starts.
/// </para>
/// </remarks>
/// <param name="shape">Where the request's tenant is kept.</param>
/// <param name="tenantHeader">The request header the middleware reads the tenant from.</param>
internal sealed class HostTenantProbe(HostTenantShape shape, string tenantHeader) : IHostTenantScope
{
    private const string ItemKey = "host-tenant";

    private static readonly AsyncLocal<string?> Override = new();

    private readonly HttpContextAccessor _accessor = new();
    private int _begins;
    private int _disposes;

    /// <summary>Gets the tenant the application's own code reads now.</summary>
    public string? Current
        => Override.Value ?? (shape == HostTenantShape.RequestBound ? _accessor.HttpContext?.Items[ItemKey] as string : null);

    /// <summary>Gets or sets whether <see cref="Begin"/> throws.</summary>
    public bool ThrowOnBegin { get; set; }

    /// <summary>Gets or sets whether disposing a scope <see cref="Begin"/> opened throws.</summary>
    public bool ThrowOnDispose { get; set; }

    /// <summary>Gets how many times Tracon opened the scope.</summary>
    public int Begins => Volatile.Read(ref _begins);

    /// <summary>Gets how many scopes Tracon closed.</summary>
    public int Disposes => Volatile.Read(ref _disposes);

    private void CountDispose() => Interlocked.Increment(ref _disposes);

    /// <inheritdoc />
    public IDisposable? Begin(string tenantId)
    {
        if (ThrowOnBegin)
        {
            throw new InvalidOperationException("private-host-detail: the tenant is unknown to the host");
        }

        Interlocked.Increment(ref _begins);

        return Open(tenantId, counted: true);
    }

    /// <summary>Adds the host's own request middleware, the way the host's framework opens its tenant.</summary>
    /// <param name="app">The application.</param>
    public void Watch(WebApplication app)
        => app.Use(async (context, next) =>
        {
            if (context.Request.Headers[tenantHeader].ToString() is not { Length: > 0 } tenant)
            {
                await next(context);

                return;
            }

            if (shape == HostTenantShape.RequestBound)
            {
                context.Items[ItemKey] = tenant.ToLowerInvariant();
                await next(context);

                return;
            }

            using (Open(tenant.ToLowerInvariant(), counted: false))
            {
                await next(context);
            }
        });

    private Restore Open(string tenantId, bool counted)
    {
        var previous = Override.Value;
        Override.Value = tenantId;

        return new Restore(this, previous, counted);
    }

    private sealed class Restore(HostTenantProbe owner, string? previous, bool counted) : IDisposable
    {
        public void Dispose()
        {
            Override.Value = previous;

            if (!counted)
            {
                return;
            }

            owner.CountDispose();

            if (owner.ThrowOnDispose)
            {
                throw new InvalidOperationException("private-host-detail: the scope could not be closed");
            }
        }
    }
}

/// <summary>Where a host keeps the tenant of a request.</summary>
internal enum HostTenantShape
{
    /// <summary>On the request; only an explicit scope reaches work that outlives it.</summary>
    RequestBound,

    /// <summary>In an <c>AsyncLocal</c> the request middleware opens.</summary>
    AsyncLocal,
}

/// <summary>
/// A model provider that holds every call at a gate, and, once the test opens it, records the tenant the application's own
/// code reads in the flow the call runs in: the flow the agent's tools run in.
/// </summary>
/// <param name="probe">The application's scope the read goes through.</param>
internal sealed class HostTenantReadingModelProvider(HostTenantProbe probe) : IModelProvider
{
    public const string ProviderName = "host-tenant-model";
    public const string ModelName = "host-tenant-1";

    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<ExecutionContext> _flows = new();
    private readonly HttpContextAccessor _accessor = new();
    private int _calls;

    public string Name => ProviderName;

    public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = ModelName }];

    /// <summary>Gets how many calls reached the model.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Gets what each call read, by the last user message of the call.</summary>
    public ConcurrentDictionary<string, string?> Reads { get; } = new(StringComparer.Ordinal);

    /// <summary>Lets every held call go on.</summary>
    public void Open() => _gate.TrySetResult();

    /// <summary>Waits until the request each held call started from is gone from the call's own flow.</summary>
    /// <returns>A task that completes when no held call can see its request any more.</returns>
    public Task RequestsGoneAsync()
        => WaitUntil.TrueAsync(
            () => Task.FromResult(_flows.All(flow =>
            {
                var gone = false;
                ExecutionContext.Run(flow.CreateCopy(), _ => gone = _accessor.HttpContext is null, state: null);

                return gone;
            })),
            "the requests of the held calls to end");

    public IChatClient CreateChatClient(ModelBinding binding) => new Client(this);

    private int CountCall() => Interlocked.Increment(ref _calls);

    private sealed class Client(HostTenantReadingModelProvider owner) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => new(new ChatMessage(ChatRole.Assistant, await AnswerAsync(messages, cancellationToken).ConfigureAwait(false)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, await AnswerAsync(messages, cancellationToken).ConfigureAwait(false));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // Nothing to release.
        }

        private async Task<string> AnswerAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken)
        {
            var text = messages.Last(static message => message.Role == ChatRole.User).Text;

            if (ExecutionContext.Capture() is { } flow)
            {
                owner._flows.Enqueue(flow);
            }

            owner.CountCall();
            await owner._gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

            owner.Reads[text] = owner.Current();

            return "read: " + text;
        }
    }

    private string? Current() => probe.Current;
}
