namespace Tracon.Core.UnitTests.Diagnostics;

/// <summary>
/// The shared rule every persistence/response sink
/// routes a caught exception through before writing it.
/// </summary>
public sealed class SafeErrorTextTests
{
    [Fact]
    public void An_TraconException_own_message_is_preserved()
    {
        var exception = new TraconContentBlockedException("The request was blocked by the 'pii' guard.");

        SafeErrorText.ForPersistence(exception, "abc12345").ShouldBe(exception.Message);
    }

    [Fact]
    public void A_foreign_exceptions_own_message_never_appears()
    {
        const string ProviderSecret = "https://internal-provider.local:8443/v1/chat?key=sk-abc123";

        var text = SafeErrorText.ForPersistence(new HttpRequestException(ProviderSecret), "abc12345");

        text.ShouldNotContain(ProviderSecret);
        text.ShouldBe("An internal error occurred. (ref: abc12345)");
    }

    [Fact]
    public void A_foreign_exceptions_type_name_never_appears()
    {
        // A driver's type names the database behind the installation.
        var text = SafeErrorText.ForPersistence(new NpgsqlLikeException(), "abc12345");

        text.ShouldNotContain(nameof(NpgsqlLikeException), Case.Insensitive);
        text.ShouldNotContain("Exception", Case.Sensitive);
        SafeErrorText.IsInternal(text).ShouldBeTrue();
    }

    [Fact]
    public void The_code_of_a_Tracon_exception_is_its_error_type_and_any_other_is_internal_error()
    {
        SafeErrorText.CodeOf(new TraconContentBlockedException("blocked")).ShouldBe(TraconErrorTypes.ContentBlocked);
        SafeErrorText.CodeOf(new NpgsqlLikeException()).ShouldBe(TraconErrorTypes.InternalError);
    }

    [Fact]
    public void A_Tracon_exceptions_message_is_not_the_internal_text()
        => SafeErrorText.IsInternal(new TraconContentBlockedException("blocked").Message).ShouldBeFalse();

    [Fact]
    public void The_correlation_id_passed_in_is_embedded_in_the_safe_text()
    {
        var text = SafeErrorText.ForPersistence(new InvalidOperationException("boom"), "cafe1234");

        text.ShouldContain("cafe1234");
    }

    [Fact]
    public void A_bare_OperationCanceledException_is_treated_like_any_other_foreign_exception()
    {
        // SafeErrorText itself makes no special case for cancellation - every call site
        // already filters OperationCanceledException out before reaching here.
        var text = SafeErrorText.ForPersistence(new OperationCanceledException("cancelled by caller"), "abc12345");

        text.ShouldNotContain("cancelled by caller");
        text.ShouldNotContain(nameof(OperationCanceledException));
    }

    [Fact]
    public void NewCorrelationId_returns_a_non_empty_value()
        => SafeErrorText.NewCorrelationId().ShouldNotBeNullOrWhiteSpace();

    [Fact]
    public void NewCorrelationId_does_not_repeat_across_consecutive_calls()
    {
        var first = SafeErrorText.NewCorrelationId();
        var second = SafeErrorText.NewCorrelationId();

        string.Equals(first, second, StringComparison.Ordinal).ShouldBeFalse();
    }

    private sealed class NpgsqlLikeException() : Exception("23505: duplicate key value violates unique constraint");
}
