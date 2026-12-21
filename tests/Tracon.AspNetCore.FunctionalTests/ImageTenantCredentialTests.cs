using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A tenant with its own binding for an image provider generates on its own key: the three provider packages build the
/// image generator of the tenant's credential, and no path falls back to the host's key.
/// </summary>
/// <remarks>
/// <para>
/// The real provider registrations run against a local server that keeps the credential of every image call, so each
/// assertion is about what left the process: the endpoint, the <c>generate_image</c> tool and
/// <see cref="IImageGenerationService"/> share one gate, and each is driven.
/// </para>
/// <para>
/// The refusal stays for a generator Tracon did not build (the consumer's own, under the provider's name or not): it
/// cannot use the tenant's key, and calling it would bill the host.
/// </para>
/// </remarks>
#pragma warning disable MEAI001
public sealed class ImageTenantCredentialTests
{
    private const string SetupKey = "setup-image-key-5c1e9b07a3f2";
    private const string TenantAKey = "tenant-a-image-key-7f3a9c1e44b0";
    private const string TenantBKey = "tenant-b-image-key-2b8d4e6f91c5";
    private const string DefaultTenantKey = "default-tenant-image-key-84d1f0a6";
    private const string TenantAKeyName = "Tracon:ProviderKeys:tenant-a:Images";
    private const string TenantBKeyName = "Tracon:ProviderKeys:tenant-b:Images";
    private const string DefaultKeyName = "Tracon:ProviderKeys:Images";
    private static readonly Uri GenerateUri = new("/tracon/api/images/generate", UriKind.Relative);

    public static TheoryData<string> Providers => ["openai", "azure-openai", "google"];

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_bound_tenant_generates_through_the_endpoint_on_its_own_key(string provider)
    {
        await using var server = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync(provider, server.BaseAddress);
        await BindAsync(host, "tenant-a", provider, TenantAKeyName);

        using var response = await GenerateAsync(host, "tenant-a", "a lighthouse");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var call = server.Calls.ShouldHaveSingleItem();
        call.Credential.ShouldContain(TenantAKey);
        call.Credential.ShouldNotContain(SetupKey);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task The_image_tool_and_the_image_service_generate_on_the_tenant_key(string provider)
    {
        await using var server = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync(provider, server.BaseAddress, configureTracon: AddImageAgent);
        await BindAsync(host, "tenant-a", provider, TenantAKeyName);
        await BindAsync(host, "default", provider, DefaultKeyName);

        using var run = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents/image-agent/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "generate an image" }),
        };
        run.Headers.Add("X-Tracon-Tenant", "tenant-a");

        using var response = await host.Client.SendAsync(run, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));

        var toolCall = server.Calls.ShouldHaveSingleItem();
        toolCall.Credential.ShouldContain(TenantAKey);

        // Outside a run and outside a request, the service speaks for the default tenant.
        var service = host.Services.GetRequiredService<IImageGenerationService>();
        var result = await service.GenerateAsync(new TraconImageRequest { Prompt = "a harbour" }, TestContext.Current.CancellationToken);

        result.Images.ShouldHaveSingleItem();
        server.Calls.Count.ShouldBe(2);
        server.Calls[1].Credential.ShouldContain(DefaultTenantKey);
        server.Calls.ShouldAllBe(call => !call.Credential.Contains(SetupKey, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Two_bound_tenants_each_send_only_their_own_key(string provider)
    {
        await using var server = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync(provider, server.BaseAddress);
        await BindAsync(host, "tenant-a", provider, TenantAKeyName);
        await BindAsync(host, "tenant-b", provider, TenantBKeyName);

        // One after the other first: a cache that kept one tenant's client under the provider alone would hand it on.
        foreach (var (tenant, index) in new[] { ("tenant-a", 0), ("tenant-b", 1), ("tenant-a", 2) })
        {
            using var response = await GenerateAsync(host, tenant, $"sequential for {tenant} {index}");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        // Then at once, with both tenants' first calls of the new round in flight together.
        var statuses = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            var tenant = index % 2 == 0 ? "tenant-a" : "tenant-b";
            using var response = await GenerateAsync(host, tenant, $"concurrent for {tenant} {index}");

            return response.StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.OK);
        var calls = server.Calls;
        calls.Count.ShouldBe(15);

        foreach (var call in calls)
        {
            var forA = call.Body.Contains("for tenant-a", StringComparison.Ordinal);
            call.Credential.ShouldContain(forA ? TenantAKey : TenantBKey, customMessage: call.Body);
            call.Credential.ShouldNotContain(forA ? TenantBKey : TenantAKey);
            call.Credential.ShouldNotContain(SetupKey);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_provider_that_quotes_the_tenant_key_back_leaves_it_in_no_output(string provider)
    {
        using var database = new TempSqliteDatabase("image-tenant-key-quote");
        using var probe = new LeakProbe();
        var structured = new StructuredLogProbe();

        await using var wire = await CanaryWireServer.StartAsync();
        wire.Mode = CanaryWireServer.Behavior.RefuseAndQuote;

        await using var host = await StartAsync(
            provider,
            wire.BaseAddress,
            configureTracon: builder =>
            {
                builder.UseSqlite(database.ConnectionString);
                AddImageAgent(builder);
            },
            configureServices: services =>
            {
                services.AddLogging(logging => logging.AddProvider(structured));
                services.Configure<TraconOptions>(static options =>
                {
                    options.Observability.RecordSensitiveData = true;
                    options.Observability.RecordProviderErrorText = true;
                    options.Observability.SuccessSampleRatio = 1;
                });
            });
        await BindAsync(host, "tenant-a", provider, TenantAKeyName);

        var drive = new CanaryDrive(host, "tenant-a");
        var status = await drive.SendAsync(HttpMethod.Post, "/tracon/api/images/generate", new { prompt = "a cat" });
        status.ShouldBe(HttpStatusCode.BadGateway, drive.Seen);

        await drive.SendAsync(HttpMethod.Post, "/tracon/api/agents/image-agent/run", new AgentRunRequest { Message = "generate an image" });

        var runs = host.Services.GetRequiredService<IRunStore>();
        var run = (await runs.QueryRunsAsync(new RunQuery { AgentName = "image-agent", TenantId = "tenant-a" }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var invocation = (await runs.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken))
                .ShouldHaveSingleItem();
            invocation.Succeeded.ShouldBeFalse();
            drive.Keep(invocation.Error ?? string.Empty);

            await foreach (var runEvent in runs.ReadEventsAsync(run.Id, cancellationToken: TestContext.Current.CancellationToken))
            {
                drive.Keep(runEvent.ToString());
            }
        }

        wire.Credentials.ShouldContain(
            credential => credential.Contains(TenantAKey, StringComparison.Ordinal),
            "the provider was never sent the tenant key, so an empty search proves nothing");
        wire.Credentials.ShouldAllBe(credential => !credential.Contains(SetupKey, StringComparison.Ordinal));

        var outputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["responses and records"] = drive.Seen,
            ["log lines"] = host.Logs.AllText,
            ["log records (state, scopes, exception parts)"] = structured.Text,
            ["span names, tags, baggage and events"] = probe.Spans,
            ["metric tags"] = probe.Measurements,
        };

        // The Google SDK puts the provider's body into its exception, so the replacement itself is on the page. The
        // OpenAI client names the status only.
        if (string.Equals(provider, "google", StringComparison.Ordinal))
        {
            string.Join('\n', outputs.Values).ShouldContain("[redacted]", Case.Sensitive, "the quoted key was never replaced");
        }

        const string Stem = "tenant-a-image-key";
        var hits = SecretHits.Find(outputs, [new($"{provider} tenant key", Stem)]);

        foreach (var encoding in SecretHits.FindInBytes(database.ReadAllBytes(), Stem))
        {
            hits.Add($"the tenant key is in the database as {encoding}");
        }

        hits.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_binding_endpoint_override_takes_the_image_call_to_the_tenant_address(string provider)
    {
        await using var setup = await RecordingImageServer.StartAsync();
        await using var own = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync(provider, setup.BaseAddress);
        await BindAsync(host, "tenant-a", provider, TenantAKeyName, own.BaseAddress);

        using var response = await GenerateAsync(host, "tenant-a", "a lighthouse");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        own.Calls.ShouldHaveSingleItem().Credential.ShouldContain(TenantAKey);
        setup.Calls.ShouldBeEmpty("the tenant's key was sent to an address the tenant did not choose");
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_binding_endpoint_on_a_private_address_is_blocked_by_the_egress_guard(string provider)
    {
        await using var setup = await RecordingImageServer.StartAsync();
        await using var own = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync(
            provider,
            setup.BaseAddress,
            configureServices: static services => services.Configure<TraconEgressOptions>(
                static options => options.AllowPrivateNetworkTargets = false));
        await BindAsync(host, "tenant-a", provider, TenantAKeyName, own.BaseAddress);

        using var response = await GenerateAsync(host, "tenant-a", "a lighthouse");

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway, await response.Content.ReadAsStringAsync());
        own.Calls.ShouldBeEmpty("a tenant-supplied private address was reached");
        setup.Calls.ShouldBeEmpty("a blocked override must not fall back to the setup address");
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task A_binding_whose_key_has_no_value_is_refused_and_no_key_is_sent(string provider)
    {
        await using var server = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync(provider, server.BaseAddress);
        await BindAsync(host, "tenant-a", provider, "Tracon:ProviderKeys:tenant-a:Missing");

        using var response = await GenerateAsync(host, "tenant-a", "a lighthouse");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).ShouldContain("Tracon:ProviderKeys:tenant-a:Missing");
        server.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_egress_policy_is_asked_before_the_binding()
    {
        await using var server = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync("openai", server.BaseAddress);

        // A missing key value too: a binding read first would answer with the key message instead.
        await BindAsync(host, "tenant-a", "openai", "Tracon:ProviderKeys:tenant-a:Missing");
        await host.Services.GetRequiredService<ITenantEgressPolicyStore>()
            .UpsertAsync("tenant-a", ["anthropic"], TestContext.Current.CancellationToken);

        using var response = await GenerateAsync(host, "tenant-a", "a lighthouse");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).ShouldContain("not allowed to call image provider 'openai'");
        server.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_consumer_generator_under_a_provider_name_keeps_refusing_a_bound_tenant(bool registeredAfter)
    {
        // The consumer's generator wins the provider name, before the package registers (TryAdd) or after. Tracon did not
        // build it, so it cannot use the tenant's key: the bound tenant is refused, and the package's own generator for the
        // tenant's key must not stand in for the consumer's.
        var consumer = new CountingImageGenerator();
        await using var server = await RecordingImageServer.StartAsync();
        await using var host = await StartAsync(
            "openai",
            server.BaseAddress,
            configureServices: registeredAfter ? null : services => services.AddKeyedSingleton<IImageGenerator>("openai", consumer),
            configureTracon: registeredAfter
                ? builder => builder.Services.AddKeyedSingleton<IImageGenerator>("openai", consumer)
                : null);
        await BindAsync(host, "tenant-a", "openai", TenantAKeyName);

        using var bound = await GenerateAsync(host, "tenant-a", "a lighthouse");

        bound.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await bound.Content.ReadAsStringAsync());
        consumer.Calls.ShouldBe(0);
        server.Calls.ShouldBeEmpty();

        using var unbound = await GenerateAsync(host, "tenant-b", "a lighthouse");

        unbound.StatusCode.ShouldBe(HttpStatusCode.OK, await unbound.Content.ReadAsStringAsync());
        consumer.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_call_cancelled_while_the_binding_is_read_sends_nothing()
    {
        await using var server = await RecordingImageServer.StartAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var store = new CancellingBindingStore(
            new TenantProviderBinding
            {
                TenantId = "default",
                ProviderName = "openai",
                ApiKeyConfigurationName = DefaultKeyName,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            cancellation);
        await using var host = await StartAsync(
            "openai",
            server.BaseAddress,
            configureServices: services => services.AddSingleton<ITenantProviderBindingStore>(store));

        var service = host.Services.GetRequiredService<IImageGenerationService>();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await service.GenerateAsync(new TraconImageRequest { Prompt = "a lighthouse" }, cancellation.Token));
        store.Reads.ShouldBe(1);
        server.Calls.ShouldBeEmpty();
    }

    private static void AddImageAgent(ITraconBuilder builder)
        => builder
            .AddModelProvider(new FakeModelProvider("image-model")
                .CallsTool("generate_image", new { prompt = "a teal lighthouse" })
                .EchoesLastToolResult())
            .AddAgent(new AgentDefinition
            {
                Name = "image-agent",
                Instructions = "Generate the requested image.",
                Model = new ModelBinding { Provider = "image-model", Model = "image-1" },
                ToolNames = ["generate_image"],
            });

    private static Task<HttpResponseMessage> GenerateAsync(TraconTestHost host, string tenant, string prompt)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, GenerateUri) { Content = JsonContent.Create(new { prompt }) };
        request.Headers.Add("X-Tracon-Tenant", tenant);

        return host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static Task BindAsync(TraconTestHost host, string tenant, string provider, string keyName, Uri? endpoint = null)
        => host.Services.GetRequiredService<ITenantProviderBindingStore>().UpsertAsync(
            new TenantProviderBinding
            {
                TenantId = tenant,
                ProviderName = provider,
                ApiKeyConfigurationName = keyName,
                Endpoint = endpoint?.ToString(),
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            TestContext.Current.CancellationToken).AsTask();

    private static Task<TraconTestHost> StartAsync(
        string provider,
        Uri endpoint,
        Action<ITraconBuilder>? configureTracon = null,
        Action<IServiceCollection>? configureServices = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                switch (provider)
                {
                    case "openai":
                        builder.UseOpenAI(SetupKey, options => options.Endpoint = endpoint)
                            .UseOpenAIImages(static images => images.Model = "gpt-image-1");
                        break;
                    case "azure-openai":
                        builder.UseAzureOpenAI(endpoint, SetupKey)
                            .UseAzureOpenAIImages(static images => images.Model = "image-deployment");
                        break;
                    default:
                        builder.UseGoogle(SetupKey, options => options.Endpoint = endpoint)
                            .UseGoogleImages(static images => images.Model = "gemini-test-image");
                        break;
                }

                builder
                    .ConfigureImages(static images => images.Enabled = true)
                    .UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    });
                configureTracon?.Invoke(builder);
            },
            configureServices: services =>
            {
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                [
                    new(TenantAKeyName, TenantAKey),
                    new(TenantBKeyName, TenantBKey),
                    new(DefaultKeyName, DefaultTenantKey),
                ]).Build());
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);
                configureServices?.Invoke(services);
            });

    private sealed class CountingImageGenerator : IImageGenerator
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ImageGenerationResponse> GenerateAsync(
            ImageGenerationRequest request,
            ImageGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

            return Task.FromResult(new ImageGenerationResponse([new DataContent(png, "image/png")]));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A binding store that cancels the caller while its binding is being read, and answers anyway.</summary>
    private sealed class CancellingBindingStore(TenantProviderBinding binding, CancellationTokenSource cancellation)
        : ITenantProviderBindingStore
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public async ValueTask<TenantProviderBinding?> GetAsync(string tenantId, string providerName, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            await cancellation.CancelAsync();

            return binding;
        }

        public ValueTask<IReadOnlyList<TenantProviderBinding>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<TenantProviderBinding>>([binding]);

        public ValueTask UpsertAsync(TenantProviderBinding binding, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> DeleteAsync(string tenantId, string providerName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
#pragma warning restore MEAI001
