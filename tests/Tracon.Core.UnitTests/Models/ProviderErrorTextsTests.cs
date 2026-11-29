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

        var text = ProviderErrorTexts.Read(new InvalidOperationException(message), ProviderSecretMask.ForValue(Key)).ShouldNotBeNull();

        text.ShouldNotContain("sk-li");
        text.ShouldNotContain(Key);
        text.Length.ShouldBeLessThanOrEqualTo(ProviderErrorTexts.MaxLength);
    }

    [Fact]
    public void Line_breaks_and_control_characters_become_single_spaces()
    {
        var text = ProviderErrorTexts.Read(
            new InvalidOperationException("first line\r\n\r\nsecond\tline\u0007\u001b[31m and" + (char)0x2028 + "more"),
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

        var text = ProviderErrorTexts.Read(new InvalidOperationException(message), ProviderSecretMask.Empty).ShouldNotBeNull();

        text.Length.ShouldBeLessThanOrEqualTo(ProviderErrorTexts.MaxLength);
        text.ShouldBe(new string('b', ProviderErrorTexts.MaxLength - 1));
        char.IsHighSurrogate(text[^1]).ShouldBeFalse();
    }

    [Theory]
    [InlineData("HTTP 400 (invalid_request_error: invalid_value)\n\nthinking level minimal is not supported", "thinking level minimal is not supported")]
    [InlineData("HTTP 400 (: content_filter)\n\nThe prompt was refused.", "The prompt was refused.")]
    [InlineData("Service request failed.\nStatus: 400 (Bad Request)\n\nContent:\n{\"error\":\"nope\"}", "Content: {\"error\":\"nope\"}")]
    [InlineData("thinking level minimal is not supported", "thinking level minimal is not supported")]
    public void The_sdks_own_header_line_is_left_out_because_the_status_and_the_code_already_say_it(string message, string expected)
        => ProviderErrorTexts.Read(new InvalidOperationException(message), ProviderSecretMask.Empty).ShouldBe(expected);

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("HTTP 400 (server_error: )")]
    [InlineData("Service request failed.\nStatus: 400 (Bad Request)\n")]
    public void A_message_with_nothing_of_the_providers_gives_no_text(string message)
        => ProviderErrorTexts.Read(new InvalidOperationException(message), ProviderSecretMask.Empty).ShouldBeNull();

    [Fact]
    public void The_text_comes_from_the_first_failure_of_a_wrapper_the_sdks_retry_pipeline_adds()
        => ProviderErrorTexts.Read(
                new AggregateException(new InvalidOperationException("the model is gone"), new TimeoutException("later")),
                ProviderSecretMask.Empty)
            .ShouldBe("the model is gone");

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
    public void Only_a_failure_the_provider_client_threw_is_given_text()
    {
        var foreign = new InvalidOperationException("HTTP 400 (invalid_request_error: bad)\n\nthe provider's sentence");

        ProviderInvocationException.UpstreamFailure(foreign, "openai", ProviderSecretMask.Empty, recordText: true)
            .ProviderErrorText.ShouldBe("the provider's sentence");
        ProviderInvocationException.UpstreamFailure(foreign, "openai", ProviderSecretMask.Empty)
            .ProviderErrorText.ShouldBeNull();
        ProviderInvocationException.FromTransport("openai", "The connection was refused.", new HttpRequestException("refused"))
            .ProviderErrorText.ShouldBeNull();
        ProviderInvocationException.UpstreamFailure(foreign, "openai", ProviderSecretMask.Empty, recordText: true)
            .ForDecision().ProviderErrorText.ShouldBe("the provider's sentence");
    }

    [Fact]
    public void The_exceptions_own_message_and_text_never_carry_the_providers_words()
    {
        var failure = Failure(recordText: true, "a sentence only the provider wrote");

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
