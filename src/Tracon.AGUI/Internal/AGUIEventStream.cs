using System.Runtime.CompilerServices;
using System.Text.Json;
using AGUI.Abstractions;
using AGUI.Server;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Runs an opened turn and returns its AG-UI event stream.
/// </summary>
/// <remarks>
/// <para>
/// The agent's updates go through the AG-UI event converter (<c>AsAGUIEventStreamAsync</c>); this class only prepares what
/// goes into it and corrects what comes out of it. What it adds of its own to the protocol are <c>CUSTOM</c> events, named
/// after the installation's identity: the Tracon run id (<see cref="TraconIdentityOptions.EffectiveAGUIRunEventName"/>), a
/// held-back client call, and the run's live signals (citations, hosted content, context and tool progress).
/// </para>
/// <para>
/// A <c>CUSTOM</c> event goes out as soon as it is recorded, also while the converter waits for the run: a tool that
/// reports progress for a minute sends nothing through the converter until it returns.
/// </para>
/// <para>
/// The session is saved before the stream ends, so a save that loses a race becomes the run's error and
/// <c>RUN_FINISHED</c> is never sent for a turn the session does not hold.
/// </para>
/// </remarks>
internal static class AGUIEventStream
{
    // The options the converter serializes the raw update of an event with. The interrupt content has to be registered, or
    // the first interrupt fails the stream with an error that says nothing.
    private static readonly JsonSerializerOptions ConverterOptions = CreateConverterOptions();

    /// <summary>Runs the turn.</summary>
    /// <param name="opened">The opened turn.</param>
    /// <param name="input">The request body; its thread and run identities are the ones the events carry.</param>
    /// <param name="runId">The Tracon run.</param>
    /// <param name="errors">Decides what a <c>RUN_ERROR</c> says.</param>
    /// <param name="settings">The endpoint's settings; its state tools' results become state events.</param>
    /// <param name="httpContext">The request, for the logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The AG-UI events, <c>RUN_STARTED</c> first.</returns>
    public static async IAsyncEnumerable<BaseEvent> RunAsync(
        OpenedTurn opened,
        RunAgentInput input,
        Guid runId,
        AGUIRunErrors errors,
        AGUIEndpointSettings settings,
        HttpContext httpContext,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The two CUSTOM event names are wire names: they derive from the installation's identity, as the headers and the
        // voice sub-protocols do, so a host that renamed itself does not show the product name in every browser.
        var identity = httpContext.RequestServices.GetRequiredService<IOptions<TraconOptions>>().Value.Identity;
        var collector = new AGUIInterruptCollector(identity.EffectiveAGUIClientCallWithheldEventName, identity.EffectiveProtocolPrefix);
        var failure = new StreamFailure();
        var streamOptions = new AGUIStreamOptions();

        AGUIStateEvents.Bind(
            streamOptions,
            settings,
            httpContext.RequestServices.GetRequiredService<IToolRegistry>(),
            httpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.AGUI"),
            runId);

        // The converter reads the thread and run identities from here. The conversation itself is the session's, so the
        // request's messages, tools and context are not handed over: converting them costs the whole history on every turn.
        var context = new RunAgentInput
        {
            ThreadId = input.ThreadId,
            RunId = input.RunId,
            Messages = [],
            Tools = [],
            Context = [],
        }.ToChatRequestContext(ConverterOptions, streamOptions);

        var updates = AdaptAsync(opened, collector, failure, runId, errors, httpContext, cancellationToken);
        var runEventSent = false;

        await foreach (var (aguiEvent, notice) in WithNoticesAsync(
                           updates.AsAGUIEventStreamAsync(context, cancellationToken),
                           collector,
                           () => runEventSent,
                           cancellationToken).ConfigureAwait(false))
        {
            // A notice of the run that arrived while the converter was still waiting for it.
            if (notice is not null)
            {
                yield return notice;

                continue;
            }

            // The converter hides the cause of a failure from the front end; the text written here is the host's resolver's,
            // or Tracon's own, which carries the correlation id the log line has for a failure Tracon does not recognize.
            if (aguiEvent is RunErrorEvent error && failure.Value is { } known)
            {
                error.Code = known.Code;
                error.Message = known.Message;
            }

            // The converter copies the provider's own update into every event (the model id, the response id, the author name,
            // the additional properties and the whole contents). The front end has no use for it that the event itself does
            // not give, and a browser is no place for it. It is cleared on the AG-UI event, which the converter made for this
            // stream; the update it was read from is the agent's and the session's history is built from it.
            aguiEvent!.RawEvent = null;

            // The run's own notices go out ahead of the event that follows them, so RUN_FINISHED, the interrupt of an
            // approval included, comes after them. Never ahead of RUN_STARTED: the first model call can end before the
            // converter has sent it, and a front end refuses an event that comes before the run has started.
            if (runEventSent)
            {
                foreach (var waiting in collector.TakeCustomEvents())
                {
                    yield return waiting;
                }
            }

            yield return aguiEvent;

            if (!runEventSent && aguiEvent is RunStartedEvent)
            {
                runEventSent = true;

                yield return new CustomEvent
                {
                    Name = identity.EffectiveAGUIRunEventName,
                    Value = JsonSerializer.SerializeToElement(new { runId, threadId = input.ThreadId }),
                };
            }
        }
    }

    /// <summary>
    /// The converter's events, and between them the run's notices as they arrive.
    /// </summary>
    /// <param name="events">The converter's events.</param>
    /// <param name="collector">Holds the notices.</param>
    /// <param name="started">Whether the run event has been sent; no notice goes out before it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One of the two per item: a converter event, or a notice.</returns>
    /// <remarks>
    /// The converter's next event and the next notice are waited for together. A notice is handed over while the converter
    /// still works, so the converter is never called again before its pending call has ended, and a caller that stops early
    /// waits for that call before the converter is disposed.
    /// </remarks>
    private static async IAsyncEnumerable<(BaseEvent? Event, CustomEvent? Notice)> WithNoticesAsync(
        IAsyncEnumerable<BaseEvent> events,
        AGUIInterruptCollector collector,
        Func<bool> started,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var enumerator = events.GetAsyncEnumerator(cancellationToken);
        Task<bool>? pending = null;

        try
        {
            while (true)
            {
                pending ??= enumerator.MoveNextAsync().AsTask();

                if (started() && !pending.IsCompleted)
                {
                    using var stopWaiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var waiting = collector.WaitForCustomEventAsync(stopWaiting.Token).AsTask();

                    if (await Task.WhenAny(pending, waiting).ConfigureAwait(false) == waiting && !pending.IsCompleted)
                    {
                        // A cancelled wait surfaces the request's cancellation here.
                        await waiting.ConfigureAwait(false);

                        foreach (var notice in collector.TakeCustomEvents())
                        {
                            yield return (null, notice);
                        }

                        continue;
                    }

                    // The converter came first; the wait is let go before the next one starts.
                    await stopWaiting.CancelAsync().ConfigureAwait(false);
                    await ((Task)waiting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }

                var more = await pending.ConfigureAwait(false);
                pending = null;

                if (!more)
                {
                    break;
                }

                yield return (enumerator.Current, null);
            }
        }
        finally
        {
            // An async iterator cannot be disposed while it runs: the pending call ends first (the request's
            // cancellation ends the run when the client went away).
            if (pending is not null)
            {
                await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> AdaptAsync(
        OpenedTurn opened,
        AGUIInterruptCollector collector,
        StreamFailure failure,
        Guid runId,
        AGUIRunErrors errors,
        HttpContext httpContext,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var source = opened.RunStreamingAsync(
            collector.OnApprovalsAsync,
            collector.OnInputsAsync,
            onLoopIteration: null,
            collector.OnClientCallWithheldAsync,
            collector.OnLiveSignalAsync,
            cancellationToken);
        var enumerator = source.GetAsyncEnumerator(cancellationToken);
        var messageIds = new AGUIMessageIdStabilizer(
            httpContext.RequestServices.GetRequiredService<IOptions<TraconOptions>>().Value.Identity.EffectiveProtocolPrefix);

        // What a canceled turn keeps (Tracon:Sessions:KeepCanceledTurns): the model must have started to answer, and the text
        // that streamed so far is the partial answer.
        var sawUpdate = false;
        var partialAnswer = new System.Text.StringBuilder();

        await using (enumerator.ConfigureAwait(false))
        {
            while (true)
            {
                AgentResponseUpdate update;

                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    update = enumerator.Current;
                }
                catch (Exception exception) when (IsFailure(exception, cancellationToken))
                {
                    failure.Value = await errors.DescribeAsync(exception, runId, httpContext).ConfigureAwait(false);

                    throw;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The client went away. Nobody is left to write to; the turn is kept only when the host asked for it.
                    if (sawUpdate)
                    {
                        await opened.RecordCanceledTurnAsync(httpContext, partialAnswer.ToString()).ConfigureAwait(false);
                    }

                    throw;
                }

                sawUpdate = true;
                partialAnswer.Append(update.Text);

                yield return messageIds.Apply(collector.Adapt(update.AsChatResponseUpdate()));
            }
        }

        try
        {
            await opened.SaveSessionAsync(httpContext, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            failure.Value = await errors.DescribeAsync(exception, runId, httpContext).ConfigureAwait(false);

            throw;
        }

        if (collector.BuildInterrupts(runId) is { } interrupts)
        {
            yield return interrupts;
        }
    }

    // 🚨 A request timeout of the provider's HttpClient is a TaskCanceledException too, and the client is still waiting for
    // it. Only a cancellation the client asked for is not a failure.
    internal static bool IsFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private static JsonSerializerOptions CreateConverterOptions()
    {
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions);

        AGUIJsonUtilities.RegisterInterruptContentTypes(options);

        return options;
    }

    /// <summary>What the stream failed with, once it has.</summary>
    private sealed class StreamFailure
    {
        public (string Code, string Message)? Value { get; set; }
    }
}
