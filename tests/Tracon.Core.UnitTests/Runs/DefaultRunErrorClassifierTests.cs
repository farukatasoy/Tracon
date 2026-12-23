namespace Tracon.Core.UnitTests.Runs;

/// <summary>
/// Verifies <see cref="DefaultRunErrorClassifier"/>'s rule matches, and that
/// the old and new <c>error_type</c> formats land in the same class.
/// </summary>
public sealed class DefaultRunErrorClassifierTests
{
    private readonly DefaultRunErrorClassifier _classifier = new();

    [Theory]
    [InlineData("content_filtered", "response was filtered", RunErrorClass.ContentFiltered)]
    [InlineData("compilation_failed", "agent could not be compiled", RunErrorClass.CompilationFailed)]
    [InlineData("provider_unavailable", "circuit breaker is open", RunErrorClass.ProviderUnavailable)]
    [InlineData("System.Net.Http.HttpRequestException", "connection reset", RunErrorClass.ProviderError)]
    // Measured against a real OpenAI 404 response (samples/Tracon.Api): the
    // official SDK throws ClientResultException, not HttpRequestException.
    [InlineData("System.ClientModel.ClientResultException", "HTTP 404 (invalid_request_error: model_not_found)\n\nThe model `gpt-x` does not exist or you do not have access to it.", RunErrorClass.ProviderError)]
    [InlineData("System.Exception", "server returned HTTP 503", RunErrorClass.ProviderError)]
    [InlineData("System.Exception", "The server returned 429 Too Many Requests", RunErrorClass.RateLimited)]
    [InlineData("System.Exception", "rate limit exceeded, retry later", RunErrorClass.RateLimited)]
    [InlineData("System.Exception", "The quota defined for this tenant was exceeded.", RunErrorClass.QuotaExceeded)]
    [InlineData("System.Exception", "An error occurred while running tool 'refund_order'", RunErrorClass.ToolError)]
    // A plain TraconException has no identity of its own, and its message names what the failure is ABOUT: an agent
    // called "timeout-bot" is not a timeout, and a timeout is what a node's retry policy tries again.
    [InlineData("Tracon.TraconException", "Agent 'timeout-bot' has no persistent definition; a code-defined agent cannot be continued.", RunErrorClass.Unknown)]
    [InlineData("Tracon.TraconException", "Tool 'rate-limit-lookup' is not registered.", RunErrorClass.ToolError)]
    [InlineData("Tracon.TraconException", "Agent 'rate-limit-bot' was not found.", RunErrorClass.Unknown)]

    // The refusal of supplied parameter values names the caller's own parameters. A parameter called "timeout",
    // "quota" or "rate limit" must not decide the class: only the identity may.
    [InlineData("invalid_parameters", "The parameters are invalid for agent 'a'. Unknown parameter 'timeout'.", RunErrorClass.Unknown)]
    [InlineData("invalid_parameters", "The parameters are invalid for agent 'a'. Missing required parameter 'rate limit'.", RunErrorClass.Unknown)]
    [InlineData("invalid_parameters", "The parameters are invalid for agent 'a'. Unknown parameter 'quota exceeded'.", RunErrorClass.Unknown)]
    [InlineData("System.TimeoutException", "the operation timed out", RunErrorClass.Timeout)]
    [InlineData("System.Exception", "the operation has timed out", RunErrorClass.Timeout)]
    [InlineData("System.OperationCanceledException", "canceled", RunErrorClass.Canceled)]
    [InlineData("System.Threading.Tasks.TaskCanceledException", "canceled", RunErrorClass.Canceled)]
    // The SAME type, classified differently by its
    // message. TaskCanceledException is what HttpClient raises on ITS OWN
    // request timeout, so the type alone cannot separate "the caller pressed
    // stop" from "the provider never answered". These two rows pin the ORDER
    // of the checks - move the timeout check back below the cancelled-type
    // check and the first one goes red, which is the whole point: before the
    // fix, every provider timeout was filed as Canceled and vanished from the
    // failure numbers.
    [InlineData("System.Threading.Tasks.TaskCanceledException", "The request to https://api.example/v1 timed out after 30s.", RunErrorClass.Timeout)]
    [InlineData("System.OperationCanceledException", "A task was canceled.", RunErrorClass.Canceled)]
    // A tool timeout must NOT fall into Canceled (its wrapper races
    // the call using its own linked cancellation, which looks identical to a
    // user cancellation at the exception-type level) nor into the run-level
    // Timeout class (that one means the WHOLE run exceeded its limit).
    [InlineData("tool_timeout", "Tool 'slow_tool' did not complete within 1s.", RunErrorClass.ToolTimeout)]
    // Mapped by STABLE IDENTITY, not the "quota" keyword pattern —
    // the message below deliberately carries neither "quota" nor "kota" to
    // prove the mapping does not depend on the regex.
    [InlineData("run_budget_exceeded", "The run tree's token budget is exhausted (200000/200000). No further model calls can be made in this run tree.", RunErrorClass.QuotaExceeded)]
    // A tenant's quota that refused work inside a running tree. By identity again: the text
    // names a period and a limit, and a message with "timeout" or "rate" in it must not move the class.
    [InlineData("tenant_quota_exceeded", "Could not start function node 'render': The daily cost quota for the whole tenant has been exceeded (5/5). The counter resets at 2026-10-25T00:00:00.0000000+00:00.", RunErrorClass.QuotaExceeded)]
    // A loop that fails on exhaustion is a quality rejection with its own
    // class; the message names a criterion, never a provider.
    [InlineData("loop_unsatisfied", "The loop of agent 'writer' reached its ceiling of 3 iterations while criterion 'aiJudge' still asked for another iteration, and OnExhausted is FailRun.", RunErrorClass.LoopUnsatisfied)]
    // A structured response cut off at the output limit. The
    // message names a provider; by identity it never reaches the provider-error
    // or quota patterns ("limit" and "provider" would otherwise read as a fault).
    [InlineData("output_truncated", "The 'anthropic' model stopped at the output token limit of 200 before the structured response was complete. A cut-off JSON document cannot be parsed, and a repair turn would hit the same limit, so none runs. Raise ModelBinding.MaxOutputTokens.", RunErrorClass.OutputTruncated)]
    // By STABLE IDENTITY. Neither message carries "timed out"
    // or "timeout", so the rows prove the identity decides, not the message pattern.
    [InlineData("workflow_function_timeout", "Function node 'render' did not return within 00:00:02 and was cancelled.", RunErrorClass.Timeout)]
    [InlineData("job_max_duration_exceeded", "Workflow run was stopped: the job running it reached its limit (00:00:05).", RunErrorClass.Timeout)]
    [InlineData("content_guard_failed", "The 'azure-content-safety' content guard could not inspect the content: text:analyze returned HTTP 503 after 3 attempt(s). The content is not let through.", RunErrorClass.ContentGuardFailed)]
    [InlineData("content_guard_failed", "The 'azure-content-safety' content guard could not inspect the content: text:analyze returned HTTP 429 (TooManyRequests) after 3 attempt(s). The content is not let through.", RunErrorClass.ContentGuardFailed)]
    [InlineData("content_guard_failed", "The 'azure-content-safety' content guard could not inspect the content: text:analyze returned no answer within the request timeout after 3 attempt(s). The content is not let through.", RunErrorClass.ContentGuardFailed)]
    public void Every_class_lands_in_the_right_bucket_with_at_least_one_example(string type, string message, RunErrorClass expected)
    {
        var result = _classifier.Classify(new RunError { Type = type, Message = message });

        result.Class.ShouldBe(expected);
    }

    [Theory]
    [InlineData("App.Specific.UnexpectedType", "matches no rule")]
    [InlineData("System.Exception", "a generic error message that contains no keywords")]
    public void Unrecognized_error_is_not_guessed_it_becomes_unknown(string type, string message)
    {
        var result = _classifier.Classify(new RunError { Type = type, Message = message });

        result.Class.ShouldBe(RunErrorClass.Unknown);
    }

    [Theory]
    [InlineData("compilation_failed", "Tracon.TraconCompilationException", RunErrorClass.CompilationFailed)]
    [InlineData("provider_unavailable", "Tracon.TraconProviderUnavailableException", RunErrorClass.ProviderUnavailable)]
    public void Old_and_new_error_type_formats_map_to_the_same_class(string stableType, string legacyType, RunErrorClass expected)
    {
        var stable = _classifier.Classify(new RunError { Type = stableType, Message = "error" });
        var legacy = _classifier.Classify(new RunError { Type = legacyType, Message = "error" });

        stable.Class.ShouldBe(expected);
        legacy.Class.ShouldBe(expected);
    }

    /// <summary>
    /// A provider timeout that crossed the model-call boundary still lands in
    /// <see cref="RunErrorClass.Timeout"/>, not in the broader
    /// <see cref="RunErrorClass.ProviderError"/>.
    /// </summary>
    /// <remarks>
    /// 🚨 Measured live (2026-09-19) against an unroutable
    /// endpoint, and the FIRST run to reach here in this shape: the real SDK
    /// wraps its timeout, so <c>ProviderFailureNormalizer.ShouldNormalize</c>
    /// sees a foreign exception rather than the <c>OperationCanceledException</c>
    /// it lets through, and stamps <c>upstream_error</c> on it. That identity
    /// is matched BEFORE the message patterns, so the timeout check below could
    /// never see it and every provider timeout was filed as ProviderError —
    /// undoing the distinction this classifier exists to make.
    ///
    /// 🚨 The existing fake in <c>FailureManifests.ProviderTimeoutTests</c>
    /// cannot produce this: it throws <c>TaskCanceledException</c> DIRECTLY,
    /// which is never normalized, so it takes the unnormalized path instead.
    /// </remarks>
    [Theory]
    [InlineData("The model provider request failed. Provider: 'openai', fault: 'TaskCanceledException'.")]
    [InlineData("The model provider request failed. Provider: 'anthropic', fault: 'TimeoutException'.")]
    public void A_normalized_provider_timeout_is_a_timeout_not_a_generic_provider_error(string message)
    {
        var result = _classifier.Classify(new RunError { Type = "upstream_error", Message = message });

        result.Class.ShouldBe(RunErrorClass.Timeout);
    }

    /// <summary>
    /// A normalized provider failure that is NOT a timeout keeps its
    /// <see cref="RunErrorClass.ProviderError"/> class — the timeout rule above
    /// narrows one case, it does not replace the mapping.
    /// </summary>
    [Theory]
    [InlineData("The model provider request failed. Provider: 'openai', fault: 'ClientResultException' (HTTP 404).")]
    [InlineData("The model provider request failed. Provider: 'openrouter', fault: 'ClientResultException' (HTTP 402).")]
    public void A_normalized_provider_failure_that_is_not_a_timeout_stays_a_provider_error(string message)
    {
        var result = _classifier.Classify(new RunError { Type = "upstream_error", Message = message });

        result.Class.ShouldBe(RunErrorClass.ProviderError);
    }

    /// <summary>
    /// A provider that answered 429 is rate limited, the one fault the class
    /// exists for, whether or not the normalizer stood between it and the record.
    /// </summary>
    /// <remarks>
    /// The status is read from the suffix Tracon's own sentence carries, never from
    /// the provider's text, which the normalized message does not hold.
    /// </remarks>
    [Fact]
    public void A_normalized_provider_429_is_rate_limited()
    {
        var result = _classifier.Classify(new RunError
        {
            Type = "upstream_error",
            Message = ProviderFailureNormalizer.DescribeUpstreamFailure("openai", "ClientResultException", 429),
        });

        result.Class.ShouldBe(RunErrorClass.RateLimited);
    }

    /// <summary>
    /// A tenant's refusal is classified by its stable type. Its text names the
    /// tenant and the allowed providers, the operator's own words, and a name with
    /// "timeout" or "rate limit" in it made it a transient class.
    /// </summary>
    [Theory]
    [InlineData("tenant_provider_refused")]
    [InlineData("Tracon.TenantProviderRefusedException")]
    public void A_tenant_refusal_is_classified_by_its_type_whatever_its_text_names(string type)
    {
        var result = _classifier.Classify(new RunError
        {
            Type = type,
            Message = "Tenant 'timeout-tenant' is not allowed to call image provider 'openai'. " +
                      "Allowed providers: rate-limit-proxy, HTTP 503 relay.",
        });

        result.Class.ShouldBe(RunErrorClass.TenantProviderRefused);
    }

    /// <summary>
    /// The refusal names the content type the provider or an extension chose, so only its identity may classify it.
    /// </summary>
    [Fact]
    public void An_unsupported_input_request_is_classified_by_its_type_whatever_its_text_names()
    {
        var result = _classifier.Classify(new RunError
        {
            Type = TraconInputRequestException.InputRequestUnsupportedErrorType,
            Message = "The response asked for input through 'RateLimitTimeoutRequest' (request 'quota-429').",
        });

        result.Class.ShouldBe(RunErrorClass.InputRequestUnsupported);
    }

    /// <summary>
    /// The refusal of a file names the media type the caller chose, so only its identity may classify it.
    /// </summary>
    [Fact]
    public void A_refused_file_is_classified_by_its_type_whatever_its_media_type_reads_like()
    {
        var result = _classifier.Classify(new RunError
        {
            Type = TraconAttachmentUnsupportedException.AttachmentUnsupportedErrorType,
            Message = "Provider 'openai' cannot send an attachment of media type 'audio/timeout-429' on the Responses API.",
        });

        result.Class.ShouldBe(RunErrorClass.Unknown);
    }

    [Fact]
    public void The_same_error_always_produces_the_same_fingerprint()
    {
        var first = _classifier.Classify(new RunError { Type = "content_filtered", Message = "response was filtered" });
        var second = _classifier.Classify(new RunError { Type = "content_filtered", Message = "response was filtered" });

        first.Fingerprint.ShouldBe(second.Fingerprint);
    }
}
