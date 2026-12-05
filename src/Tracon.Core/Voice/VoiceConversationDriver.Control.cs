using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// VoiceConversationDriver: audio buffering, control messages, and connection setup.
internal sealed partial class VoiceConversationDriver
{
    private sealed partial class VoiceConnection
    {
        /// <summary>Appends a binary frame to the current utterance.</summary>
        private void HandleAudio(ReadOnlySpan<byte> payload)
        {
            bool listening;

            lock (_state)
            {
                listening = _state.Audio() == VoiceTransitionOutcome.Accepted;
            }

            if (!listening || _buffer is null)
            {
                return;
            }

            _buffer.Append(payload);

            if (!_buffer.IsFull)
            {
                return;
            }

            // 🚨 Safety net: the VAD of the client never fired. The utterance closes
            // on its own; without this the buffer fills, the audio that follows is
            // dropped silently and the conversation is never answered.
            if (driver._logger.IsEnabled(LogLevel.Information))
            {
                driver._logger.LogInformation(
                    "The voice utterance reached the limit and closed on its own ({Bytes} bytes).",
                    _buffer.Length);
            }

            // The result is discarded on purpose: a full buffer always has audio to
            // take, so this path cannot be the one that owes an `idle` frame - and
            // it holds a span, so it could not await a send anyway.
            _ = Commit();
        }

        /// <summary>Handles a text frame.</summary>
        /// <returns><see langword="true"/> when the connection is about to close.</returns>
        private async Task<bool> HandleControlAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            VoiceClientMessage? message;

            try
            {
                message = JsonSerializer.Deserialize(
                    payload.Span,
                    VoiceConversationJsonContext.Default.VoiceClientMessage);
            }
            catch (JsonException)
            {
                await SendAsync(Error("The control message is not valid JSON.")).ConfigureAwait(false);
                return false;
            }

            switch (message?.Type)
            {
                case VoiceConversationProtocol.ClientStart:
                    await StartAsync(message, cancellationToken).ConfigureAwait(false);
                    return false;

                case VoiceConversationProtocol.ClientCommit:
                    if (Commit())
                    {
                        await SendAsync(Idle()).ConfigureAwait(false);
                    }

                    return false;

                case VoiceConversationProtocol.ClientCancel:
                    Cancel();
                    return false;

                case VoiceConversationProtocol.ClientStop:
                    Stop();
                    return true;

                default:
                    await SendAsync(Error($"Unknown message: '{message?.Type}'.")).ConfigureAwait(false);
                    return false;
            }
        }

        private async Task StartAsync(VoiceClientMessage message, CancellationToken cancellationToken)
        {
            bool accepted;

            lock (_state)
            {
                accepted = _state.Start() == VoiceTransitionOutcome.Accepted;
            }

            if (!accepted)
            {
                // A second `start` would mean a change of agent.
                await FailAsync("The conversation is already started; the agent does not change during the connection.").ConfigureAwait(false);
                return;
            }

            if (!VoiceAudioFormats.IsKnown(message.InputFormat))
            {
                await FailAsync($"Unknown audio format: '{message.InputFormat}'.").ConfigureAwait(false);
                return;
            }

            if (message.Agent is not { } agentName || string.IsNullOrWhiteSpace(agentName))
            {
                await FailAsync("The 'agent' field is required.").ConfigureAwait(false);
                return;
            }

            // The agent is named now, and the caller's right to run it is asked before the host's own code is: a connection that is
            // turned away never reaches the resolver, and the handshake could not ask, because it does not know the agent yet.
            if (await RunRefusalAsync(agentName, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                SetEndReason(VoiceSessionEndReason.Error);
                await FailAsync(refusal).ConfigureAwait(false);
                return;
            }

            if (driver._options.ResolveConnection is { } resolveConnection)
            {
                if (!await ResolveConnectionAsync(resolveConnection, agentName, message.VoiceId, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            else
            {
                _voiceId = message.VoiceId ?? _options.VoiceId;
            }

            try
            {
                _agent = await driver._catalog.ResolveAsync(agentName, ResolveOptions, cancellationToken).ConfigureAwait(false);
            }
            catch (TraconException exception)
            {
                // Values the host's own resolver supplied that the agent refuses are the host's mistake, not the client's.
                if (_hostDecided)
                {
                    SetEndReason(VoiceSessionEndReason.Error);
                }

                await FailAsync($"The agent could not be compiled: {exception.Message}").ConfigureAwait(false);
                return;
            }

            if (_agent is null)
            {
                await FailAsync($"There is no agent named '{agentName}'.").ConfigureAwait(false);
                return;
            }

            try
            {
                _session = await driver._sessions
                    .GetOrCreateSessionAsync(_agent, request.SessionId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TraconException exception)
            {
                await FailAsync(exception.Message).ConfigureAwait(false);
                return;
            }

            _agentName = agentName;

            _buffer = new VoiceUtteranceBuffer(
                message.InputFormat ?? VoiceAudioFormats.WebmOpus,
                _options.InputSampleRate,
                _options.MaxUtteranceBytes,
                _options.MaxUtteranceDuration);

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerReady,
                Agent = _agentName,
                SessionId = request.SessionId,
                PersistAudio = _options.PersistAudio,
            }).ConfigureAwait(false);

            await BeginOpeningAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The resolve options of every turn: the host's parameter values, or none.</summary>
        private AgentResolveOptions? ResolveOptions
            => _parameters is null ? null : new AgentResolveOptions { Parameters = _parameters };

        /// <summary>
        /// Asks the host's resolver how this connection runs and keeps what it answered; the front end's voice is an input of
        /// the resolver and nothing more.
        /// </summary>
        /// <returns><see langword="true"/> when the connection goes on; <see langword="false"/> when it was refused.</returns>
        /// <remarks>
        /// The agent is known to exist before the host's code is asked about it: a name nothing carries is a plain "no such
        /// agent", not a failure of the resolver. A resolver that fails ends the connection and its text never reaches the
        /// front end.
        /// </remarks>
        private async Task<bool> ResolveConnectionAsync(
            Func<VoiceConnectionRequest, CancellationToken, ValueTask<VoiceConnectionSettings?>> resolve,
            string agentName,
            string? clientVoiceId,
            CancellationToken cancellationToken)
        {
            if (await driver._catalog.DescribeAsync(agentName, cancellationToken).ConfigureAwait(false) is null)
            {
                await FailAsync($"There is no agent named '{agentName}'.").ConfigureAwait(false);
                return false;
            }

            try
            {
                var settings = await resolve(
                        new VoiceConnectionRequest
                        {
                            AgentName = agentName,
                            SessionId = request.SessionId,
                            TenantId = request.TenantId,
                            User = request.User ?? new ClaimsPrincipal(new ClaimsIdentity()),
                            ClientVoiceId = clientVoiceId,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);

                Accept(settings);

                return true;
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
            {
                driver._logger.LogError(
                    exception,
                    "The voice connection resolver failed for agent '{AgentName}', session {SessionId}; the conversation was not started.",
                    agentName,
                    request.SessionId);

                SetEndReason(VoiceSessionEndReason.Error);
                await FailAsync("The conversation could not be started.").ConfigureAwait(false);

                return false;
            }
        }

        /// <summary>Checks what the resolver returned and keeps a copy of it.</summary>
        /// <exception cref="InvalidOperationException">The result is not one a connection can run on.</exception>
        private void Accept(VoiceConnectionSettings? settings)
        {
            _hostDecided = true;
            _voiceId = NullIfBlank(settings?.VoiceId) ?? _options.VoiceId;

            var greeting = NullIfBlank(settings?.Greeting);
            var openingPrompt = NullIfBlank(settings?.OpeningPrompt);

            if (greeting is not null && openingPrompt is not null)
            {
                throw new InvalidOperationException(
                    "The voice connection resolver returned both a Greeting and an OpeningPrompt; a conversation opens one way.");
            }

            if (settings?.MaxDuration is { } maxDuration
                && (maxDuration <= TimeSpan.Zero || maxDuration > _options.MaxConnectionDuration))
            {
                // Shortening or lengthening it silently would hide the resolver's mistake; the global limit is the ceiling.
                throw new InvalidOperationException(
                    "The voice connection resolver returned a MaxDuration that is not greater than zero and at most MaxConnectionDuration.");
            }

            if (settings?.IdleTimeout is { } idleTimeout
                && (idleTimeout <= TimeSpan.Zero || idleTimeout > _options.IdleTimeout))
            {
                // The same rule as MaxDuration: the global value is the ceiling, and a value outside the range is the resolver's mistake.
                throw new InvalidOperationException(
                    "The voice connection resolver returned an IdleTimeout that is not greater than zero and at most the IdleTimeout of the conversation options.");
            }

            _hostLimit = settings?.MaxDuration;
            _hostIdleLimit = settings?.IdleTimeout;
            _greeting = greeting;
            _openingPrompt = openingPrompt;

            if (settings?.Parameters is not { Count: > 0 } supplied)
            {
                return;
            }

            // A copy, made inside the same guard as the call: the resolver may keep its dictionary and change it while it is
            // read. A value that is not text cannot be checked against the schema, and a run must not start on a guess.
            var copy = new Dictionary<string, string>(supplied.Count, StringComparer.Ordinal);

            foreach (var (name, value) in supplied)
            {
                if (name is null || value is null)
                {
                    throw new InvalidOperationException("The voice connection resolver returned a parameter name or value that is null.");
                }

                copy[name] = value;
            }

            _parameters = copy;
        }

        private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

        /// <summary>
        /// Asks whether the caller may start a run of the agent in this connection's session: the registered authorization
        /// handler, the session's owner and the tenant's quota, the three questions every other way to start a run asks.
        /// </summary>
        /// <returns>The text to refuse with, which is the text the HTTP endpoints give; <see langword="null"/> when the run may start.</returns>
        /// <remarks>
        /// A check that fails (a handler or a quota store that throws) refuses: a gate that opens on an exception is not a
        /// gate. The exception stays in the log; the client reads a fixed sentence.
        /// </remarks>
        private async Task<string?> RunRefusalAsync(string agentName, CancellationToken cancellationToken)
        {
            try
            {
                var decision = await driver._host.CheckRunAsync(agentName, request.SessionId, cancellationToken).ConfigureAwait(false);

                return decision.IsAllowed ? null : decision.Reason ?? RunAdmissionRules.HandlerDeniedDetail;
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
            {
                driver._logger.LogError(
                    exception,
                    "The run check failed for agent '{AgentName}', session {SessionId}; the run is refused.",
                    agentName,
                    request.SessionId);

                return RunAdmissionRules.FailedCheckDetail;
            }
        }

        private void SetEndReason(VoiceSessionEndReason reason) => TrySetEndReason(reason);

        /// <summary>Records why the connection ends unless something already decided it.</summary>
        /// <returns><see langword="true"/> when this call decided it.</returns>
        private bool TrySetEndReason(VoiceSessionEndReason reason)
        {
            lock (_state)
            {
                if (_endReason is not null)
                {
                    return false;
                }

                _endReason = reason;

                return true;
            }
        }

        private VoiceSessionEndReason? GetEndReason()
        {
            lock (_state)
            {
                return _endReason;
            }
        }

        /// <summary>Closes the current utterance and starts the turn.</summary>
        /// <returns>
        /// <see langword="true"/> when the commit was accepted but there was no
        /// audio to take, so the caller owes the client an
        /// <see cref="VoiceConversationProtocol.ServerIdle"/> frame. The
        /// buffer-full caller never sees this - that buffer is full by definition.
        /// </returns>
        private bool Commit()
        {
            lock (_state)
            {
                if (_state.Commit() != VoiceTransitionOutcome.Accepted)
                {
                    // The state machine refused: no turn was closed, so the client
                    // is not waiting on one either. Saying `idle` here would push a
                    // client that is mid-turn back to listening.
                    return false;
                }
            }

            if (_buffer?.Take() is not { } utterance)
            {
                // `commit` arrived before any audio. This is not an error (a short
                // cough can also trigger the VAD of the client); go back to listening.
                //
                // 🚨 Going back in SILENCE is what hung the panel: the client puts
                // itself in 'thinking' the moment the user presses send, and only a
                // server frame moves it back AND restarts its recorder. Measured
                // through the browser suite - pressing send inside the recorder's
                // first 250 ms timeslice reaches here, and the panel never recovered.
                FinishTurn(counted: false);
                return true;
            }

            // 🚨 The token of the previous turn is disposed HERE, not inside the turn
            // task: the task writes the `done` frame AFTER FinishTurn, and to cancel a
            // token that was already disposed at that moment produced an
            // ObjectDisposedException. Commit, Cancel and shutdown all run from the
            // same receive loop, so there is no race.
            _turnCancellation?.Dispose();
            _turnCancellation = new CancellationTokenSource();
            _turn = ProcessTurnAsync(utterance, _turnCancellation.Token);
            return false;
        }

        /// <summary>Handles an interruption (barge-in).</summary>
        /// <remarks>
        /// The state <strong>does not change</strong> here. Only the turn task
        /// returns to listening (<see cref="FinishTurn"/>); otherwise the client could
        /// send a new <c>commit</c> at once and two turns would run at the same time.
        /// </remarks>
        private void Cancel()
        {
            lock (_state)
            {
                if (_state.Cancel() != VoiceTransitionOutcome.Accepted)
                {
                    return;
                }
            }

            _buffer?.Clear();
            _turnCancellation?.Cancel();
        }

    }
}
