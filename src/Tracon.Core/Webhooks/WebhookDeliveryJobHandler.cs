using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Executes a single webhook delivery attempt (<see cref="JobHandlerKeys.WebhookDelivery"/>).
/// </summary>
/// <remarks>
/// <para>
/// Retrying is left to the queue: a failed attempt throws
/// <see cref="JobRetryException"/>, and the background worker puts the job
/// back with the ladder's delay. A second queue, a second lease, or a second
/// scheduler is not written.
/// </para>
/// <para>
/// The target address is validated <strong>again on every attempt</strong>.
/// A name that was valid at save time may resolve to a private address by
/// delivery time (DNS rebinding).
/// </para>
/// <para>
/// A delivery the recipient accepted is <strong>not sent again</strong> because
/// its result could not be written. The writes that follow a
/// <c>2xx</c> are tried again within one lease renewal interval
/// (<see cref="JobOutcomeWriteRetry"/>); one that still fails is logged with a
/// reference and the attempt ends normally. A delivery that is no longer
/// <see cref="WebhookDeliveryStatus.Pending"/> was settled by an earlier attempt
/// and is not attempted again: its item is reported and nothing is sent.
/// </para>
/// </remarks>
internal sealed class WebhookDeliveryJobHandler(
    IWebhookStore store,
    WebhookHttpClient httpClient,
    IOptionsMonitor<TraconWebhookOptions> optionsMonitor,
    IOptions<TraconOptions> coreOptions,
    IConfiguration? configuration = null,
    TimeProvider? timeProvider = null,
    ILogger<WebhookDeliveryJobHandler>? logger = null,
    IOptionsMonitor<TraconEgressOptions>? egressOptions = null,
    IOptionsMonitor<TraconSchedulingOptions>? schedulingOptions = null) : IJobHandler
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var options = optionsMonitor.CurrentValue;

        if (context.Items.Count == 0 || !Guid.TryParse(context.Items[0].Input, out var deliveryId))
        {
            // If the payload is malformed, retrying is pointless; the job ends as failed.
            throw new TraconException("The webhook delivery job does not carry a valid delivery id.");
        }

        var delivery = await store.GetDeliveryAsync(deliveryId, cancellationToken).ConfigureAwait(false)
            ?? throw new TraconException($"No webhook delivery record was found: {deliveryId}.");

        // Only a Pending delivery is attempted. Any other status was
        // written by an earlier attempt of this job that then failed before the
        // job could finish, and the worker leased the job again. Without this
        // check that attempt sent a delivery its recipient had already accepted.
        if (delivery.Status != WebhookDeliveryStatus.Pending)
        {
            await ReportSettledAsync(delivery, context, cancellationToken).ConfigureAwait(false);

            return;
        }

        var subscription = await FindSubscriptionAsync(delivery, cancellationToken).ConfigureAwait(false);
        var attempt = context.Job.Attempt;

        if (subscription is null || !subscription.Enabled)
        {
            await DropAsync(delivery, attempt, "The subscription was not found or is disabled.", context, cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        // 🚨 SSRF: resolved and validated again on every attempt.
        var verdict = await WebhookUrlValidator
            .ValidateResolvedAsync(
                subscription.Url,
                options,
                egressOptions?.CurrentValue ?? new TraconEgressOptions(),
                cancellationToken)
            .ConfigureAwait(false);

        if (!verdict.IsAllowed)
        {
            // A rejected target is not retried: the result does not change
            // unless the address changes, and every attempt would mean a new DNS query.
            await DropAsync(delivery, attempt, verdict.Reason ?? "The target address was rejected.", context, cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        // Checked here as well as where the subscription is saved: a
        // subscription written before the rule existed must not silently
        // read a configuration key outside the prefix or outside its tenant. Dropped rather
        // than retried, for the same reason as a rejected address — the
        // verdict cannot change until the record does.
        if (subscription.SecretConfigurationKey is { Length: > 0 } secretKey)
        {
            try
            {
                ConfigurationKeyGuard.RequireTenantKey(
                    secretKey,
                    options.AllowedConfigurationPrefix,
                    subscription.TenantId,
                    coreOptions.Value.DefaultTenantId,
                    "secretConfigurationKey");
            }
            catch (TraconException exception)
            {
                await DropAsync(delivery, attempt, exception.Message, context, cancellationToken)
                    .ConfigureAwait(false);

                return;
            }
        }

        // The same rule for every credential header the subscription declares
        // by key name: a key outside the tenant drops the
        // delivery before a single value is read.
        foreach (var (header, keyName) in subscription.HeaderConfigurationKeys)
        {
            try
            {
                ConfigurationKeyGuard.RequireTenantKey(
                    keyName,
                    options.AllowedConfigurationPrefix,
                    subscription.TenantId,
                    coreOptions.Value.DefaultTenantId,
                    $"headerConfigurationKeys[{header}]");
            }
            catch (TraconException exception)
            {
                await DropAsync(delivery, attempt, exception.Message, context, cancellationToken)
                    .ConfigureAwait(false);

                return;
            }
        }

        var outcome = await SendAsync(subscription, delivery, options, cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();

        if (outcome.Succeeded)
        {
            // The three result writes sat right here, so one store
            // error after the recipient answered 2xx failed the attempt, the
            // worker released the job, and the next attempt delivered it again.
            await RecordDeliveredAsync(subscription, delivery, attempt, outcome.StatusCode, now, options, context, cancellationToken)
                .ConfigureAwait(false);

            return;
        }

        var maxAttempts = Math.Max(1, options.RetryDelays.Count);
        var isFinalAttempt = attempt >= maxAttempts;

        // The failed send's writes go through the same retry window as an
        // accepted one's. A store error here used to escape as the attempt's
        // own failure: the worker released the job with no pause, so the recipient
        // was called again at once, past the ladder's delay; on the last attempt the
        // delivery stayed Pending for good. A write that still fails is logged; the
        // outcome below is the send's, not the store's.
        var recording = new JobOutcomeWriteRetry(context.Job.Id, schedulingOptions?.CurrentValue, _clock, logger);

        await TryRecordAsync(
            recording,
            () => store.RecordDeliveryResultAsync(
                new WebhookDeliveryResult
                {
                    DeliveryId = delivery.Id,
                    Status = isFinalAttempt ? WebhookDeliveryStatus.Failed : WebhookDeliveryStatus.Pending,
                    Attempt = attempt,
                    ResponseCode = outcome.StatusCode,
                    Error = outcome.Error,
                    RecordedAt = now,
                },
                CancellationToken.None),
            $"record webhook delivery {delivery.Id}'s failed attempt {attempt}",
            delivery.Id,
            cancellationToken).ConfigureAwait(false);

        if (isFinalAttempt)
        {
            var disabled = false;
            var unsure = false;

            await TryRecordAsync(
                recording,
                async () =>
                {
                    try
                    {
                        disabled = await store
                            .RecordSubscriptionOutcomeAsync(subscription.Id, delivery.Id, succeeded: false, options.DisableAfterConsecutiveFailures, now, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // The write may have committed and only its answer been lost. The next try names the same
                        // delivery, so the store does not count it again and answers false ("not this call"), and the
                        // warning would never be written; the subscription is read afterwards.
                        unsure = true;

                        throw;
                    }
                },
                $"record the failure on webhook subscription '{subscription.Name}'",
                delivery.Id,
                cancellationToken).ConfigureAwait(false);

            if (!disabled && unsure)
            {
                disabled = await IsDisabledAsync(subscription, cancellationToken).ConfigureAwait(false);
            }

            if (disabled && logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Webhook subscription '{Name}' was disabled after {Threshold} consecutive failed deliveries.",
                    subscription.Name,
                    options.DisableAfterConsecutiveFailures);
            }

            await TryRecordAsync(
                recording,
                () => context.ReportItemAsync(
                    new JobItemResult
                    {
                        JobId = context.Job.Id,
                        Seq = context.Items[0].Seq,
                        Status = JobItemStatus.Failed,
                        Error = outcome.Error,
                    },
                    CancellationToken.None),
                $"report webhook delivery {delivery.Id}'s job item",
                delivery.Id,
                cancellationToken).ConfigureAwait(false);

            throw new TraconException($"Webhook delivery failed after {attempt} attempts: {outcome.Error}");
        }

        // The ladder is 1-based: the first delay comes after the first attempt (Attempt == 1).
        var delay = options.RetryDelays[Math.Min(attempt, options.RetryDelays.Count) - 1];

        throw new JobRetryException($"Webhook delivery failed: {outcome.Error}")
        {
            RetryAfter = delay,
        };
    }

    /// <summary>Adds the subscription's extra headers, within the configured limits.</summary>
    /// <remarks>
    /// <para>
    /// An extra header may not carry the name of one of Tracon's own
    /// headers. <c>TryAddWithoutValidation</c> <em>appends</em> rather than
    /// replaces, so an entry named like the signature header produced a
    /// second signature value and broke the recipient's verification — the
    /// recipient sees two values and cannot tell which one to check. Reserved
    /// names are dropped, and the drop is logged so an operator can see why
    /// the header never arrived.
    /// </para>
    /// <para>
    /// The credential headers resolved from configuration go first, so the
    /// limit can only cut a plain header; a header declared both ways is sent
    /// once, from its key. A log line names headers and keys,
    /// never a value.
    /// </para>
    /// </remarks>
    private void AddExtraHeaders(
        HttpRequestMessage request,
        WebhookSubscription subscription,
        TraconWebhookOptions options)
    {
        var sent = AddCredentialHeaders(request, subscription, options);
        var added = sent.Count;

        foreach (var (name, value) in subscription.Headers)
        {
            if (sent.Contains(name))
            {
                continue;
            }

            if (CredentialHeaderNames.IsCredential(name) && logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                // A row written before may carry a credential in the
                // clear. It is still sent, but the operator is told to move it.
                logger.LogWarning(
                    "Webhook subscription '{Subscription}' stores the credential header '{Header}' in plain headers, " +
                    "in the clear. Move it to headerConfigurationKeys.",
                    subscription.Name,
                    name);
            }

            if (WebhookSigner.IsReservedHeader(name, coreOptions.Value.Identity))
            {
                logger?.LogWarning(
                    "Webhook subscription '{Subscription}' carries the reserved header '{Header}'; it was not sent.",
                    subscription.Name,
                    name);

                continue;
            }

            if (added == options.MaxExtraHeaders)
            {
                logger?.LogWarning(
                    "Webhook subscription '{Subscription}' carries more than {Limit} extra headers; the rest were not sent.",
                    subscription.Name,
                    options.MaxExtraHeaders);

                break;
            }

            if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                logger?.LogWarning(
                    "Header '{Header}' of webhook subscription '{Subscription}' contains a line break; it was not sent.",
                    name,
                    subscription.Name);

                continue;
            }

            request.Headers.TryAddWithoutValidation(name, value);
            added++;
        }
    }

    /// <summary>Resolves and adds the headers the subscription declares by configuration key name.</summary>
    /// <returns>The names of the headers declared by key, whether or not a value was sent.</returns>
    /// <remarks>
    /// The key names were checked against the tenant in
    /// <see cref="ExecuteAsync"/> and are checked again here, so that no
    /// future caller of this method can bypass it.
    /// </remarks>
    private HashSet<string> AddCredentialHeaders(
        HttpRequestMessage request,
        WebhookSubscription subscription,
        TraconWebhookOptions options)
    {
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, keyName) in subscription.HeaderConfigurationKeys)
        {
            declared.Add(name);

            if (WebhookSigner.IsReservedHeader(name, coreOptions.Value.Identity))
            {
                logger?.LogWarning(
                    "Webhook subscription '{Subscription}' declares the reserved header '{Header}'; it was not sent.",
                    subscription.Name,
                    name);

                continue;
            }

            ConfigurationKeyGuard.RequireTenantKey(
                keyName,
                options.AllowedConfigurationPrefix,
                subscription.TenantId,
                coreOptions.Value.DefaultTenantId,
                $"headerConfigurationKeys[{name}]");

            var value = configuration?[keyName];

            if (string.IsNullOrWhiteSpace(value) || value.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                logger?.LogWarning(
                    "Configuration key '{Key}' for header '{Header}' of webhook subscription '{Subscription}' is empty, " +
                    "unavailable or holds a line break; the header was not sent.",
                    keyName,
                    name,
                    subscription.Name);

                continue;
            }

            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                // A content header name (Content-Type) is refused on a
                // request's own headers; say so instead of dropping it silently.
                logger?.LogWarning(
                    "Header '{Header}' of webhook subscription '{Subscription}' is not a request header; it was not sent.",
                    name,
                    subscription.Name);
            }
        }

        return declared;
    }

    private async ValueTask<WebhookSubscription?> FindSubscriptionAsync(
        WebhookDelivery delivery,
        CancellationToken cancellationToken)
    {
        var subscriptions = await store
            .ListSubscriptionsAsync(delivery.TenantId, cancellationToken)
            .ConfigureAwait(false);

        return subscriptions.FirstOrDefault(subscription => subscription.Id == delivery.SubscriptionId);
    }

    private async ValueTask DropAsync(
        WebhookDelivery delivery,
        int attempt,
        string reason,
        JobContext context,
        CancellationToken cancellationToken)
    {
        await store.RecordDeliveryResultAsync(
            new WebhookDeliveryResult
            {
                DeliveryId = delivery.Id,
                Status = WebhookDeliveryStatus.Dropped,
                Attempt = attempt,
                Error = reason,
                RecordedAt = _clock.GetUtcNow(),
            },
            cancellationToken).ConfigureAwait(false);

        await context.ReportItemAsync(
            new JobItemResult
            {
                JobId = context.Job.Id,
                Seq = context.Items[0].Seq,
                Status = JobItemStatus.Failed,
                Error = reason,
            },
            cancellationToken).ConfigureAwait(false);

        if (logger is not null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning("Webhook delivery dropped ({DeliveryId}): {Reason}", delivery.Id, reason);
        }
    }

    /// <summary>Records a delivery its recipient accepted, and never sends it again.</summary>
    /// <param name="subscription">The subscription the delivery went to.</param>
    /// <param name="delivery">The delivery.</param>
    /// <param name="attempt">The attempt that delivered it.</param>
    /// <param name="statusCode">The recipient's status code.</param>
    /// <param name="now">The time of the result.</param>
    /// <param name="options">The webhook options of this attempt.</param>
    /// <param name="context">The job context.</param>
    /// <param name="cancellationToken">Ends the pauses between tries (the worker's shutdown token).</param>
    /// <remarks>
    /// <para>
    /// A store error here must not fail the attempt: the worker would release
    /// the job, and the next attempt would send the delivery again. Each write
    /// is tried again within one shared window; all three are safe to repeat (a
    /// second identical write changes nothing, and a reported item is counted
    /// once).
    /// </para>
    /// <para>
    /// A write that still fails is logged with a reference, and the attempt ends
    /// normally. Throwing would hand the job back to the worker, and the next
    /// attempt would find the delivery still <see cref="WebhookDeliveryStatus.Pending"/>
    /// and send it again: a missing result row is the smaller harm than a
    /// second delivery. The writes take no cancellation token, so a shutdown
    /// that arrives right after the recipient accepted does not cancel the
    /// record that keeps the next attempt from sending again.
    /// </para>
    /// </remarks>
    private async ValueTask RecordDeliveredAsync(
        WebhookSubscription subscription,
        WebhookDelivery delivery,
        int attempt,
        int? statusCode,
        DateTimeOffset now,
        TraconWebhookOptions options,
        JobContext context,
        CancellationToken cancellationToken)
    {
        var recording = new JobOutcomeWriteRetry(context.Job.Id, schedulingOptions?.CurrentValue, _clock, logger);

        await TryRecordAsync(
            recording,
            () => store.RecordDeliveryResultAsync(
                new WebhookDeliveryResult
                {
                    DeliveryId = delivery.Id,
                    Status = WebhookDeliveryStatus.Delivered,
                    Attempt = attempt,
                    ResponseCode = statusCode,
                    RecordedAt = now,
                },
                CancellationToken.None),
            $"record webhook delivery {delivery.Id} as delivered",
            delivery.Id,
            cancellationToken).ConfigureAwait(false);

        await TryRecordAsync(
            recording,
            async () => await store
                .RecordSubscriptionOutcomeAsync(subscription.Id, delivery.Id, succeeded: true, options.DisableAfterConsecutiveFailures, now, CancellationToken.None)
                .ConfigureAwait(false),
            $"record the success on webhook subscription '{subscription.Name}'",
            delivery.Id,
            cancellationToken).ConfigureAwait(false);

        await TryRecordAsync(
            recording,
            () => context.ReportItemAsync(
                new JobItemResult
                {
                    JobId = context.Job.Id,
                    Seq = context.Items[0].Seq,
                    Status = JobItemStatus.Completed,
                },
                CancellationToken.None),
            $"report webhook delivery {delivery.Id}'s job item",
            delivery.Id,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads whether a subscription is switched off, after a write whose answer was lost.</summary>
    /// <param name="subscription">The subscription, as the attempt loaded it.</param>
    /// <param name="cancellationToken">The worker's shutdown token.</param>
    /// <returns><see langword="true"/> when the store holds the subscription as disabled; a read that fails is <see langword="false"/>.</returns>
    /// <remarks>
    /// A store error is not worth failing the attempt: the delivery was sent and its result is recorded, and the
    /// warning is only a log line. The subscription may also have been switched off by a delivery that ran at the same
    /// time; it is disabled either way, and the warning says what is true.
    /// </remarks>
    private async ValueTask<bool> IsDisabledAsync(WebhookSubscription subscription, CancellationToken cancellationToken)
    {
        try
        {
            var current = await store
                .GetSubscriptionAsync(subscription.TenantId, subscription.Name, cancellationToken)
                .ConfigureAwait(false);

            return current is { Enabled: false };
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            return false;
        }
    }

    /// <summary>Runs one write that follows a send, accepted or not; a write that still fails is logged.</summary>
    /// <param name="recording">The window the writes of this delivery share.</param>
    /// <param name="write">The store write.</param>
    /// <param name="step">What the write records, for the log.</param>
    /// <param name="deliveryId">The delivery, for the log.</param>
    /// <param name="cancellationToken">Ends the pauses between tries (the worker's shutdown token).</param>
    private async ValueTask TryRecordAsync(
        JobOutcomeWriteRetry recording,
        Func<ValueTask> write,
        string step,
        Guid deliveryId,
        CancellationToken cancellationToken)
    {
        try
        {
            await recording.RunAsync(write, step, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            var correlationId = SafeErrorText.NewCorrelationId();

            if (logger is not null && logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    exception,
                    "Webhook delivery {DeliveryId} was sent, but Tracon could not {Step}. The store error does not send it again. (ref: {CorrelationId})",
                    deliveryId,
                    step,
                    correlationId);
            }
        }
    }

    /// <summary>
    /// Ends an attempt for a delivery an earlier attempt already settled: its item
    /// is reported from the recorded status, and nothing is sent.
    /// </summary>
    /// <param name="delivery">The delivery, in a status other than <see cref="WebhookDeliveryStatus.Pending"/>.</param>
    /// <param name="context">The job context.</param>
    /// <param name="cancellationToken">Ends the pauses between tries (the worker's shutdown token).</param>
    /// <remarks>
    /// A report that keeps failing is thrown on: the worker may lease the job
    /// again, and that attempt comes back here without sending.
    /// </remarks>
    private async ValueTask ReportSettledAsync(
        WebhookDelivery delivery,
        JobContext context,
        CancellationToken cancellationToken)
    {
        var delivered = delivery.Status == WebhookDeliveryStatus.Delivered;

        if (logger is not null && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Webhook delivery {DeliveryId} is already {Status}; it is not attempted again.",
                delivery.Id,
                delivery.Status);
        }

        await new JobOutcomeWriteRetry(context.Job.Id, schedulingOptions?.CurrentValue, _clock, logger)
            .RunAsync(
                () => context.ReportItemAsync(
                    new JobItemResult
                    {
                        JobId = context.Job.Id,
                        Seq = context.Items[0].Seq,
                        Status = delivered ? JobItemStatus.Completed : JobItemStatus.Failed,
                        Error = delivered ? null : delivery.Error,
                    },
                    CancellationToken.None),
                $"report webhook delivery {delivery.Id}'s job item",
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<DeliveryOutcome> SendAsync(
        WebhookSubscription subscription,
        WebhookDelivery delivery,
        TraconWebhookOptions options,
        CancellationToken cancellationToken)
    {
        // 🚨 ONE deadline for the WHOLE attempt: the request AND the body read.
        // The client returns when the response headers land, so a deadline
        // that lived inside the send call ended there and the body read that
        // follows ran under the job worker's token only - a remote target that
        // answered instantly and then dribbled its body held the worker slot
        // for as long as it liked, while TraconWebhookOptions.Timeout said "a
        // single delivery attempt".
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        if (options.Timeout > TimeSpan.Zero)
        {
            attempt.CancelAfter(options.Timeout);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, subscription.Url)
            {
                Content = new StringContent(delivery.Payload, Encoding.UTF8),
            };

            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

            var timestamp = _clock.GetUtcNow();

            var identity = coreOptions.Value.Identity;

            request.Headers.TryAddWithoutValidation(identity.EffectiveWebhookEventHeaderName, delivery.EventType);
            request.Headers.TryAddWithoutValidation(identity.EffectiveWebhookDeliveryHeaderName, delivery.Id.ToString());
            request.Headers.TryAddWithoutValidation(
                identity.EffectiveWebhookTimestampHeaderName,
                timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

            // 🚨 The secret is read from configuration, NOT from the database.
            if (ResolveSecret(subscription, options) is { Length: > 0 } secret)
            {
                request.Headers.TryAddWithoutValidation(
                    identity.EffectiveWebhookSignatureHeaderName,
                    WebhookSigner.Sign(delivery.Payload, timestamp, secret));
            }

            AddExtraHeaders(request, subscription, options);

            using var response = await httpClient
                .SendAsync(request, attempt.Token)
                .ConfigureAwait(false);

            var statusCode = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                return new DeliveryOutcome(true, statusCode, null);
            }

            // The remote target's own response body is entirely third-party controlled and
            // is never persisted: the status code is enough to
            // diagnose a delivery failure.
            var body = await ReadCappedAsync(response, options.MaxResponseBytes, attempt.Token).ConfigureAwait(false);

            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Webhook delivery to {DeliveryId} failed with HTTP {StatusCode}. Body: {Body}",
                    delivery.Id,
                    statusCode,
                    body);
            }

            return new DeliveryOutcome(false, statusCode, $"HTTP {statusCode}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DeliveryOutcome(false, null, $"Timed out ({options.Timeout.TotalSeconds:0}s).");
        }
        catch (HttpRequestException exception)
        {
            var correlationId = SafeErrorText.NewCorrelationId();

            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Webhook delivery to {DeliveryId} failed. (ref: {CorrelationId})", delivery.Id, correlationId);
            }

            return new DeliveryOutcome(false, null, SafeErrorText.ForPersistence(exception, correlationId));
        }
        catch (TraconException exception)
        {
            // The secret's configuration key sits outside the allowed prefix,
            // or the target was rejected inside the connection callback.
            // Neither changes on a retry, and letting the exception escape
            // would skip the delivery result AND the consecutive-failure
            // counter entirely, so the subscription would never disable itself.
            return new DeliveryOutcome(false, null, exception.Message);
        }
    }

    private string? ResolveSecret(WebhookSubscription subscription, TraconWebhookOptions options)
    {
        if (configuration is null || subscription.SecretConfigurationKey is not { Length: > 0 } key)
        {
            return null;
        }

        // Already dropped in ExecuteAsync if the key sits outside the prefix or the tenant;
        // repeated here so that no future caller of this method can bypass it.
        ConfigurationKeyGuard.RequireTenantKey(
            key,
            options.AllowedConfigurationPrefix,
            subscription.TenantId,
            coreOptions.Value.DefaultTenantId,
            "secretConfigurationKey");

        var secret = configuration[key];

        if (string.IsNullOrWhiteSpace(secret) && logger is not null && logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Configuration key '{Key}' for webhook subscription '{Name}' is empty; the request is being sent unsigned.",
                key,
                subscription.Name);
        }

        return secret;
    }

    private static async ValueTask<string> ReadCappedAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[Math.Max(1, maxBytes)];
            var read = 0;

            while (read < buffer.Length)
            {
                var chunk = await stream
                    .ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken)
                    .ConfigureAwait(false);

                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
            }

            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            // The response body is only for diagnostics; failing to read it does not affect delivery.
            return string.Empty;
        }
    }

    private readonly record struct DeliveryOutcome(bool Succeeded, int? StatusCode, string? Error);
}
