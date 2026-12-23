using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Models;

/// <summary>
/// Verifies the <see cref="ModelBinding.Fallbacks"/> chain: when it retries,
/// when it does not, model attribution, and the chain-exhausted error.
/// </summary>
/// <remarks>
/// Tests run through <see cref="ModelProviderRegistry"/>, not
/// <see cref="FallbackChatClient"/> directly — this also proves the wrapping
/// POSITION: outside the circuit breaker,
/// inside content-filter detection.
/// </remarks>
public sealed class FallbackChatClientTests
{
    private static readonly ChatMessage[] Messages = [new ChatMessage(ChatRole.User, "hi")];

    [Fact]
    public async Task Empty_fallbacks_preserves_todays_error_path()
    {
        var primary = new FakeModelProvider(
            new FakeChatClient(_ => throw new TraconProviderUnavailableException("circuit open") { ProviderName = "primary" }),
            name: "primary");

        using var chatClient = new ModelProviderRegistry([primary]).CreateChatClient(Binding(primary: "primary"));

        var exception = await Should.ThrowAsync<TraconProviderUnavailableException>(
            () => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken));

        exception.ProviderName.ShouldBe("primary");
        chatClient.GetService(typeof(FallbackChatClient)).ShouldBeNull();
    }

    [Fact]
    public async Task Open_circuit_on_primary_falls_over_to_the_fallback()
    {
        var primaryClient = new FakeChatClient(
            _ => throw new TraconProviderUnavailableException("circuit open") { ProviderName = "primary" });
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var response = await chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("fallback answer");
        fallbackClient.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task Fallback_link_is_called_with_its_own_ModelId_not_the_primarys()
    {
        // 🚨 Regression (found live, samples/Tracon.Api, a real OpenAI
        // 404 "model_not_found"): AgentDefinitionCompiler.BuildChatOptions
        // bakes ChatOptions.ModelId = primaryBinding.Model ONCE at compile
        // time, and that SAME ChatOptions instance is reused across every
        // fallback attempt. If the fallback link's Model differs from the
        // primary's (the whole point of ModelFallback.Model per this class's
        // own remarks), the request must not carry the primary's model name.
        var primaryClient = new FakeChatClient(
            _ => throw new TraconProviderUnavailableException("circuit open"));
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);
        var options = new ChatOptions { ModelId = "primary-model" };

        await chatClient.GetResponseAsync(Messages, options, cancellationToken: TestContext.Current.CancellationToken);

        fallbackClient.LastOptions.ShouldNotBeNull();
        fallbackClient.LastOptions!.ModelId.ShouldBe("fallback-model");

        // The ORIGINAL options instance (and therefore the primary's next
        // call, should this client be reused) must be untouched.
        options.ModelId.ShouldBe("primary-model");
    }

    [Theory]
    [InlineData("HTTP 500 (internal_server_error)")]
    [InlineData("HTTP 503 (service_unavailable)")]
    [InlineData("HTTP 429 (rate_limit_exceeded)")]
    [InlineData("rate limit exceeded, please retry later")]
    public async Task Retryable_provider_errors_fall_over(string message)
    {
        var primaryClient = new FakeChatClient(_ => throw new InvalidOperationException(message));
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var response = await chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("fallback answer");
    }

    [Fact]
    public async Task A_bare_connection_failure_wrapped_the_way_the_real_OpenAI_client_wraps_it_falls_over()
    {
        // Regression for the audit finding: measured against the
        // real OpenAI client (2.14.0, re-measured with a probe 2026-10-16) pointed at a port nothing listens on,
        // the exception that reaches this layer is an AggregateException
        // ("Retry failed after 4 tries...") whose InnerException is
        // System.ClientModel.ClientResultException ("Connection refused
        // (...)") — a message with NO "HTTP nnn" text, because no response
        // was ever received. Neither the outer nor the inner message alone
        // matched the old (unflattened, bare-type-only) classifier.
        var connectionFailure = new AggregateException(
            "Retry failed after 4 tries. (Connection refused (127.0.0.1:1))",
            new FakeClientResultException("Connection refused (127.0.0.1:1)"));

        var primaryClient = new FakeChatClient(_ => throw connectionFailure);
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var response = await chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("fallback answer");
    }

    [Fact]
    public async Task An_authentication_failure_wrapped_the_same_way_still_does_not_retry()
    {
        var authFailure = new AggregateException(
            "Retry failed after 4 tries. (HTTP 401 (invalid_api_key))",
            new FakeClientResultException("HTTP 401 (invalid_api_key)"));

        var primaryClient = new FakeChatClient(_ => throw authFailure);
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var exception = await Should.ThrowAsync<TraconException>(
            () => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken));

        exception.ErrorType.ShouldBe("upstream_error");
        exception.InnerException.ShouldBeSameAs(authFailure);
        fallbackClient.CallCount.ShouldBe(0);
    }

    /// <summary>
    /// Wrapped the way the real OpenAI client wraps it, a permanent 4xx used to
    /// fall through to the transport rule and switch provider. Measured on a real OpenAI
    /// call: an unknown model name returns <c>HTTP 404 (model_not_found)</c>.
    /// </summary>
    [Theory]
    [InlineData("HTTP 400 (invalid_request_error)")]
    [InlineData("HTTP 404 (invalid_request_error: model_not_found)")]
    [InlineData("HTTP 409 (conflict)")]
    [InlineData("HTTP 422 (unprocessable_entity)")]
    public async Task A_permanent_client_error_on_an_SDK_wrapper_does_not_fall_over(string message)
    {
        var clientError = new AggregateException(
            $"Retry failed after 4 tries. ({message})",
            new FakeClientResultException(message));

        var primaryClient = new FakeChatClient(_ => throw clientError);
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var exception = await Should.ThrowAsync<TraconException>(
            () => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken));

        exception.ErrorType.ShouldBe("upstream_error");
        exception.InnerException.ShouldBeSameAs(clientError);
        fallbackClient.CallCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("HTTP 401 (invalid_api_key)")]
    [InlineData("HTTP 403 (forbidden)")]
    public async Task Authentication_errors_are_not_retried(string message)
    {
        var primaryClient = new FakeChatClient(_ => throw new InvalidOperationException(message));
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var exception = await Should.ThrowAsync<TraconException>(
            () => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken));

        exception.ErrorType.ShouldBe("upstream_error");
        exception.Message.ShouldNotContain(message);
        exception.InnerException!.Message.ShouldBe(message);
        fallbackClient.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Canceled_calls_are_not_retried()
    {
        using var cts = new CancellationTokenSource();
        var primaryClient = new FakeChatClient(_ => throw new OperationCanceledException(cts.Token));
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        await Should.ThrowAsync<OperationCanceledException>(
            () => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken));

        fallbackClient.CallCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_content_guard_failure_moves_to_no_link_and_the_hosts_classifier_is_not_asked(bool streaming)
    {
        // Its service's status is in the graph: a text rule would read it as the model provider's 503.
        var failure = new TraconContentGuardException(
            "The 'moderation' content guard could not inspect the content.",
            new HttpRequestException("HTTP 503 (service_unavailable)", inner: null, HttpStatusCode.ServiceUnavailable));
        var classifier = new RetryingClassifier();
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));
        using var chatClient = new ModelProviderRegistry(
            [
                new FakeModelProvider(new ThrowingChatClient(failure), name: "primary"),
                new FakeModelProvider(fallbackClient, name: "fallback"),
            ],
            retryClassifier: classifier)
            .CreateChatClient(Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"));

        var thrown = await Should.ThrowAsync<TraconContentGuardException>(() => Call(chatClient, streaming));

        thrown.ShouldBeSameAs(failure);
        fallbackClient.CallCount.ShouldBe(0);
        classifier.Asked.ShouldBe(0);
        FallbackRetryClassifier.IsRetryable(failure).ShouldBeFalse();
    }

    private sealed class RetryingClassifier : IProviderRetryClassifier
    {
        public int Asked { get; private set; }

        public ProviderRetryDecision Classify(Exception exception)
        {
            Asked++;

            return ProviderRetryDecision.Retry;
        }
    }

    [Fact]
    public async Task Content_filter_does_not_trigger_a_fallback_attempt()
    {
        // A provider-filtered response is a NORMAL return value at this layer
        // (FinishReasonDetectingChatClient sits OUTSIDE the fallback chain and
        // converts it to an exception only after the fallback client already
        // returned) — the fallback link must never even be called.
        var primaryClient = new FakeChatClient(_ => new ChatResponse
        {
            Messages = [new ChatMessage(ChatRole.Assistant, string.Empty)],
            FinishReason = ChatFinishReason.ContentFilter,
        });
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        await Should.ThrowAsync<TraconContentFilteredException>(
            () => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken));

        fallbackClient.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Output_truncation_does_not_trigger_a_fallback_attempt()
    {
        // A response stopped at the output limit is a normal return value
        // at this layer, like a filtered one. Another provider would get the same
        // request and the same limit, so the fallback link is never called.
        var primaryClient = new FakeChatClient(_ => new ChatResponse
        {
            Messages = [new ChatMessage(ChatRole.Assistant, "{\"a\":")],
            FinishReason = ChatFinishReason.Length,
        });
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"a\":1}")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        await Should.ThrowAsync<TraconOutputTruncatedException>(
            () => chatClient.GetResponseAsync(
                Messages,
                new ChatOptions { ResponseFormat = ChatResponseFormat.Json },
                TestContext.Current.CancellationToken));

        fallbackClient.CallCount.ShouldBe(0);
    }

    [Fact]
    public void Output_truncation_is_not_a_retryable_failure_even_when_a_link_throws_it()
    {
        // A consumer's own ring could surface the exception inside the chain;
        // the closed retry set still never moves to the next link for it.
        var truncated = new TraconOutputTruncatedException(
            "The 'fake' model stopped at the output token limit of 200 before the structured response was complete.")
        {
            ProviderName = "fake",
            MaxOutputTokens = 200,
        };

        FallbackRetryClassifier.IsRetryable(truncated).ShouldBeFalse();
    }

    [Fact]
    public async Task Exhausted_chain_throws_the_first_failure_not_the_last()
    {
        var primaryClient = new FakeChatClient(_ => throw new InvalidOperationException("HTTP 500 (primary down)"));
        var fallbackClient = new FakeChatClient(_ => throw new InvalidOperationException("HTTP 503 (fallback also down)"));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var exception = await Should.ThrowAsync<TraconProviderUnavailableException>(
            () => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken));

        exception.InnerException!.Message.ShouldBe("HTTP 500 (primary down)");
        exception.Message.ShouldContain("primary");
        exception.Message.ShouldContain("fallback");
        exception.Message.ShouldNotContain("HTTP 500 (primary down)");
    }

    [Fact]
    public async Task Fallback_used_is_recorded_on_the_ambient_run_scope()
    {
        var primaryClient = new FakeChatClient(_ => throw new TraconProviderUnavailableException("circuit open"));
        var fallbackClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer")));

        using var chatClient = RegistryWithFallback(primaryClient, fallbackClient);

        var runStore = new InMemoryRunStore();
        var runId = Guid.NewGuid();
        var writer = new RunEventWriter(
            runStore, new TraconRunRecordingOptions(), NullLogger.Instance, runId, metrics: null);
        var attribution = new FallbackModelAttribution();

        TraconRunContext.SetCurrent(new AgentRunScope
        {
            RunId = runId,
            RootRunId = runId,
            Writer = writer,
            FallbackAttribution = attribution,
        });

        try
        {
            await chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }

        attribution.Current.ShouldBe(("fallback", "fallback-model"));
    }

    [Fact]
    public async Task Streaming_open_circuit_before_the_first_chunk_falls_over()
    {
        var primary = new FakeModelProvider(
            FailingStreamClient(new TraconProviderUnavailableException("circuit open")),
            name: "primary");
        var fallback = new FakeModelProvider(
            new FakeChatClient(streamingUpdates: [new ChatResponseUpdate(ChatRole.Assistant, "fallback chunk")]),
            name: "fallback");

        using var chatClient = new ModelProviderRegistry([primary, fallback]).CreateChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"));

        var chunks = new List<string>();

        await foreach (var update in chatClient.GetStreamingResponseAsync(
            Messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            chunks.Add(update.Text);
        }

        chunks.ShouldBe(["fallback chunk"]);
    }

    [Fact]
    public async Task Streaming_fallback_link_is_called_with_its_own_ModelId_not_the_primarys()
    {
        // Same regression as the non-streaming GetResponseAsync test, on the
        // GetStreamingResponseAsync path: OptionsForLink must be applied
        // there too, not only in the request/response method.
        var primary = new FakeModelProvider(
            FailingStreamClient(new TraconProviderUnavailableException("circuit open")),
            name: "primary");
        var fallbackClient = new FakeChatClient(streamingUpdates: [new ChatResponseUpdate(ChatRole.Assistant, "fallback chunk")]);
        var fallback = new FakeModelProvider(fallbackClient, name: "fallback");

        using var chatClient = new ModelProviderRegistry([primary, fallback]).CreateChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"));
        var options = new ChatOptions { ModelId = "primary-model" };

        await foreach (var _ in chatClient.GetStreamingResponseAsync(
            Messages, options, cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        fallbackClient.LastOptions.ShouldNotBeNull();
        fallbackClient.LastOptions!.ModelId.ShouldBe("fallback-model");
        options.ModelId.ShouldBe("primary-model");
    }

    [Fact]
    public async Task Streaming_failure_after_the_first_chunk_is_never_retried()
    {
        var primary = new FakeModelProvider(
            FailingAfterFirstChunkClient(),
            name: "primary");
        var fallback = new FakeModelProvider(
            new FakeChatClient(streamingUpdates: [new ChatResponseUpdate(ChatRole.Assistant, "should never be reached")]),
            name: "fallback");

        using var chatClient = new ModelProviderRegistry([primary, fallback]).CreateChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"));

        var exception = await Should.ThrowAsync<TraconException>(async () =>
        {
            await foreach (var _ in chatClient.GetStreamingResponseAsync(
                Messages, cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        exception.ErrorType.ShouldBe("upstream_error");
    }

    private static ThrowingStreamChatClient FailingStreamClient(Exception exception) => new(exception, sawUpdateFirst: false);

    private static ThrowingStreamChatClient FailingAfterFirstChunkClient()
        => new(new InvalidOperationException("HTTP 500 (mid-stream)"), sawUpdateFirst: true);

    [Fact]
    public async Task Fallback_link_runs_the_tool_loop_with_the_primarys_loop_settings()
    {
        // The link runs the same agent's tools, so their thread-safety setting
        // is the agent's, not the model's. The link's binding was built from
        // Provider and Model alone and dropped it.
        var primary = new FakeModelProvider(
            new FakeChatClient(_ => throw new TraconProviderUnavailableException("circuit open") { ProviderName = "primary" }),
            name: "primary");
        var fallback = new FakeModelProvider(
            new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "fallback answer"))),
            name: "fallback");

        using var chatClient = new ModelProviderRegistry([primary, fallback]).CreateChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model") with
            {
                ToolLoop = new ToolLoopSettings { AllowConcurrentToolCalls = true },
            });

        await chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);

        fallback.LastBinding.ShouldNotBeNull().ToolLoop.AllowConcurrentToolCalls.ShouldBeTrue();
    }

    [Fact]
    public async Task Runs_that_reach_the_same_link_together_build_its_client_once()
    {
        // One compiled agent is shared by every concurrent run, so every
        // run that leaves the primary at the same moment resolves the same link.
        // The cache was a plain Dictionary: eight runs built eight pipelines (and
        // wrote the dictionary concurrently). The build is held open until all
        // eight runs have asked for the client.
        const int Runs = 8;
        var builds = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryClient = new FakeChatClient(
            _ => throw new TraconProviderUnavailableException("circuit open") { ProviderName = "primary" });
        var fallbackClient = new ConcurrentSafeChatClient("fallback answer");

        async ValueTask<IChatClient> BuildAsync(ModelBinding binding, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref builds);
            await gate.Task.WaitAsync(cancellationToken);
            return fallbackClient;
        }

        using var chatClient = new FallbackChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"),
            primaryClient,
            BuildAsync);

        var calls = Enumerable.Range(0, Runs)
            .Select(_ => chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken))
            .ToArray();

        gate.SetResult();

        var responses = await Task.WhenAll(calls);

        responses.ShouldAllBe(static response => response.Text == "fallback answer");
        builds.ShouldBe(1);
    }

    [Fact]
    public async Task A_run_that_cancels_while_another_builds_the_link_client_does_not_fail_the_other()
    {
        // The build is shared work. The first run's token must not decide
        // the second run's outcome, and a failed build must not be cached.
        var builds = 0;
        var firstBuildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryClient = new FakeChatClient(
            _ => throw new TraconProviderUnavailableException("circuit open") { ProviderName = "primary" });
        var fallbackClient = new ConcurrentSafeChatClient("fallback answer");

        async ValueTask<IChatClient> BuildAsync(ModelBinding binding, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref builds) == 1)
            {
                firstBuildStarted.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken); // delay: simulated
            }

            return fallbackClient;
        }

        using var chatClient = new FallbackChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"),
            primaryClient,
            BuildAsync);

        using var firstRun = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = chatClient.GetResponseAsync(Messages, cancellationToken: firstRun.Token);

        await firstBuildStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        var second = chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);

        await firstRun.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => first);

        var response = await second;

        response.Text.ShouldBe("fallback answer");
        builds.ShouldBe(2);
    }

    [Fact]
    public async Task A_fallback_build_in_flight_when_the_client_is_disposed_still_returns()
    {
        // A host that stops while a run is building its fallback link disposes the
        // client under that run. The run holds the build gate; releasing a gate the
        // dispose already closed threw from the same finally that ends the run, and the
        // run failed with ObjectDisposedException instead of the answer it had built.
        var buildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryClient = new FakeChatClient(
            _ => throw new TraconProviderUnavailableException("circuit open") { ProviderName = "primary" });
        var fallbackClient = new ConcurrentSafeChatClient("fallback answer");

        async ValueTask<IChatClient> BuildAsync(ModelBinding binding, CancellationToken cancellationToken)
        {
            buildStarted.SetResult();
            await finishBuild.Task.WaitAsync(cancellationToken);
            return fallbackClient;
        }

        var chatClient = new FallbackChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"),
            primaryClient,
            BuildAsync);

        var call = chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);

        await buildStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        chatClient.Dispose();
        finishBuild.SetResult();

        var response = await call;

        response.Text.ShouldBe("fallback answer");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_refused_file_never_stands_for_the_chains_failure(bool streaming, bool refusalFirst)
    {
        // The other link fails transiently. What surfaces must say so: a job or a workflow node may send it again, and
        // reading the refusal as the cause would make it final.
        Exception refusal = new TraconAttachmentUnsupportedException("refused");
        Exception outage = new FakeClientResultException("HTTP 503: unavailable");
        using var chatClient = Chain(refusalFirst ? refusal : outage, refusalFirst ? outage : refusal);

        var exception = await Should.ThrowAsync<TraconProviderUnavailableException>(() => Call(chatClient, streaming));

        ProviderFailureGraph.Frames(exception).ShouldNotContain(static frame => frame is TraconAttachmentUnsupportedException);
        FinalFailure.IsFinal(exception).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_every_link_refuses_surfaces_as_the_refusal(bool streaming)
    {
        using var chatClient = Chain(
            new TraconAttachmentUnsupportedException("first"),
            new TraconAttachmentUnsupportedException("last"));

        var exception = await Should.ThrowAsync<TraconAttachmentUnsupportedException>(() => Call(chatClient, streaming));

        exception.Message.ShouldBe("last");
        FinalFailure.IsFinal(exception).ShouldBeTrue();
    }

    private static IChatClient Chain(Exception primary, Exception fallback)
        => new ModelProviderRegistry(
            [
                new FakeModelProvider(new ThrowingChatClient(primary), name: "primary"),
                new FakeModelProvider(new ThrowingChatClient(fallback), name: "fallback"),
            ]).CreateChatClient(Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"));

    private static async Task Call(IChatClient chatClient, bool streaming)
    {
        if (!streaming)
        {
            await chatClient.GetResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken);
            return;
        }

        await foreach (var _ in chatClient.GetStreamingResponseAsync(Messages, cancellationToken: TestContext.Current.CancellationToken))
        {
            // The chain fails before the first update.
        }
    }

    /// <summary>A client whose every call fails the same way, before anything is streamed.</summary>
    private sealed class ThrowingChatClient(Exception exception) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromException<ChatResponse>(exception);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            if (exception is not null)
            {
                throw exception;
            }

            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static IChatClient RegistryWithFallback(FakeChatClient primaryClient, FakeChatClient fallbackClient)
    {
        var primary = new FakeModelProvider(primaryClient, name: "primary");
        var fallback = new FakeModelProvider(fallbackClient, name: "fallback");

        return new ModelProviderRegistry([primary, fallback]).CreateChatClient(
            Binding(primary: "primary", fallbackProvider: "fallback", fallbackModel: "fallback-model"));
    }

    private static ModelBinding Binding(
        string primary,
        string primaryModel = "primary-model",
        string? fallbackProvider = null,
        string? fallbackModel = null)
        => new()
        {
            Provider = primary,
            Model = primaryModel,
            Fallbacks = fallbackProvider is null
                ? []
                : [new ModelFallback { Provider = fallbackProvider, Model = fallbackModel! }],
        };

    /// <summary>A client several runs call at once; <see cref="FakeChatClient"/> counts without a lock.</summary>
    private sealed class ConcurrentSafeChatClient(string answer) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A fake streaming client that yields (or not) then throws, for testing the "already streamed" rule.</summary>
    /// <summary>Mimics <c>System.ClientModel.ClientResultException</c> BY NAME, for classifier tests that cannot reference the real SDK type.</summary>
    private sealed class FakeClientResultException(string message) : Exception(message);

    private sealed class ThrowingStreamChatClient(Exception exception, bool sawUpdateFirst) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (sawUpdateFirst)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "first chunk");
                await Task.Yield();
            }

            throw exception;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
