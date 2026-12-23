using System.Text.RegularExpressions;

namespace Tracon;

/// <summary>
/// Tracon's built-in error classifier.
/// </summary>
/// <remarks>
/// <para>
/// First tries an exact match on the error's <strong>stable identity</strong>
/// (<see cref="RunError.Type"/>); this maps both the value written by
/// <see cref="TraconException"/> subtypes (for example: <c>content_filtered</c>)
/// and the old fully-qualified type name written before that value was added
/// (for example: <c>Tracon.TraconCompilationException</c>) to the SAME
/// class — past records join the new taxonomy without breaking.
/// </para>
/// <para>
/// If there is no exact match, it falls back to pattern matching on the
/// message and the type name. An error that matches no rule becomes
/// <see cref="RunErrorClass.Unknown"/> — it is <strong>never guessed</strong>.
/// </para>
/// <para>
/// Called only on the error path (see <see cref="IRunErrorClassifier"/>); the
/// patterns are written with the source generator (<c>GeneratedRegex</c>) so
/// as not to allocate on the hot path.
/// </para>
/// <para>
/// Public, and safe to construct directly: it carries no dependencies, so a
/// consumer's own <see cref="IRunErrorClassifier"/> can compose it — try an
/// SDK-specific rule first, then fall back to
/// <c>builtIn.Classify(runError)</c> — without going through DI.
/// </para>
/// </remarks>
public sealed partial class DefaultRunErrorClassifier : IRunErrorClassifier
{
    /// <summary>Creates a new instance of Tracon's built-in error classifier.</summary>
    public DefaultRunErrorClassifier()
    {
    }

    private static readonly Dictionary<string, RunErrorClass> StableIdentities = new(StringComparer.Ordinal)
    {
        [TraconContentFilteredException.ContentFilteredErrorType] = RunErrorClass.ContentFiltered,
        [TraconContentBlockedException.ContentBlockedErrorType] = RunErrorClass.ContentBlocked,

        // A guard that could not inspect the content. Its message can name the status its service answered with,
        // which the patterns below would read as a model provider's.
        [TraconContentGuardException.ContentGuardFailedErrorType] = RunErrorClass.ContentGuardFailed,
        [TraconCompilationException.CompilationFailedErrorType] = RunErrorClass.CompilationFailed,
        ["Tracon.TraconCompilationException"] = RunErrorClass.CompilationFailed,
        [TraconProviderUnavailableException.ProviderUnavailableErrorType] = RunErrorClass.ProviderUnavailable,
        ["Tracon.TraconProviderUnavailableException"] = RunErrorClass.ProviderUnavailable,
        [TraconToolTimeoutException.ToolTimeoutErrorType] = RunErrorClass.ToolTimeout,
        [TraconChildRunTimeoutException.ChildRunTimeoutErrorType] = RunErrorClass.Timeout,
        [TraconWorkflowFunctionTimeoutException.WorkflowFunctionTimeoutErrorType] = RunErrorClass.Timeout,

        // A run its job stopped at the job's time limit: a deadline, like
        // the run's own, never a provider fault.
        [JobAttemptSignals.MaxDurationExceededRunErrorType] = RunErrorClass.Timeout,

        // A workflow run its host stopping or a lost lease cut short: the class the recovery writes
        // when it closes such a run, so both ends of an interruption sit in the same bucket.
        [TraconErrorTypes.Interrupted] = RunErrorClass.Infrastructure,

        // A workflow run closed because the human request it waited on expired:
        // the deadline an operator set for an answer, not a fault of the workflow.
        [WorkflowRequestExpiry.ErrorType] = RunErrorClass.Timeout,
        [TraconRunBudgetExceededException.RunBudgetExceededErrorType] = RunErrorClass.QuotaExceeded,

        // A Handoff workflow run that went past MaxHandoffs: a limit the definition sets on the run,
        // so a dashboard that watches the run limits sees it with the budget and the quota.
        [TraconErrorTypes.HandoffLimitExceeded] = RunErrorClass.QuotaExceeded,

        // A tenant's quota refused work inside a tree that was already running: the
        // class an operator filters on is the same as the door's 429, the remedy is the tenant's.
        [TraconTenantQuotaExceededException.TenantQuotaExceededErrorType] = RunErrorClass.QuotaExceeded,
        [TraconStructuredResponseException.StructuredResponseInvalidErrorType] = RunErrorClass.StructuredResponseInvalid,

        // A response asked for input Tracon cannot carry. Its text names the content type and the request, which the
        // client or the extension chose, so only the identity may classify it.
        [TraconInputRequestException.InputRequestUnsupportedErrorType] = RunErrorClass.InputRequestUnsupported,
        [TraconLoopUnsatisfiedException.LoopUnsatisfiedErrorType] = RunErrorClass.LoopUnsatisfied,
        [TraconOutputTruncatedException.OutputTruncatedErrorType] = RunErrorClass.OutputTruncated,

        // 🚨 The identity the normalizer stamps on EVERY foreign provider
        // failure. Without this entry it matched nothing: the normalizer
        // replaces the SDK's exception with a TraconException carrying a fixed
        // message, so neither the type patterns nor the message patterns below
        // could ever see the provider's own text. Measured on a real OpenAI 404
        // and a real OpenRouter 402 — both recorded as Unknown, which is the
        // one bucket the taxonomy exists to avoid.
        [ProviderFailureNormalizer.UpstreamErrorType] = RunErrorClass.ProviderError,

        // Not a provider fault: the tenant's provider rules refused the call
        // before it left the process. Its text names the tenant and the
        // allowed providers, the operator's own words, so only the identity may
        // classify it: a name with "timeout" in it made the refusal a timeout and
        // a workflow node retried it. The CLR name is what rows written before
        // the identity carry. The model path refused a tenant credential its
        // provider cannot take with provider_credential_unsupported, filed under
        // CompilationFailed; it throws the same refusal now, and the old identity
        // keeps a row an older build wrote in the same class.
        [TraconTenantProviderRefusedException.TenantProviderRefusedErrorType] = RunErrorClass.TenantProviderRefused,
        ["Tracon.TenantProviderRefusedException"] = RunErrorClass.TenantProviderRefused,
        [ProviderFailureNormalizer.CredentialUnsupportedErrorType] = RunErrorClass.TenantProviderRefused,

        // Supplied parameter values the agent's schema refuses. The text names the caller's own parameters, so
        // only the identity may classify it: a parameter called "timeout" would read as a timeout, and a workflow
        // node would retry a refusal that can never succeed. Unknown is the honest class: it is the caller's input,
        // not a provider, tool or limit.
        [TraconParameterException.InvalidParametersErrorType] = RunErrorClass.Unknown,

        // A file of the turn the model's API cannot carry: the caller's input as well. Its text names the media type the
        // caller chose, so only the identity may classify it.
        [TraconAttachmentUnsupportedException.AttachmentUnsupportedErrorType] = RunErrorClass.Unknown,
    };

    /// <inheritdoc />
    public RunErrorClassification Classify(RunError runError)
    {
        ArgumentNullException.ThrowIfNull(runError);

        return new RunErrorClassification
        {
            Class = ClassifyCore(runError),
            Fingerprint = ErrorFingerprint.Compute(FingerprintText(runError)),
        };
    }

    /// <summary>The text an error is clustered by.</summary>
    /// <remarks>
    /// A foreign exception's message is the same fixed sentence for every failure (<see cref="SafeErrorText"/>), so on
    /// its own it would put every foreign failure in one cluster. Its recorded type, which the operator's run row keeps,
    /// tells them apart again.
    /// </remarks>
    private static string FingerprintText(RunError runError)
        => SafeErrorText.IsInternal(runError.Message) ? $"{runError.Type}: {runError.Message}" : runError.Message;

    /// <summary>The error type a plain <see cref="TraconException"/> records: its full name, with no identity of its own.</summary>
    private static readonly string PlainTraconExceptionType = typeof(TraconException).FullName!;

    private static RunErrorClass ClassifyCore(RunError runError)
    {
        if (StableIdentities.TryGetValue(runError.Type, out var stable))
        {
            // 🚨 Two narrowings, and only these two. ProviderError is what a
            // normalized provider failure means in general, but a provider that
            // never ANSWERED is the distinction this class exists to keep:
            // it drives retry and alerting differently from a provider that
            // answered with an error. The normalizer names the foreign fault type
            // in the message it builds, so that one fact is readable here
            // without the provider's own text. The second: a provider that
            // answered 429 is RateLimited, the class that exists for exactly that
            // status; the status is the suffix the same sentence ends with.
            //
            // 🚨 Measured live, not reasoned (2026-09-19): a call against an
            // unroutable endpoint recorded ProviderError. The real SDK WRAPS its
            // timeout, so ShouldNormalize sees a foreign exception rather than
            // the OperationCanceledException it lets through, and the identity
            // below is matched before the message patterns ever run. Every
            // provider timeout in production took this path; only the in-process
            // fake, which throws TaskCanceledException directly, took the other.
            if (stable == RunErrorClass.ProviderError)
            {
                // Without the provider's words when the message carries them: the class is read from the sentence Tracon
                // wrote, and a rejected call that quotes "timeout" or "429" in its own text is neither.
                var sentence = ProviderErrorTexts.Without(runError.Message);

                if (NormalizedTimeoutFaultPattern().IsMatch(sentence))
                {
                    return RunErrorClass.Timeout;
                }

                if (NormalizedRateLimitStatusPattern().IsMatch(sentence))
                {
                    return RunErrorClass.RateLimited;
                }
            }

            return stable;
        }

        // 🚨 The patterns below run on the exception's TYPE NAME and MESSAGE as
        // text, and a normalized provider failure reaches them with neither:
        // its identity is matched above instead. They still carry every foreign
        // exception that fails OUTSIDE the model-call boundary, where nothing
        // normalized it — that is the traffic they were measured against.
        //
        // 🚨 The timeout check runs BEFORE the cancelled-type check, and the
        // order is the whole point. TaskCanceledException is what HttpClient
        // raises on its own request timeout, so the TYPE alone cannot separate
        // "the caller pressed stop" from "the provider never answered"; the
        // message can, and a genuine cancellation's message ("A task was
        // canceled.") does not match the timeout pattern. Reversed, every
        // provider timeout was filed as Canceled and disappeared from the
        // failure dashboards.
        //
        // 🚨 The words "timed out" and "rate limit" are NOT read from a message Tracon wrote itself. A plain
        // TraconException has no stable identity (the ones that mean a timeout or a rate limit have), and its
        // message names whatever the failure is about: "Agent 'timeout-bot' has no persistent definition" read as a
        // timeout, and a workflow node's retry policy treats a timeout as worth another try, so a refusal that can
        // never succeed was retried. The type decides for such an error; its message can still say quota or tool.
        var ownMessage = string.Equals(runError.Type, PlainTraconExceptionType, StringComparison.Ordinal);

        if (TimeoutPattern().IsMatch(runError.Type) || (!ownMessage && TimeoutPattern().IsMatch(runError.Message)))
        {
            return RunErrorClass.Timeout;
        }

        if (CanceledTypePattern().IsMatch(runError.Type))
        {
            return RunErrorClass.Canceled;
        }

        if ((!ownMessage && RateLimitPattern().IsMatch(runError.Message)) || RateLimitPattern().IsMatch(runError.Type))
        {
            return RunErrorClass.RateLimited;
        }

        if (QuotaPattern().IsMatch(runError.Message))
        {
            return RunErrorClass.QuotaExceeded;
        }

        if (ToolErrorPattern().IsMatch(runError.Message))
        {
            return RunErrorClass.ToolError;
        }

        if (ProviderErrorTypePattern().IsMatch(runError.Type) || ProviderErrorMessagePattern().IsMatch(runError.Message))
        {
            return RunErrorClass.ProviderError;
        }

        return RunErrorClass.Unknown;
    }

    [GeneratedRegex(
        @"(?:^|\.)(?:OperationCanceledException|TaskCanceledException)$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CanceledTypePattern();

    [GeneratedRegex(
        @"timeoutexception|\btimed?[\s_-]?out\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex TimeoutPattern();

    /// <summary>
    /// Matches the fault name a normalized provider failure carries when the
    /// provider never answered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read only from the text <c>ProviderFailureNormalizer.DescribeUpstreamFailure</c>
    /// builds, which is Tracon's own sentence — the provider's message never
    /// reaches it. Anchoring on <c>fault: '...'</c> is what keeps this from
    /// firing on a provider message that merely mentions a cancellation.
    /// </para>
    /// <para>
    /// A cancelled type name means a timeout here, which is the opposite of
    /// what it means in <see cref="CanceledTypePattern"/>. At the model-call
    /// boundary the normalizer lets an <c>OperationCanceledException</c>
    /// through untouched, so a caller's own stop never produces an
    /// <c>upstream_error</c> at all. A cancellation that reached this text was
    /// raised by the provider's HTTP stack against its own deadline.
    /// </para>
    /// </remarks>
    [GeneratedRegex(
        @"fault: '(?:timeout|TimeoutException|TaskCanceledException|OperationCanceledException)'",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NormalizedTimeoutFaultPattern();

    /// <summary>
    /// Matches the 429 status a normalized provider failure ends with
    /// (<c>ProviderFailureNormalizer.DescribeUpstreamFailure</c>: "... (HTTP 429).").
    /// </summary>
    /// <remarks>
    /// Anchored to the end of Tracon's own sentence, so a provider name with "429"
    /// in it does not match.
    /// </remarks>
    [GeneratedRegex(
        @"\(HTTP 429\)\.$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex NormalizedRateLimitStatusPattern();

    [GeneratedRegex(
        @"\b429\b|toomanyrequests|\brate[\s_-]?limit(?:ed|ing)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RateLimitPattern();

    [GeneratedRegex(@"\bquota\b|\bkota\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex QuotaPattern();

    [GeneratedRegex(@"\btool\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ToolErrorPattern();

    // 🚨 Measured (samples/Tracon.Api, a real OpenAI 404 response): the
    // official provider SDKs do NOT THROW HttpRequestException. OpenAI's
    // System.ClientModel-based client throws ClientResultException, and the
    // Azure SDKs throw RequestFailedException. The type pattern therefore also
    // covers SDK wrappers; the System.Net types (socket/IO) are only for
    // providers that use an HTTP client directly.
    //
    // 🚨 That measurement no longer describes the MODEL-CALL path. Since the
    // normalizer was added, a failure crossing that boundary arrives as
    // upstream_error and is matched by identity above — this pattern never sees
    // ClientResultException there any more. It still carries the same SDK types
    // when they escape somewhere the normalizer does not wrap, so it stays; the
    // claim that it is what catches a provider 404 does not.
    [GeneratedRegex(
        @"httprequestexception|socketexception|ioexception|clientresultexception|requestfailedexception|apiexception",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProviderErrorTypePattern();

    // Fallback signature: even if the type is not recognized, seeing "HTTP
    // 4xx"/"HTTP 5xx" in the message shows an HTTP error occurred on the
    // provider side (example: "HTTP 404 (invalid_request_error: model_not_found)").
    [GeneratedRegex(@"\bHTTP\s+[45]\d{2}\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProviderErrorMessagePattern();
}
