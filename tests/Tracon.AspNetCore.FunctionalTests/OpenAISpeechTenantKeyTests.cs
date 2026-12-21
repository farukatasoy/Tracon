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
/// A tenant with its own <c>openai</c> binding speaks and transcribes on its own key through <c>UseOpenAISpeech</c>,
/// on every speech path, and the host's key is never sent for it.
/// </summary>
/// <remarks>
/// The server keeps the <c>Authorization</c> header of every request, so each assertion is about what left the process.
/// A speech binding with an endpoint override stays refused: a speech engine calls its configured address.
/// </remarks>
#pragma warning disable MEAI001
public sealed class OpenAISpeechTenantKeyTests
{
    private const string SetupKey = "setup-speech-key-3f8a1c6e9b42";
    private const string TenantAKey = "tenant-a-speech-key-6d2e8f0a17c4";
    private const string TenantBKey = "tenant-b-speech-key-91b7c3e5a208";
    private const string TenantAKeyName = "Tracon:ProviderKeys:tenant-a:Speech";
    private const string TenantBKeyName = "Tracon:ProviderKeys:tenant-b:Speech";
    private static readonly Uri SpeakUri = new("/tracon/api/voice/speak", UriKind.Relative);

    [Fact]
    public async Task A_bound_tenant_speaks_streams_and_transcribes_on_its_own_key()
    {
        await using var server = await ScriptedOpenAIAudioServer.StartAsync();
        await using var host = await StartAsync(server.BaseAddress);
        await BindAsync(host, "tenant-a", TenantAKeyName);

        using (var response = await SpeakAsync(host, "tenant-a", "hello over http"))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        var resolver = host.Services.GetRequiredService<ISpeechProviderResolver>();

        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var synthesizer = await resolver.GetSynthesizerAsync("openai", TestContext.Current.CancellationToken);
            var streamed = new List<byte>();

            await foreach (var chunk in synthesizer.SynthesizeStreamingAsync(
                               new SpeechRequest { Text = "hello streamed" },
                               TestContext.Current.CancellationToken))
            {
                streamed.AddRange(chunk.ToArray());
            }

            streamed.ShouldBe(ScriptedOpenAIAudioServer.Mp3);

            var transcriber = await resolver.GetTranscriberAsync("openai", TestContext.Current.CancellationToken);
            var transcript = await transcriber.TranscribeAsync(
                new MemoryStream(ScriptedOpenAIAudioServer.Mp3),
                "audio/mpeg",
                options: null,
                TestContext.Current.CancellationToken);

            transcript.Text.ShouldBe(server.TranscriptText);
        }

        server.Credentials.Count.ShouldBe(3);
        server.Credentials.ShouldAllBe(call => call.Authorization == $"Bearer {TenantAKey}");

        // The tenant without a binding still speaks on the setup key, from the same process.
        using (var response = await SpeakAsync(host, "tenant-b", "hello unbound"))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        server.Credentials[^1].Authorization.ShouldBe($"Bearer {SetupKey}");
    }

    [Fact]
    public async Task The_voice_tools_speak_and_transcribe_on_the_tenant_key()
    {
        await using var server = await ScriptedOpenAIAudioServer.StartAsync();
        await using var host = await StartAsync(server.BaseAddress);
        await BindAsync(host, "tenant-a", TenantAKeyName);

        var recording = await host.Services.GetRequiredService<IAttachmentStore>().SaveAsync(
            new AttachmentContent
            {
                TenantId = "tenant-a",
                FileName = "question.mp3",
                MediaType = "audio/mpeg",
                Data = ScriptedOpenAIAudioServer.Mp3,
            },
            TestContext.Current.CancellationToken);

        var spoken = await InvokeAsync(host, "speak", "text", "hello from a tool", "tenant-a");
        var transcribed = await InvokeAsync(host, "transcribe", "attachmentId", recording.Id.ToString(), "tenant-a");

        spoken.ShouldBeOfType<string>().ShouldStartWith("Audio produced.");
        transcribed.ShouldBeOfType<string>().ShouldContain(server.TranscriptText);
        server.Credentials.Count.ShouldBe(2);
        server.Credentials.ShouldAllBe(call => call.Authorization == $"Bearer {TenantAKey}");
    }

    [Fact]
    public async Task Two_tenants_speaking_at_once_each_send_their_own_key()
    {
        await using var server = await ScriptedOpenAIAudioServer.StartAsync();
        await using var host = await StartAsync(server.BaseAddress);
        await BindAsync(host, "tenant-a", TenantAKeyName);
        await BindAsync(host, "tenant-b", TenantBKeyName);

        foreach (var (tenant, index) in new[] { ("tenant-a", 0), ("tenant-b", 1), ("tenant-a", 2) })
        {
            using var response = await SpeakAsync(host, tenant, $"sequential for {tenant} {index}");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        var statuses = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            var tenant = index % 2 == 0 ? "tenant-a" : "tenant-b";
            using var response = await SpeakAsync(host, tenant, $"concurrent for {tenant} {index}");

            return response.StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.OK);
        server.Credentials.Count.ShouldBe(15);

        foreach (var (authorization, input) in server.Credentials)
        {
            var expected = input.Contains("for tenant-a", StringComparison.Ordinal) ? TenantAKey : TenantBKey;
            authorization.ShouldBe($"Bearer {expected}", input);
        }
    }

    [Fact]
    public async Task A_rotated_tenant_key_is_sent_from_the_next_call()
    {
        await using var server = await ScriptedOpenAIAudioServer.StartAsync();
        await using var host = await StartAsync(server.BaseAddress);
        await BindAsync(host, "tenant-a", TenantAKeyName);

        using (var first = await SpeakAsync(host, "tenant-a", "before"))
        {
            first.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        const string Rotated = "tenant-a-speech-key-rotated-4ac07e";
        host.Services.GetRequiredService<IConfiguration>()[TenantAKeyName] = Rotated;

        using (var second = await SpeakAsync(host, "tenant-a", "after"))
        {
            second.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        server.Credentials.Select(static call => call.Authorization)
            .ShouldBe([$"Bearer {TenantAKey}", $"Bearer {Rotated}"]);
    }

    [Fact]
    public async Task The_voices_are_listed_for_a_bound_tenant_without_calling_the_service()
    {
        await using var server = await ScriptedOpenAIAudioServer.StartAsync();
        await using var host = await StartAsync(server.BaseAddress);
        await BindAsync(host, "tenant-a", TenantAKeyName);

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/voice/voices?provider=openai", UriKind.Relative));
        request.Headers.Add("X-Tracon-Tenant", "tenant-a");
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await TraconTestHost.ReadJsonAsync(response))[0].GetProperty("voiceId").GetString().ShouldBe("nova");
        server.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task A_binding_with_an_endpoint_override_is_refused_and_nothing_is_sent()
    {
        await using var server = await ScriptedOpenAIAudioServer.StartAsync();
        await using var own = await ScriptedOpenAIAudioServer.StartAsync();
        await using var host = await StartAsync(server.BaseAddress);
        await BindAsync(host, "tenant-a", TenantAKeyName, own.BaseAddress);

        using var response = await SpeakAsync(host, "tenant-a", "hello");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).ShouldContain("endpoint override");
        server.Requests.ShouldBe(0);
        own.Requests.ShouldBe(0);
    }

    [Fact]
    public async Task A_provider_that_quotes_the_tenant_key_back_leaves_it_in_no_output()
    {
        using var database = new TempSqliteDatabase("speech-tenant-key-quote");
        using var probe = new LeakProbe();
        var structured = new StructuredLogProbe();
        var transcribeArguments = new Dictionary<string, object?>(StringComparer.Ordinal);

        await using var wire = await CanaryWireServer.StartAsync();
        wire.Mode = CanaryWireServer.Behavior.RefuseAndQuote;

        await using var host = await StartAsync(
            wire.BaseAddress,
            configureTracon: builder =>
            {
                builder.UseSqlite(database.ConnectionString);
                AddToolAgent(builder, "speak", new Dictionary<string, object?>(StringComparer.Ordinal) { ["text"] = "hello from a run" });
                AddToolAgent(builder, "transcribe", transcribeArguments);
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
        await BindAsync(host, "tenant-a", TenantAKeyName);
        var recording = await host.Services.GetRequiredService<IAttachmentStore>().SaveAsync(
            new AttachmentContent
            {
                TenantId = "tenant-a",
                FileName = "question.mp3",
                MediaType = "audio/mpeg",
                Data = ScriptedOpenAIAudioServer.Mp3,
            },
            TestContext.Current.CancellationToken);
        transcribeArguments["attachmentId"] = recording.Id.ToString();

        // The endpoint.
        var drive = new CanaryDrive(host, "tenant-a");
        var status = await drive.SendAsync(HttpMethod.Post, "/tracon/api/voice/speak", new { text = "hello", provider = "openai" });
        status.ShouldBe(HttpStatusCode.BadGateway, drive.Seen);

        // The host's own code: the whole exception, inner exceptions included.
        using (AmbientTenantScope.Begin("tenant-a"))
        {
            var resolver = host.Services.GetRequiredService<ISpeechProviderResolver>();
            var synthesizer = await resolver.GetSynthesizerAsync("openai", TestContext.Current.CancellationToken);
            var transcriber = await resolver.GetTranscriberAsync("openai", TestContext.Current.CancellationToken);

            var spoken = await Should.ThrowAsync<TraconException>(async () => await synthesizer.SynthesizeAsync(
                new SpeechRequest { Text = "hello" },
                TestContext.Current.CancellationToken));
            var transcribed = await Should.ThrowAsync<TraconException>(async () => await transcriber.TranscribeAsync(
                new MemoryStream(ScriptedOpenAIAudioServer.Mp3),
                "audio/mpeg",
                options: null,
                TestContext.Current.CancellationToken));
            drive.Keep(spoken.ToString());
            drive.Keep(transcribed.ToString());
        }

        // The speak and transcribe tools inside agent runs.
        foreach (var toolName in new[] { "speak", "transcribe" })
        {
            await drive.SendAsync(HttpMethod.Post, $"/tracon/api/agents/{toolName}-agent/run", new AgentRunRequest { Message = toolName });

            var runs = host.Services.GetRequiredService<IRunStore>();
            var run = (await runs.QueryRunsAsync(
                    new RunQuery { AgentName = $"{toolName}-agent", TenantId = "tenant-a" },
                    TestContext.Current.CancellationToken))
                .ShouldHaveSingleItem();
            drive.Keep(run.ToString());

            using (AmbientTenantScope.Begin("tenant-a"))
            {
                var invocation = (await runs.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken))
                    .ShouldHaveSingleItem();
                invocation.ToolName.ShouldBe(toolName);
                invocation.Succeeded.ShouldBeFalse();
                invocation.Error.ShouldNotBeNull().ShouldContain("HTTP 401", customMessage: "the tool never reached the provider");
                drive.Keep(invocation.Error!);

                var events = 0;

                await foreach (var runEvent in runs.ReadEventsAsync(run.Id, cancellationToken: TestContext.Current.CancellationToken))
                {
                    drive.Keep(runEvent.ToString());
                    events++;
                }

                events.ShouldBeGreaterThan(0);
            }
        }

        wire.Credentials.Count(credential => credential.Contains(TenantAKey, StringComparison.Ordinal))
            .ShouldBeGreaterThanOrEqualTo(5, "the endpoint, both direct calls and both tools must reach the provider with the tenant key");
        wire.Credentials.ShouldAllBe(credential => !credential.Contains(SetupKey, StringComparison.Ordinal));

        var outputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["responses, records and exceptions"] = drive.Seen,
            ["log lines"] = host.Logs.AllText,
            ["log records (state, scopes, exception parts)"] = structured.Text,
            ["span names, tags, baggage and events"] = probe.Spans,
            ["metric tags"] = probe.Measurements,
        };

        const string Stem = "tenant-a-speech-key";
        var hits = SecretHits.Find(outputs, [new("openai tenant key (speech)", Stem)]);

        foreach (var encoding in SecretHits.FindInBytes(database.ReadAllBytes(), Stem))
        {
            hits.Add($"the tenant key is in the database as {encoding}");
        }

        hits.ShouldBeEmpty();
    }

    private static void AddToolAgent(ITraconBuilder builder, string toolName, Dictionary<string, object?> arguments)
        => builder
            .AddModelProvider(new FakeModelProvider($"{toolName}-model")
                .CallsTool(toolName, arguments)
                .EchoesLastToolResult())
            .AddAgent(new AgentDefinition
            {
                Name = $"{toolName}-agent",
                Instructions = "Use the tool.",
                Model = new ModelBinding { Provider = $"{toolName}-model", Model = "m" },
                ToolNames = [toolName],
            });

    private static Task<HttpResponseMessage> SpeakAsync(TraconTestHost host, string tenant, string text)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, SpeakUri)
        {
            Content = JsonContent.Create(new { text, provider = "openai" }),
        };
        request.Headers.Add("X-Tracon-Tenant", tenant);

        return host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static Task BindAsync(TraconTestHost host, string tenant, string keyName, Uri? endpoint = null)
        => host.Services.GetRequiredService<ITenantProviderBindingStore>().UpsertAsync(
            new TenantProviderBinding
            {
                TenantId = tenant,
                ProviderName = "openai",
                ApiKeyConfigurationName = keyName,
                Endpoint = endpoint?.ToString(),
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            TestContext.Current.CancellationToken).AsTask();

    private static async Task<object?> InvokeAsync(
        TraconTestHost host,
        string toolName,
        string argument,
        object value,
        string tenant)
    {
        var tool = (AIFunction)host.Services.GetServices<TraconToolRegistration>()
            .Single(registration => string.Equals(registration.Function.Name, toolName, StringComparison.Ordinal))
            .Function;
        var arguments = new AIFunctionArguments(
            new Dictionary<string, object?>(StringComparer.Ordinal) { [argument] = value },
            StringComparer.Ordinal);

        using (AmbientTenantScope.Begin(tenant))
        {
            TraconRunContext.SetCurrent(new AgentRunScope
            {
                RunId = Guid.NewGuid(),
                RootRunId = Guid.NewGuid(),
                TenantId = tenant,
                SessionId = "session-1",
                AgentName = "voice-agent",
            });

            try
            {
                return await tool.InvokeAsync(arguments, TestContext.Current.CancellationToken);
            }
            finally
            {
                TraconRunContext.SetCurrent(null);
            }
        }
    }

    private static Task<TraconTestHost> StartAsync(
        Uri endpoint,
        Action<ITraconBuilder>? configureTracon = null,
        Action<IServiceCollection>? configureServices = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .UseOpenAI(SetupKey, options => options.Endpoint = endpoint)
                    .UseOpenAISpeech(static options =>
                    {
                        options.SynthesisModel = "tts-test";
                        options.TranscriptionModel = "stt-test";
                        options.UseAsDefault = true;
                        options.Voices.Add(new VoiceDescriptor { VoiceId = "nova", Name = "Nova" });
                    })
                    .UseVoice(static _ => { })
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
                ]).Build());
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);
                configureServices?.Invoke(services);
            });
}
#pragma warning restore MEAI001
