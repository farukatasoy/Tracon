using System.Net;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Guards;

/// <summary>What the pipeline turns a guard's own exception into, and what it lets through unchanged.</summary>
public sealed class ContentGuardFailureWrappingTests
{
    private const string Secret = "private words the guard was reading";

    [Fact]
    public async Task A_guards_own_exception_becomes_a_guard_failure_without_its_words()
    {
        var own = new InvalidOperationException($"could not parse: {Secret}", new FormatException(Secret));
        own.Data["read"] = Secret;
        var pipeline = TestData.ContentGuards(guards: Throwing(own));

        var failure = await Should.ThrowAsync<TraconContentGuardException>(
            async () => await InspectAsync(pipeline, TestContext.Current.CancellationToken));

        failure.ErrorType.ShouldBe("content_guard_failed");
        failure.GuardName.ShouldBe("stub");
        failure.Message.ShouldContain("'stub'");
        failure.Message.ShouldNotContain(Secret);

        // A writer that walks the chain finds a stand-in with the type, and none of the words or data below it.
        var standIn = failure.InnerException.ShouldNotBeNull();
        standIn.Message.ShouldContain(typeof(InvalidOperationException).FullName!);
        standIn.InnerException.ShouldBeNull();
        standIn.Data.Count.ShouldBe(0);
        failure.ToString().ShouldContain(typeof(FormatException).FullName!);
        failure.ToString().ShouldNotContain(Secret);

        // Tracon's own decisions read what the guard threw.
        ProviderFailureGraph.Children(failure).ShouldHaveSingleItem().ShouldBeSameAs(own);
    }

    [Theory]
    [InlineData("The 'stub' content guard could not inspect the content: text:analyze returned HTTP 503.", true)]
    [InlineData("The model provider did not answer.", false)]
    public async Task The_text_of_a_Tracon_exception_stays_and_the_guard_is_named_once(string ownText, bool namesTheGuard)
    {
        var pipeline = TestData.ContentGuards(guards: Throwing(new TraconException(ownText)));

        var failure = await Should.ThrowAsync<TraconContentGuardException>(
            async () => await InspectAsync(pipeline, TestContext.Current.CancellationToken));

        failure.Message.ShouldContain(ownText);
        failure.Message.ShouldBe(namesTheGuard ? ownText : $"The 'stub' content guard could not inspect the content: {ownText}");
    }

    [Fact]
    public async Task The_retry_decisions_read_the_status_of_what_the_guard_threw()
    {
        // The stand-in on InnerException carries no status: a decision that read it would repeat a refused key.
        var pipeline = TestData.ContentGuards(
            guards: Throwing(new HttpRequestException("refused", inner: null, HttpStatusCode.Unauthorized)));

        var failure = await Should.ThrowAsync<TraconContentGuardException>(
            async () => await InspectAsync(pipeline, TestContext.Current.CancellationToken));

        ProviderHttpStatus.IsPermanentFailure(failure).ShouldBeTrue();
    }

    [Fact]
    public async Task The_callers_own_cancellation_passes_through()
    {
        using var cancellation = new CancellationTokenSource();
        var guard = new StubContentGuard(context =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        var pipeline = TestData.ContentGuards(guards: guard);

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await InspectAsync(pipeline, cancellation.Token));
    }

    [Fact]
    public async Task A_cancellation_nobody_asked_for_is_the_guards_own_failure()
    {
        var pipeline = TestData.ContentGuards(guards: Throwing(new TaskCanceledException()));

        await Should.ThrowAsync<TraconContentGuardException>(
            async () => await InspectAsync(pipeline, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_read_before_the_run_record_wraps_the_same_way()
    {
        var pipeline = TestData.ContentGuards(guards: Throwing(new HttpRequestException(Secret)));

        var failure = await Should.ThrowAsync<TraconContentGuardException>(
            async () => await pipeline.PreviewAsync(
                ContentGuardDirection.Input, "text", ContentGuardSource.UserMessage, toolName: null, modelId: null,
                TestContext.Current.CancellationToken));

        failure.Message.ShouldNotContain(Secret);
    }

    private static StubContentGuard Throwing(Exception exception) => new(_ => throw exception);

    private static ValueTask<string?> InspectAsync(ContentGuardPipeline pipeline, CancellationToken cancellationToken)
        => pipeline.InspectAsync(
            ContentGuardDirection.Input, "text", ContentGuardSource.UserMessage, toolName: null, modelId: null,
            cancellationToken);
}
