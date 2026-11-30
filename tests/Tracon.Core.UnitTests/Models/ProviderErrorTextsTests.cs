namespace Tracon.Core.UnitTests.Models;

/// <summary>
/// The provider's words in a run's error message: what is read from the SDK's exception, what it is cut to, how it is added
/// to a message, and that the class and the fingerprint of the message never read it.
/// </summary>
public sealed class ProviderErrorTextsTests
{
    private const string Key = "sk-live-0123456789abcdef";

    [Fact]
    public void The_key_is_replaced_before_the_cut_so_a_cut_cannot_leave_half_of_it()
    {
        // The key starts at character 195: a cut at 200 after the replacement keeps "[redacted]" whole, a cut before it
        // would keep the first five characters of the key.
        var message = new string('a', 194) + " " + Key + " tail";

        var text = ProviderErrorTexts.Shape(message, ProviderSecretMask.ForValue(Key)).ShouldNotBeNull();

        text.ShouldNotContain("sk-li");
        text.ShouldNotContain(Key);
        text.Length.ShouldBeLessThanOrEqualTo(ProviderErrorTexts.MaxLength);
    }

    [Fact]
    public void Line_breaks_and_control_characters_become_single_spaces()
    {
        var text = ProviderErrorTexts.Shape(
            "first line\r\n\r\nsecond\tline\u0007\u001b[31m and" + (char)0x2028 + "more",
            ProviderSecretMask.Empty).ShouldNotBeNull();

        text.ShouldBe("first line second line [31m and more");
        text.ShouldNotContain('\n');
        text.ShouldNotContain('\r');
        text.ShouldAllBe(static character => !char.IsControl(character));
    }

    [Fact]
    public void A_long_message_is_cut_to_the_limit_without_splitting_a_surrogate_pair()
    {
        // The pair sits across the limit: a cut by count would keep a lone high surrogate.
        var message = new string('b', ProviderErrorTexts.MaxLength - 1) + "\U0001F600" + "tail";

        var text = ProviderErrorTexts.Shape(message, ProviderSecretMask.Empty).ShouldNotBeNull();

        text.Length.ShouldBeLessThanOrEqualTo(ProviderErrorTexts.MaxLength);
        text.ShouldBe(new string('b', ProviderErrorTexts.MaxLength - 1));
        char.IsHighSurrogate(text[^1]).ShouldBeFalse();
    }

    [Theory]
    [InlineData("HTTP 400 (invalid_request_error: invalid_value)\n\nthinking level minimal is not supported", "thinking level minimal is not supported")]
    [InlineData("HTTP 400 (: content_filter)\n\nThe prompt was refused.", "The prompt was refused.")]
    [InlineData("Service request failed.\nStatus: 400 (Bad Request)\n\nContent:\n{\"error\":\"nope\"}", "Content: {\"error\":\"nope\"}")]
    [InlineData("thinking level minimal is not supported", "thinking level minimal is not supported")]
    [InlineData("Status Code: BadRequest\n{\"type\":\"error\"}", "{\"type\":\"error\"}")]
    [InlineData("Status Code: 422 the field is wrong", "the field is wrong")]
    [InlineData("the call failed with Status Code: BadRequest", "the call failed with Status Code: BadRequest")]
    public void The_sdks_own_header_line_is_left_out_because_the_status_and_the_code_already_say_it(string message, string expected)
        => ProviderErrorTexts.Shape(message, ProviderSecretMask.Empty).ShouldBe(expected);

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("HTTP 400 (server_error: )")]
    [InlineData("Service request failed.\nStatus: 400 (Bad Request)\n")]
    [InlineData("Status Code: NotFound")]
    public void A_message_with_nothing_of_the_providers_gives_no_text(string message)
        => ProviderErrorTexts.Shape(message, ProviderSecretMask.Empty).ShouldBeNull();

    [Fact]
    public void The_text_comes_from_the_branch_that_carries_the_answer_of_a_wrapper_the_sdks_retry_pipeline_adds()
        => ProviderErrorTexts.Read(
                new AggregateException(new InvalidOperationException("HTTP 400 (bad)\n\nthe model is gone"), new TimeoutException("later")),
                ProviderSecretMask.Empty)
            .ShouldBe("the model is gone");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mixed_wrapper_reads_the_branch_with_the_answer_and_never_the_branch_that_names_an_address(bool answerFirst)
    {
        // The refused connection names the address of the call; the 400 is the provider's. The status is read from every frame, so
        // the decision to read the text is made on the frame the text comes from, whatever the order of the branches.
        var transport = new HttpRequestException("Connection refused (10.0.0.5:11434)");
        var answer = new InvalidOperationException("HTTP 400 (invalid_request_error: bad)\n\nthe provider's sentence");
        var wrapper = answerFirst ? new AggregateException(answer, transport) : new AggregateException(transport, answer);

        ProviderErrorTexts.Read(wrapper, ProviderSecretMask.Empty).ShouldBe("the provider's sentence");

        var invocation = ProviderInvocationException.UpstreamFailure(wrapper, "openai", ProviderSecretMask.Empty, recordText: true);
        var persisted = ProviderErrorTexts.Append(invocation.Message, invocation);

        invocation.ProviderErrorText.ShouldBe("the provider's sentence");
        persisted.ShouldNotContain("10.0.0.5");
        persisted.ShouldNotContain("One or more errors");
    }

    [Fact]
    public void A_mixed_wrapper_whose_answer_is_a_gateways_gives_no_text_and_never_the_address()
    {
        var wrapper = new AggregateException(
            new HttpRequestException("Connection refused (10.0.0.5:11434)"),
            new InvalidOperationException("HTTP 502 (: )\n\nupstream connect error: 10.0.0.7:8080"));

        ProviderErrorTexts.Read(wrapper, ProviderSecretMask.Empty).ShouldBeNull();
        ProviderInvocationException.UpstreamFailure(wrapper, "openai", ProviderSecretMask.Empty, recordText: true).ProviderErrorText.ShouldBeNull();
    }

    [Fact]
    public void A_wrapper_of_transport_failures_alone_gives_no_text_even_though_its_own_message_quotes_every_branch()
    {
        var wrapper = new AggregateException(
            new HttpRequestException("Connection refused (10.0.0.5:11434)"),
            new HttpRequestException("Connection refused (10.0.0.6:11434)"));

        ProviderErrorTexts.Read(wrapper, ProviderSecretMask.Empty).ShouldBeNull();
    }

    [Fact]
    public void The_text_is_read_from_the_frame_that_has_the_status_when_a_wrapper_has_none()
        => ProviderErrorTexts.Read(
                new InvalidOperationException("The call failed.", new InvalidOperationException("HTTP 404 (not_found)\n\nthe model does not exist")),
                ProviderSecretMask.Empty)
            .ShouldBe("the model does not exist");

    [Fact]
    public void A_failure_whose_message_cannot_be_read_gives_no_text_and_does_not_fail_the_call()
        => ProviderErrorTexts.Read(new UnreadableMessageException(), ProviderSecretMask.Empty).ShouldBeNull();

    [Fact]
    public void A_message_with_the_text_appended_carries_it_after_the_marker_and_gives_back_the_sentence_without_it()
    {
        var failure = Failure(recordText: true, "no good: reasoning effort 'minimal' is unsupported");
        var sentence = failure.Message;

        var persisted = ProviderErrorTexts.Append(sentence, failure);

        persisted.ShouldBe($"{sentence} Provider said: \"no good: reasoning effort 'minimal' is unsupported\"");
        ProviderErrorTexts.Without(persisted).ShouldBe(sentence);
    }

    [Fact]
    public void A_failure_that_carries_no_text_leaves_the_message_as_it_is()
    {
        var failure = Failure(recordText: false, "no good");

        failure.ProviderErrorText.ShouldBeNull();
        ProviderErrorTexts.Append(failure.Message, failure).ShouldBe(failure.Message);
        ProviderErrorTexts.Append("anything", new InvalidOperationException("not a provider failure")).ShouldBe("anything");
    }

    [Fact]
    public void The_text_of_the_provider_can_hold_the_marker_and_a_quote_and_the_sentence_is_still_found()
    {
        var failure = Failure(recordText: true, "said \"x\" and Provider said: \"y\"");

        ProviderErrorTexts.Without(ProviderErrorTexts.Append(failure.Message, failure)).ShouldBe(failure.Message);
    }

    [Theory]
    [InlineData("Agent 'a' refused the input. Provider said: \"x\"")]
    [InlineData("Step refused. Provider said: \"quoted\"")]
    [InlineData("The model provider request failed. Provider: 'openai', fault: 'X' (HTTP 400) and more. Provider said: \"x\"")]
    public void A_message_that_is_not_the_providers_sentence_keeps_the_marker_and_what_follows(string message)
        => ProviderErrorTexts.Without(message).ShouldBe(message);

    [Theory]
    [InlineData("openai", "ClientResultException", 400)]
    [InlineData("openai", "ClientResultException", null)]
    [InlineData("it's 'quoted'", "Fault", 429)]
    [InlineData("has Provider said: \"x\" in it", "Fault", 500)]
    public void A_sentence_the_normalizer_writes_takes_the_text_and_gives_it_back(string provider, string fault, int? status)
    {
        var sentence = ProviderFailureNormalizer.DescribeUpstreamFailure(provider, fault, status);
        var failure = Failure(recordText: true, "the model is gone");

        ProviderErrorTexts.IsProviderSentence(sentence).ShouldBeTrue();
        ProviderErrorTexts.Without(ProviderErrorTexts.Append(sentence, failure)).ShouldBe(sentence);
    }

    [Fact]
    public void A_message_that_is_not_the_providers_sentence_gets_no_text_so_no_reader_can_miss_it()
    {
        var failure = Failure(recordText: true, "the model is gone");

        ProviderErrorTexts.Append("Step refused.", failure).ShouldBe("Step refused.");
    }

    [Theory]
    [InlineData("The model provider request failed. Provider: 'openai', fault: 'ClientResultException' (HTTP 400).")]
    [InlineData("Something else entirely, with \"quotes\" in it.")]
    [InlineData("")]
    public void A_message_without_the_marker_is_given_back_unchanged(string message)
        => ProviderErrorTexts.Without(message).ShouldBe(message);

    [Fact]
    public void The_fingerprint_does_not_read_the_text_so_one_fault_is_one_cluster_whatever_the_provider_quotes()
    {
        var plain = Failure(recordText: false, "request req_aaa111 was rejected");
        var first = Failure(recordText: true, "request req_aaa111 was rejected");
        var second = Failure(recordText: true, "request req_bbb222 was rejected, 3 retries left");

        var baseline = ErrorFingerprint.Compute(plain.Message);

        ErrorFingerprint.Compute(ProviderErrorTexts.Append(first.Message, first)).ShouldBe(baseline);
        ErrorFingerprint.Compute(ProviderErrorTexts.Append(second.Message, second)).ShouldBe(baseline);
        RunErrorFingerprint.Compute(ProviderErrorTexts.Append(second.Message, second)).ShouldBe(baseline);
    }

    [Theory]
    [InlineData(null, RunErrorClass.ProviderError)]
    [InlineData(429, RunErrorClass.RateLimited)]
    public void The_class_is_read_from_the_sentence_and_not_from_what_the_provider_quotes(int? status, RunErrorClass expected)
    {
        // The quoted words say "timeout" and "429": either would move a plain message to another class.
        var failure = Failure(recordText: true, "the request timed out after 429 tokens; timeout", status: status);
        var error = new RunError
        {
            Type = TraconErrorTypes.UpstreamError,
            Message = ProviderErrorTexts.Append(failure.Message, failure),
        };

        new DefaultRunErrorClassifier().Classify(error).Class.ShouldBe(expected);
    }

    [Fact]
    public void Only_an_answer_the_provider_gave_is_given_text_and_only_when_the_host_asked()
    {
        var answer = new InvalidOperationException("HTTP 400 (invalid_request_error: bad)\n\nthe provider's sentence");

        ProviderInvocationException.UpstreamFailure(answer, "openai", ProviderSecretMask.Empty, recordText: true)
            .ProviderErrorText.ShouldBe("the provider's sentence");
        ProviderInvocationException.UpstreamFailure(answer, "openai", ProviderSecretMask.Empty)
            .ProviderErrorText.ShouldBeNull();
        ProviderInvocationException.UpstreamFailure(answer, "openai", ProviderSecretMask.Empty, recordText: true)
            .ForDecision().ProviderErrorText.ShouldBe("the provider's sentence");
    }

    [Fact]
    public void The_failures_an_adapter_builds_itself_carry_no_text_whatever_the_setting_says()
    {
        ProviderInvocationException.FromTransport("openai", "The connection was refused.", new HttpRequestException("refused"))
            .ProviderErrorText.ShouldBeNull();
        ProviderInvocationException.FromResponse("elevenlabs", 400, "The voice request was refused.", providerErrorCode: null)
            .ProviderErrorText.ShouldBeNull();
    }

    [Theory]
    [InlineData("Connection refused (10.0.0.5:11434)")]
    [InlineData("nodename nor servname provided, or not known (llm.internal.invalid:8443)")]
    [InlineData("No such host is known. (llm.internal.invalid:8443)")]
    [InlineData("The SSL connection could not be established, see inner exception.")]
    [InlineData("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.")]
    public void A_failure_that_got_no_answer_carries_no_text_because_the_http_clients_words_name_the_address(string message)
    {
        // What the HTTP client says about a call that never got an answer names the address the call went to, and none of it is
        // a sentence of the provider's.
        foreach (var failure in new Exception[]
        {
            new HttpRequestException(message),
            new AggregateException(new HttpRequestException(message)),
            new TimeoutException(message),
        })
        {
            var invocation = ProviderInvocationException.UpstreamFailure(failure, "openai", ProviderSecretMask.Empty, recordText: true);

            invocation.StatusCode.ShouldBeNull();
            invocation.ProviderErrorText.ShouldBeNull($"{failure.GetType().Name}: {message}");
        }
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(429)]
    public void A_4xx_answer_of_the_provider_carries_its_sentence(int status)
        => ProviderInvocationException.UpstreamFailure(
                new InvalidOperationException($"HTTP {status} (error: some_code)\n\nthe provider's sentence"),
                "openai",
                ProviderSecretMask.Empty,
                recordText: true)
            .ProviderErrorText.ShouldBe("the provider's sentence");

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public void A_5xx_answer_carries_no_text_because_a_gateway_or_a_proxy_writes_it_and_names_what_it_could_not_reach(int status)
    {
        var gateway = new InvalidOperationException(
            $"HTTP {status} (upstream_error: )\n\nupstream connect error or disconnect/reset before headers. reset reason: connection failure, transport failure reason: delayed connect error: upstream 10.0.0.7:8080");

        var invocation = ProviderInvocationException.UpstreamFailure(gateway, "openai", ProviderSecretMask.Empty, recordText: true);

        invocation.StatusCode.ShouldBe(status);
        invocation.ProviderErrorText.ShouldBeNull();
        ProviderErrorTexts.Append(invocation.Message, invocation).ShouldBe(invocation.Message);
        ProviderErrorTexts.Append(invocation.Message, invocation).ShouldNotContain("10.0.0.7");
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(407)]
    public void A_refusal_of_the_callers_identity_carries_no_text_because_it_can_quote_part_of_the_key(int status)
    {
        // The OpenAI client library writes the first eight and the last four characters of a refused key; the mask replaces
        // the whole value only, so a part of it survives.
        var refusal = new InvalidOperationException(
            $"HTTP {status} (invalid_request_error: invalid_api_key)\n\nIncorrect API key provided: sk-proj-********************************wxyz.");

        var invocation = ProviderInvocationException.UpstreamFailure(refusal, "openai", ProviderSecretMask.ForValue("sk-proj-0123456789abcdefghijklmnopqrwxyz"), recordText: true); // SYNTHETIC-CREDENTIAL

        invocation.StatusCode.ShouldBe(status);
        invocation.ProviderErrorText.ShouldBeNull();
        ProviderErrorTexts.Append(invocation.Message, invocation).ShouldBe(invocation.Message);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(200, false)]
    [InlineData(399, false)]
    [InlineData(400, true)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(407, false)]
    [InlineData(404, true)]
    [InlineData(429, true)]
    [InlineData(499, true)]
    [InlineData(500, false)]
    [InlineData(502, false)]
    public void The_status_decides_whether_the_words_of_a_failure_may_be_read(int? status, bool expected)
        => ProviderErrorTexts.IsReadable(status).ShouldBe(expected);

    [Fact]
    public void The_exceptions_message_never_carries_the_providers_words()
    {
        var failure = Failure(recordText: true, "a sentence only the provider wrote");

        failure.ProviderErrorText.ShouldBe("a sentence only the provider wrote");
        failure.Message.ShouldNotContain("only the provider wrote");
    }

    private static ProviderInvocationException Failure(bool recordText, string providerSentence, int? status = null)
        => ProviderInvocationException.UpstreamFailure(
            new InvalidOperationException(
                status is { } code ? $"HTTP {code} (invalid_request_error: bad)\n\n{providerSentence}" : $"HTTP 400 (invalid_request_error: bad)\n\n{providerSentence}"),
            "openai",
            ProviderSecretMask.Empty,
            recordText);

    private sealed class UnreadableMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("the message cannot be read");
    }
}
