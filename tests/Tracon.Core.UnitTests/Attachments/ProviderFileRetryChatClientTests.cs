using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon.Core.UnitTests.Attachments;

/// <summary>When a call that named a provider copy is sent again with the bytes, and when its failure stands.</summary>
public sealed class ProviderFileRetryChatClientTests
{
    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    public async Task A_refused_call_is_sent_once_more_with_the_bytes_and_the_copy_is_marked_stale(HttpStatusCode status, bool streaming)
    {
        var (fixture, message) = await NamedAsync();
        using var inner = new ScriptedFileChatClient { Fault = call => call == 1 ? Fault(status) : null };
        using var client = new ProviderFileRetryChatClient(inner);

        var text = await SendAsync(client, message, streaming);

        text.ShouldBe("answer");
        inner.Calls.Count.ShouldBe(2);
        inner.Calls[0][0].Contents.OfType<HostedFileContent>().ShouldHaveSingleItem();
        inner.Calls[1][0].Contents.OfType<DataContent>().ShouldHaveSingleItem().Data.Length.ShouldBe(200);
        inner.Calls[1][0].Contents.OfType<TextContent>().ShouldHaveSingleItem();
        (await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ProviderFileClaimOutcome.Claimed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_bytes_are_refused_too_the_first_failure_stands_and_the_copy_is_kept(bool streaming)
    {
        var (fixture, message) = await NamedAsync();
        using var inner = new ScriptedFileChatClient
        {
            Fault = call => Fault(HttpStatusCode.BadRequest, call == 1 ? "first" : "second"),
        };
        using var client = new ProviderFileRetryChatClient(inner);

        var failure = await Should.ThrowAsync<HttpRequestException>(() => SendAsync(client, message, streaming));

        failure.Message.ShouldStartWith("first");
        inner.Calls.Count.ShouldBe(2);
        (await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ProviderFileClaimOutcome.Ready);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_failure_the_file_cannot_cause_is_not_sent_again(HttpStatusCode status)
    {
        var (_, message) = await NamedAsync();
        using var inner = new ScriptedFileChatClient { Fault = _ => Fault(status) };
        using var client = new ProviderFileRetryChatClient(inner);

        await Should.ThrowAsync<HttpRequestException>(() => SendAsync(client, message, streaming: false));

        inner.Calls.ShouldHaveSingleItem();
    }

    /// <summary>A fallback or a retry above reacts to the failure of the call with the bytes, so it must reach them.</summary>
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    public async Task When_the_bytes_fail_with_a_transient_error_that_error_reaches_the_caller(HttpStatusCode status, bool streaming)
    {
        var (fixture, message) = await NamedAsync();
        using var inner = new ScriptedFileChatClient
        {
            Fault = call => call == 1 ? Fault(HttpStatusCode.BadRequest, "first") : Fault(status, "second"),
        };
        using var client = new ProviderFileRetryChatClient(inner);

        var failure = await Should.ThrowAsync<HttpRequestException>(() => SendAsync(client, message, streaming));

        failure.Message.ShouldStartWith("second");
        (await fixture.Files.ClaimAsync(fixture.Key(), TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
            .Outcome.ShouldBe(ProviderFileClaimOutcome.Ready, "A transient failure says nothing about the copy.");
    }

    [Fact]
    public async Task When_the_bytes_are_refused_too_the_second_failure_is_logged_without_the_providers_text()
    {
        var (_, message) = await NamedAsync();
        using var inner = new ScriptedFileChatClient
        {
            Fault = call => Fault(HttpStatusCode.BadRequest, call == 1 ? "first" : "provider-text"),
        };
        var logger = new ListLogger();
        using var client = new ProviderFileRetryChatClient(inner, logger: logger);

        await Should.ThrowAsync<HttpRequestException>(() => SendAsync(client, message, streaming: false));

        var warning = logger.Messages.ShouldHaveSingleItem();
        warning.ShouldContain(nameof(HttpRequestException));
        warning.ShouldContain("400");
        warning.ShouldNotContain("provider-text");
    }

    [Fact]
    public async Task A_stream_that_already_answered_is_not_sent_again()
    {
        var (_, message) = await NamedAsync();
        using var inner = new ScriptedFileChatClient { Fault = _ => Fault(HttpStatusCode.NotFound), AnswerBeforeFault = true };
        using var client = new ProviderFileRetryChatClient(inner);

        await Should.ThrowAsync<HttpRequestException>(() => SendAsync(client, message, streaming: true));

        inner.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_call_that_names_no_file_is_never_sent_again()
    {
        using var inner = new ScriptedFileChatClient { Fault = _ => Fault(HttpStatusCode.NotFound) };
        using var client = new ProviderFileRetryChatClient(inner);

        await Should.ThrowAsync<HttpRequestException>(
            () => SendAsync(client, new ChatMessage(ChatRole.User, "hello"), streaming: false));

        inner.Calls.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, ProviderRetryDecision.DoNotRetry, 2)]
    [InlineData(HttpStatusCode.NotFound, ProviderRetryDecision.Retry, 1)]
    public async Task The_hosts_retry_classifier_decides_first(HttpStatusCode status, ProviderRetryDecision decision, int calls)
    {
        var (_, message) = await NamedAsync();
        using var inner = new ScriptedFileChatClient { Fault = call => call == 1 ? Fault(status) : null };
        using var client = new ProviderFileRetryChatClient(inner, new FixedClassifier(decision));

        if (calls == 1)
        {
            await Should.ThrowAsync<HttpRequestException>(() => SendAsync(client, message, streaming: false));
        }
        else
        {
            await SendAsync(client, message, streaming: false);
        }

        inner.Calls.Count.ShouldBe(calls);
    }

    private static HttpRequestException Fault(HttpStatusCode status, string text = "refused")
        => new($"{text} HTTP {(int)status}", inner: null, status);

    private static async Task<(ProviderFileFixture Fixture, ChatMessage Message)> NamedAsync()
    {
        var fixture = await ProviderFileFixture.CreateAsync();
        var sent = await fixture.SendAsync(fixture.Resolver());
        sent[0].Contents.OfType<HostedFileContent>().ShouldHaveSingleItem();

        return (fixture, sent[0]);
    }

    private static async Task<string> SendAsync(ProviderFileRetryChatClient client, ChatMessage message, bool streaming)
    {
        var token = TestContext.Current.CancellationToken;

        return streaming
            ? (await client.GetStreamingResponseAsync([message], cancellationToken: token).ToChatResponseAsync(token)).Text
            : (await client.GetResponseAsync([message], cancellationToken: token)).Text;
    }

    private sealed class FixedClassifier(ProviderRetryDecision decision) : IProviderRetryClassifier
    {
        public ProviderRetryDecision Classify(Exception exception) => decision;
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception) + exception);
    }
}
