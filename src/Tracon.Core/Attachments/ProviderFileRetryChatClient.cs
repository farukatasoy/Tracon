using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Sends one model call again with the bytes when the provider refuses a call that names a provider file.
/// </summary>
/// <remarks>
/// <para>
/// A copy can stop working without Tracon knowing: the key behind the same configuration name moved to another account,
/// or the copy was removed at the provider. The call that names it then fails for good, and every later turn would
/// name it again.
/// </para>
/// <para>
/// It sits right above the provider client, under the tool-call loop: exactly one model call is sent again, and no tool
/// runs a second time. It sends again only when the failure is one that would not be retried, and only before a stream
/// has answered. The copy is marked for a new upload only when the call with the bytes succeeds; otherwise the failure of
/// the first call stands.
/// </para>
/// </remarks>
internal sealed class ProviderFileRetryChatClient(
    IChatClient inner,
    IProviderRetryClassifier? retryClassifier = null,
    ILogger? logger = null)
    : DelegatingChatClient(inner)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var buffer = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        ExceptionDispatchInfo failure;

        try
        {
            return await base.GetResponseAsync(buffer, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (NamesProviderFile(buffer) && ShouldSendBytes(exception, cancellationToken))
        {
            failure = ExceptionDispatchInfo.Capture(exception);
        }

        var (inline, handles) = await InlineAsync(buffer, failure, cancellationToken).ConfigureAwait(false);
        ChatResponse response;

        try
        {
            response = await base.GetResponseAsync(inline, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken)
            && !IsTransient(exception))
        {
            LogSecondFailure(exception);
            failure.Throw();
            throw;
        }

        await MarkStaleAsync(handles).ConfigureAwait(false);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var enumerator = base.GetStreamingResponseAsync(buffer, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        try
        {
            bool hasNext;
            ExceptionDispatchInfo? failure = null;

            try
            {
                hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (NamesProviderFile(buffer) && ShouldSendBytes(exception, cancellationToken))
            {
                failure = ExceptionDispatchInfo.Capture(exception);
                hasNext = false;
            }

            if (failure is not null)
            {
                var (inline, handles) = await InlineAsync(buffer, failure, cancellationToken).ConfigureAwait(false);

                await enumerator.DisposeAsync().ConfigureAwait(false);
                enumerator = base.GetStreamingResponseAsync(inline, options, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);

                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken)
                    && !IsTransient(exception))
                {
                    LogSecondFailure(exception);
                    failure.Throw();
                    throw;
                }

                await MarkStaleAsync(handles).ConfigureAwait(false);
            }

            while (hasNext)
            {
                yield return enumerator.Current;
                hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool NamesProviderFile(IReadOnlyList<ChatMessage> messages)
        => messages.Any(static message => message.Contents.Any(static content => content.RawRepresentation is ProviderFileHandle));

    private bool ShouldSendBytes(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || FallbackRetryClassifier.IsCancellation(exception))
        {
            return false;
        }

        // A refused key is refused with the bytes too. A 403 is sent again: a file of another account can answer it, and
        // the bytes are this tenant's own.
        var status = ProviderHttpStatus.Read(exception);

        if (status is 401)
        {
            return false;
        }

        return HostDecision(exception) switch
        {
            ProviderRetryDecision.Retry => false,
            ProviderRetryDecision.DoNotRetry => true,
            _ => status is { } code && ProviderHttpStatus.IsPermanent(code),
        };
    }

    // Whether a retry or a fallback above could answer this failure: then it is the one they must see.
    private bool IsTransient(Exception exception)
        => HostDecision(exception) switch
        {
            ProviderRetryDecision.Retry => true,
            ProviderRetryDecision.DoNotRetry => false,
            _ => FallbackRetryClassifier.IsRetryable(exception),
        };

    private ProviderRetryDecision HostDecision(Exception exception)
    {
        if (retryClassifier is not null)
        {
            try
            {
                return retryClassifier.Classify(ProviderFailureGraph.DecisionView(exception));
            }
            catch (Exception classifierException)
            {
                // A synchronous call with no token of its own: whatever it throws is the classifier's failure.
                logger?.LogError(
                    classifierException,
                    "The registered IProviderRetryClassifier threw; falling back to the built-in retry rules.");
            }
        }

        return ProviderRetryDecision.Unknown;
    }

    // The type and the status only: a provider quotes the key it refused in its own words.
    private void LogSecondFailure(Exception exception)
        => logger?.LogWarning(
            "The call with the bytes failed too ({ExceptionType}, HTTP {Status}); the failure of the call that named " +
            "the file stands.",
            exception.GetType().Name,
            ProviderHttpStatus.Read(exception));

    private static async ValueTask<(List<ChatMessage> Messages, List<ProviderFileHandle> Handles)> InlineAsync(
        IReadOnlyList<ChatMessage> messages,
        ExceptionDispatchInfo failure,
        CancellationToken cancellationToken)
    {
        var inline = new List<ChatMessage>(messages.Count);
        var handles = new List<ProviderFileHandle>();

        foreach (var message in messages)
        {
            List<AIContent>? contents = null;

            for (var i = 0; i < message.Contents.Count; i++)
            {
                if (message.Contents[i].RawRepresentation is not ProviderFileHandle handle)
                {
                    continue;
                }

                contents ??= [.. message.Contents];

                try
                {
                    contents[i] = await handle.Resolver.ReadInlineAsync(handle, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
                {
                    // The bytes are gone too: what the provider said stands.
                    failure.Throw();
                }

                handles.Add(handle);
            }

            if (contents is null)
            {
                inline.Add(message);
                continue;
            }

            var clone = message.Clone();
            clone.Contents = contents;
            inline.Add(clone);
        }

        return (inline, handles);
    }

    private async ValueTask MarkStaleAsync(List<ProviderFileHandle> handles)
    {
        logger?.LogWarning(
            "A provider refused a call that named {Count} provider file(s) and accepted it with the bytes; the " +
            "file(s) are uploaded again on the next call.",
            handles.Count);

        foreach (var handle in handles)
        {
            await handle.Resolver.MarkStaleAsync(handle).ConfigureAwait(false);
        }
    }
}
