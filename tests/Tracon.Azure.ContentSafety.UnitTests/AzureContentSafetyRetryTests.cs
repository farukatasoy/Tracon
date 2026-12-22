using System.Net;
using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>What is sent again, how long the client waits, and what a last failure says. All on a manual clock.</summary>
public sealed class AzureContentSafetyRetryTests
{
    [Theory]
    [InlineData("Retry-After", "7", 7_000)]
    [InlineData("retry-after-ms", "1500", 1_500)]
    [InlineData("x-ms-retry-after-ms", "2500", 2_500)]
    public async Task The_service_says_how_long_to_wait(string header, string value, int milliseconds)
    {
        var answers = 0;
        using var harness = Harness(_ => ++answers == 1
            ? ScriptedHandler.Answer(HttpStatusCode.TooManyRequests, headers: (header, value))
            : ScriptedHandler.Ok(ScriptedHandler.Ratings()));

        var work = harness.Client.AnalyzeTextAsync("text", TestContext.Current.CancellationToken);
        await harness.Clock.AdvanceUntilAsync(work);

        answers.ShouldBe(2);
        harness.Clock.Steps.ShouldBe([TimeSpan.FromMilliseconds(milliseconds)]);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_failure_that_can_pass_is_sent_again_and_then_fails(HttpStatusCode status)
    {
        var handler = new ScriptedHandler(_ => ScriptedHandler.Answer(status, headers: ("x-ms-error-code", "ServerBusy")));
        using var harness = new GuardHarness(handler, options => options.RequestTimeout = TimeSpan.FromMinutes(5));

        var work = harness.Client.AnalyzeTextAsync("text", TestContext.Current.CancellationToken);
        var exception = await Should.ThrowAsync<TraconException>(() => harness.Clock.AdvanceUntilAsync(work));

        handler.Requests.Count.ShouldBe(3);
        harness.Clock.Steps.ShouldBe([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)]);
        exception.Message.ShouldBe(
            "The 'azure-content-safety' content guard could not inspect the content: text:analyze returned " +
            $"HTTP {(int)status} (ServerBusy) after 3 attempt(s). The content is not let through.");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Redirect)]
    public async Task A_failure_that_cannot_pass_is_not_sent_again(HttpStatusCode status)
    {
        var handler = new ScriptedHandler(_ => ScriptedHandler.Answer(status));
        using var harness = new GuardHarness(handler);

        await Should.ThrowAsync<TraconException>(
            () => harness.Client.AnalyzeTextAsync("text", TestContext.Current.CancellationToken));

        handler.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_delay_over_a_minute_is_not_obeyed()
    {
        var answers = 0;
        using var harness = Harness(_ => ++answers == 1
            ? ScriptedHandler.Answer(HttpStatusCode.TooManyRequests, headers: ("Retry-After", "3600"))
            : ScriptedHandler.Ok(ScriptedHandler.Ratings()));

        var work = harness.Client.AnalyzeTextAsync("text", TestContext.Current.CancellationToken);
        await harness.Clock.AdvanceUntilAsync(work);

        harness.Clock.Steps.ShouldBe([AzureContentSafetyClient.InitialBackoff]);
    }

    [Fact]
    public async Task A_request_with_no_answer_times_out_and_is_sent_again()
    {
        var answers = 0;
        var handler = new ScriptedHandler(async (request, token) =>
        {
            if (++answers == 1)
            {
                await Task.Delay(Timeout.Infinite, token); // delay: simulated
            }

            return ScriptedHandler.Ok(ScriptedHandler.Ratings());
        });
        using var harness = new GuardHarness(handler);

        var work = harness.Client.AnalyzeTextAsync("text", TestContext.Current.CancellationToken);
        await harness.Clock.AdvanceUntilAsync(work);

        answers.ShouldBe(2);
        harness.Clock.Steps.ShouldBe([harness.Options.RequestTimeout, AzureContentSafetyClient.InitialBackoff]);
    }

    [Fact]
    public async Task A_connection_that_fails_is_sent_again()
    {
        var answers = 0;
        using var harness = Harness(_ => ++answers == 1
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "refused host:443")
            : ScriptedHandler.Ok(ScriptedHandler.Ratings()));

        var work = harness.Client.AnalyzeTextAsync("text", TestContext.Current.CancellationToken);
        await harness.Clock.AdvanceUntilAsync(work);

        answers.ShouldBe(2);
    }

    [Fact]
    public async Task No_retries_means_one_try()
    {
        var handler = new ScriptedHandler(_ => ScriptedHandler.Answer(HttpStatusCode.ServiceUnavailable));
        using var harness = new GuardHarness(handler, options => options.MaxRetries = 0);

        await Should.ThrowAsync<TraconException>(
            () => harness.Client.AnalyzeTextAsync("text", TestContext.Current.CancellationToken));

        handler.Requests.ShouldHaveSingleItem();
    }

    private static GuardHarness Harness(Func<SentRequest, HttpResponseMessage> answer)
        => new(new ScriptedHandler(answer), options => options.RequestTimeout = TimeSpan.FromMinutes(5));
}
