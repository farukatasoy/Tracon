using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Sits directly below the tool-call loop and above the message source recorder and extension
/// <c>ModelCall</c> rings. For runs whose definition enables message injection, it claims pending
/// rows from <see cref="IRunInjectionStore"/>, appends them to the outgoing request as user
/// messages, and echoes them at the front of the response so the tool loop and chat history
/// record them in order.
/// </summary>
internal sealed class RunInjectionChatClient(
    IChatClient innerClient,
    IServiceProvider? services,
    ILogger<RunInjectionChatClient>? logger = null) : DelegatingChatClient(innerClient)
{
    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (TraconRunContext.Current is not { Injection: { } tracker, SideChannelFallback: null } scope)
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        var (request, echoed) = await PrepareCallAsync(scope, tracker, messages, cancellationToken).ConfigureAwait(false);
        var response = await base.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);

        if (echoed.Count == 0)
        {
            return response;
        }

        var combined = new List<ChatMessage>(echoed.Count + response.Messages.Count);

        foreach (var injection in echoed)
        {
            combined.Add(RunInjectionTracker.CreateUserMessage(injection));
        }

        combined.AddRange(response.Messages);

        return new ChatResponse(combined)
        {
            ResponseId = response.ResponseId,
            ConversationId = response.ConversationId,
            ModelId = response.ModelId,
            CreatedAt = response.CreatedAt,
            FinishReason = response.FinishReason,
            Usage = response.Usage,
            AdditionalProperties = response.AdditionalProperties,
            RawRepresentation = response.RawRepresentation,
        };
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => TraconRunContext.Current is { Injection: { } tracker, SideChannelFallback: null } scope
            ? StreamWithInjectionsAsync(scope, tracker, messages, options, cancellationToken)
            : base.GetStreamingResponseAsync(messages, options, cancellationToken);

    private async IAsyncEnumerable<ChatResponseUpdate> StreamWithInjectionsAsync(
        AgentRunScope scope,
        RunInjectionTracker tracker,
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (request, echoed) = await PrepareCallAsync(scope, tracker, messages, cancellationToken).ConfigureAwait(false);

        var enumerator = base.GetStreamingResponseAsync(request, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        try
        {
            // Wait for the inner stream to yield its first update before echoing so an immediate
            // provider failure does not send a dangling user update upstream.
            if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                yield break;
            }

            foreach (var injection in echoed)
            {
                yield return RunInjectionTracker.CreateUserUpdate(injection);
            }

            yield return enumerator.Current;

            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<(IEnumerable<ChatMessage> Request, IReadOnlyList<RunInjection> Echoed)> PrepareCallAsync(
        AgentRunScope scope,
        RunInjectionTracker tracker,
        IEnumerable<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        var store = services?.GetService<IRunInjectionStore>();
        var tenantId = scope.TenantId;
        IReadOnlyList<RunInjection> newlyClaimed = [];

        if (store is not null && !string.IsNullOrWhiteSpace(tenantId))
        {
            if (tracker.NeedsAncestorLoad)
            {
                await LoadAncestorDeliveredAsync(store, tenantId, tracker, cancellationToken).ConfigureAwait(false);
            }

            newlyClaimed = await ClaimPendingBestEffortAsync(store, tenantId, tracker, cancellationToken).ConfigureAwait(false);
        }

        var list = messages as IList<ChatMessage> ?? [.. messages];
        var toAppend = tracker.MissingFrom(list);

        if (newlyClaimed.Count > 0 && scope.Writer is { } writer)
        {
            await RecordInjectedEventsAsync(writer, newlyClaimed, cancellationToken).ConfigureAwait(false);
        }

        if (toAppend.Count == 0)
        {
            return (list, []);
        }

        var request = new List<ChatMessage>(list.Count + toAppend.Count);
        request.AddRange(list);

        foreach (var injection in toAppend)
        {
            request.Add(RunInjectionTracker.CreateUserMessage(injection));
        }

        return (request, toAppend);
    }

    private async ValueTask LoadAncestorDeliveredAsync(
        IRunInjectionStore store,
        string tenantId,
        RunInjectionTracker tracker,
        CancellationToken cancellationToken)
    {
        try
        {
            var ancestors = await ResolveAncestorChainAsync(tracker, cancellationToken).ConfigureAwait(false);
            tracker.SetSourceRunIds(ancestors);

            var delivered = new List<RunInjection>();

            foreach (var sourceRunId in ancestors)
            {
                var rows = await store.ListAsync(tenantId, sourceRunId, cancellationToken).ConfigureAwait(false);

                foreach (var row in rows)
                {
                    if (row.DeliveredAt is not null)
                    {
                        delivered.Add(row);
                    }
                }
            }

            if (delivered.Count > 0)
            {
                tracker.SeedFromAncestors(delivered);
            }
            else
            {
                tracker.MarkAncestorsLoaded();
            }
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            logger?.LogWarning(
                ex,
                "Failed to load delivered injections from continued ancestor runs for run {RunId}; continuing without them on this call.",
                tracker.RunId);
        }
    }

    private async ValueTask<IReadOnlyList<Guid>> ResolveAncestorChainAsync(
        RunInjectionTracker tracker,
        CancellationToken cancellationToken)
    {
        const int maxHops = 16;

        if (tracker.InitialContinuedFromRunId is not { } first)
        {
            return [];
        }

        var runs = services?.GetService<IRunStore>();

        if (runs is null)
        {
            return [first];
        }

        var chain = new List<Guid> { first };
        var visited = new HashSet<Guid> { tracker.RunId, first };
        var cursor = first;

        for (var hop = 0; hop < maxHops; hop++)
        {
            var record = await runs.GetRunAsync(cursor, cancellationToken).ConfigureAwait(false);

            if (record?.ContinuedFromRunId is not { } next || next == Guid.Empty || !visited.Add(next))
            {
                break;
            }

            chain.Add(next);
            cursor = next;
        }

        return chain;
    }

    private async ValueTask<IReadOnlyList<RunInjection>> ClaimPendingBestEffortAsync(
        IRunInjectionStore store,
        string tenantId,
        RunInjectionTracker tracker,
        CancellationToken cancellationToken)
    {
        try
        {
            var clock = services?.GetService<TimeProvider>() ?? TimeProvider.System;
            var claimed = await store.ClaimPendingAsync(tenantId, tracker.RunIds, clock.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);

            return tracker.RecordClaimed(claimed);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            logger?.LogWarning(
                ex,
                "Failed to claim pending injected messages for run {RunId}; the model call continues normally and queued messages remain pending.",
                tracker.RunIds[0]);

            return [];
        }
    }

    private async ValueTask RecordInjectedEventsAsync(
        RunEventWriter writer,
        IReadOnlyList<RunInjection> injected,
        CancellationToken cancellationToken)
    {
        var recordInput = RecordsRunInput();

        foreach (var item in injected)
        {
            try
            {
                var payload = JsonSerializer.Serialize(
                    new RunInjectionEventPayload
                    {
                        InjectionId = item.Id,
                        Length = item.Text.Length,
                        Text = recordInput ? item.Text : null,
                    },
                    TraconCoreJsonContext.Default.RunInjectionEventPayload);

                await writer.AppendReservedAsync(
                    new RunEventDraft
                    {
                        Type = RunEventType.Custom,
                        CustomType = RunEventCustomTypes.RunInjected,
                        Text = "run injected",
                        Payload = payload,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
            {
                logger?.LogWarning(
                    ex,
                    "Failed to record injected message event {InjectionId} for run {RunId}; the model call continues.",
                    item.Id,
                    writer.RunId);
            }
        }
    }

    private bool RecordsRunInput()
    {
        try
        {
            return services?.GetService<IOptionsMonitor<TraconOptions>>()?.CurrentValue.RunRecording.RecordRunInput ?? true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
