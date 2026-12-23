using System.Net;

namespace Tracon.Core.UnitTests.Runs;

/// <summary>
/// Pins which failures <see cref="FinalFailure"/> calls final: the job worker, the
/// workflow node retry and the online evaluation all stop repeating on its answer.
/// </summary>
/// <remarks>
/// The negative rows matter as much as the positive ones. A failure wrongly called
/// final costs a job its retries for a fault the next attempt could clear.
/// </remarks>
public sealed class FinalFailureTests
{
    [Fact]
    public void A_content_guard_that_could_not_inspect_is_not_final()
    {
        // The guard's service answers again: the job runs the work once more.
        var failure = new TraconContentGuardException(
            "The 'azure-content-safety' content guard could not inspect the content: text:analyze returned HTTP 503.",
            new TraconException("text:analyze returned HTTP 503"));

        FinalFailure.IsFinal(failure).ShouldBeFalse();
    }

    [Fact]
    public void An_output_cut_off_at_its_limit_is_final()
    {
        FinalFailure.IsFinal(new TraconOutputTruncatedException("cut off")).ShouldBeTrue();
    }

    [Fact]
    public void A_tenant_refusal_is_final_even_when_wrapped()
    {
        var refusal = new TraconTenantProviderRefusedException("Tenant 'acme' is not allowed to call model provider 'openai'.");

        FinalFailure.IsFinal(refusal).ShouldBeTrue();
        FinalFailure.IsFinal(new InvalidOperationException("outer", refusal)).ShouldBeTrue();
        FinalFailure.IsFinal(new AggregateException(new TimeoutException("first"), refusal)).ShouldBeTrue();
    }

    [Fact]
    public void Parameter_values_the_schema_refuses_are_final()
    {
        // The same values go to the same schema on the next attempt, so a retry only repeats the refusal.
        var refusal = new TraconParameterException("The parameters are invalid.", [], ["extra"], []);

        FinalFailure.IsFinal(refusal).ShouldBeTrue();
        FinalFailure.IsFinal(new InvalidOperationException("outer", refusal)).ShouldBeTrue();
    }

    [Fact]
    public void An_input_request_Tracon_cannot_carry_is_final()
    {
        // The same client or extension puts the same request in the next answer.
        var refusal = new TraconInputRequestException("refused", "survey-1", "Survey");

        FinalFailure.IsFinal(refusal).ShouldBeTrue();
        FinalFailure.IsFinal(new InvalidOperationException("outer", refusal)).ShouldBeTrue();
    }

    [Fact]
    public void A_file_the_model_api_cannot_carry_is_final()
    {
        // The same file goes to the same API again.
        var refusal = new TraconAttachmentUnsupportedException("refused");

        FinalFailure.IsFinal(refusal).ShouldBeTrue();
        FinalFailure.IsFinal(new InvalidOperationException("outer", refusal)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public void A_normalized_provider_failure_with_a_permanent_4xx_is_final(HttpStatusCode status)
    {
        var failure = ProviderInvocationException.UpstreamFailure(
            new HttpRequestException("Response status code does not indicate success.", inner: null, status),
            "openai",
            ProviderSecretMask.Empty);

        FinalFailure.IsFinal(failure).ShouldBeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void A_normalized_provider_failure_the_provider_may_answer_differently_is_not_final(HttpStatusCode status)
    {
        var failure = ProviderInvocationException.UpstreamFailure(
            new HttpRequestException("Response status code does not indicate success.", inner: null, status),
            "openai",
            ProviderSecretMask.Empty);

        FinalFailure.IsFinal(failure).ShouldBeFalse();
    }

    [Fact]
    public void A_job_handlers_permanent_failure_is_not_a_same_answer_identity()
    {
        // Only the job worker reads it. A workflow node's retry and the online evaluation ask this question too, and a
        // consumer's rule that ends one job must not end their repeats.
        var failure = new JobPermanentFailureException("order.not-found");

        FinalFailure.IsFinal(failure).ShouldBeFalse();
        FinalFailure.IsFinal(new InvalidOperationException("outer", failure)).ShouldBeFalse();
    }

    /// <summary>
    /// A compilation failure is not final: it wraps a loop criterion factory that
    /// threw and any error the model registry raised while it built a client, and
    /// either can clear on the next attempt.
    /// </summary>
    [Fact]
    public void A_compilation_failure_is_not_final()
    {
        var failure = new TraconCompilationException(
            "Agent 'writer' could not be compiled: loop criterion 'aiJudge' could not be created.",
            new HttpRequestException("connection reset"));

        FinalFailure.IsFinal(failure).ShouldBeFalse();
    }

    /// <summary>
    /// A consumer's own exception keeps its retries, even with a 401 status: only a
    /// failure Tracon normalized at the model-call boundary is read for its status.
    /// </summary>
    [Fact]
    public void A_consumer_exception_that_tracon_did_not_normalize_is_not_final()
    {
        var failure = new HttpRequestException("token endpoint said no", inner: null, HttpStatusCode.Unauthorized);

        FinalFailure.IsFinal(failure).ShouldBeFalse();
    }

    /// <summary>The verdict never reads a message, only stable identities.</summary>
    [Fact]
    public void A_message_that_names_a_final_identity_is_not_final()
    {
        var failure = new InvalidOperationException(
            $"{TraconTenantProviderRefusedException.TenantProviderRefusedErrorType}: HTTP 401 output_truncated");

        FinalFailure.IsFinal(failure).ShouldBeFalse();
    }

    /// <summary>
    /// A store that did not answer reaches the callers of the agent catalog as it is (not wrapped as a source failure),
    /// and keeps the retries the wrapped failure had: the next attempt may find the store back.
    /// </summary>
    [Theory]
    [MemberData(nameof(StoreFailures))]
    public void A_store_failure_is_not_final(Exception failure)
    {
        StoreFailure.Is(failure).ShouldBeTrue();
        FinalFailure.IsFinal(failure).ShouldBeFalse();
    }

    public static TheoryData<Exception> StoreFailures => new()
    {
        new InjectedStoreException(),
        new TimeoutException("Timeout attempting to open the connection."),
        new InvalidOperationException("Timeout expired.  The timeout period elapsed prior to obtaining a connection from the pool."),
    };

    private sealed class InjectedStoreException : System.Data.Common.DbException
    {
        public InjectedStoreException()
            : base("injected")
        {
        }
    }
}
