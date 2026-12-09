using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// VoiceConversationDriver: turn execution, greeting, transcription, and speech synthesis.
internal sealed partial class VoiceConversationDriver
{
    private sealed partial class VoiceConnection
    {
        /// <summary>Processes one conversation turn from start to end.</summary>
        private async Task ProcessTurnAsync(VoiceUtterance utterance, CancellationToken cancellationToken)
        {
            _turnRunId = null;
            var spoken = new StringBuilder();
            var cancelled = false;
            var failed = false;
            string? attachmentId = null;

            try
            {
                // Before the audio goes to a provider: a turn that may not run costs nothing. The turn fails like any other
                // (the client reads `error`, then `done`) and the conversation goes on; it is not counted, because nothing ran.
                if (await RunRefusalAsync(_agentName, cancellationToken).ConfigureAwait(false) is { } refusal)
                {
                    await SendAsync(Error(refusal)).ConfigureAwait(false);
                    FinishTurn(counted: false);

                    await SendAsync(new VoiceServerMessage
                    {
                        Type = VoiceConversationProtocol.ServerDone,
                        Cancelled = false,
                        Turn = _state.Turns,
                    }).ConfigureAwait(false);

                    return;
                }

                var transcript = await TranscribeAsync(utterance, cancellationToken).ConfigureAwait(false);
                var text = transcript?.Text?.Trim() ?? string.Empty;

                _transcriptionModel ??= transcript?.ModelId;

                await SendAsync(new VoiceServerMessage
                {
                    Type = VoiceConversationProtocol.ServerTranscript,
                    Text = text,
                    Final = true,
                }).ConfigureAwait(false);

                if (text.Length == 0)
                {
                    // 🚨 Same class as the empty commit in `Commit`, and likelier in
                    // production: the audio arrived, but the transcriber heard
                    // nothing usable (background noise, a knock on the desk). The
                    // client IGNORES a transcript frame whose text is empty, and the
                    // `done` frame below is skipped by this return - so without this
                    // the panel stays in 'thinking' with a stopped recorder.
                    FinishTurn(counted: false);
                    await SendAsync(Idle()).ConfigureAwait(false);
                    return;
                }

                _inputSeconds += (decimal)(transcript?.AudioDuration ?? utterance.Duration ?? TimeSpan.Zero)
                    .TotalSeconds;

                lock (_state)
                {
                    _state.BeginResponse();
                }

                attachmentId = await RespondAsync(text, spoken, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }
            catch (Exception exception) when (exception is TraconException or HttpRequestException or InvalidOperationException or OperationCanceledException)
            {
                // An OperationCanceledException reaches here only when it is NOT ours:
                // a model or speech call that timed out on its own is a failed turn,
                // not a barge-in.
                //
                // HttpRequestException and InvalidOperationException are foreign here (the
                // former can carry a host:port); only TraconException's own message is ours.
                failed = true;
                Interlocked.Increment(ref _failedTurns);

                var correlationId = SafeErrorText.NewCorrelationId();
                driver._logger.LogError(exception, "The voice turn failed. (ref: {CorrelationId})", correlationId);
                await SendAsync(await FailureAsync(exception, correlationId, isOpening: false).ConfigureAwait(false)).ConfigureAwait(false);
            }

            if (cancelled)
            {
                await driver._history.RecordInterruptionAsync(_agent!, _session!, spoken.ToString()).ConfigureAwait(false);
            }

            FinishTurn(counted: true);

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerDone,
                Cancelled = cancelled,
                Turn = _state.Turns,
                AttachmentId = attachmentId,
            }).ConfigureAwait(false);

            await EndIfTheAgentAskedAsync(interruptedOrFailed: cancelled || failed).ConfigureAwait(false);
        }

        /// <summary>Opens the conversation, when the host asked for it and the session has not begun yet.</summary>
        /// <remarks>
        /// Only a session without history is opened. A client that reconnects to a conversation in progress would otherwise be
        /// greeted again, and a greeting is the host's text on the host's terms, not a reply. A history that cannot be read is
        /// treated as "do not open": talking over a conversation that may exist is the worse mistake.
        /// </remarks>
        private async Task BeginOpeningAsync(CancellationToken cancellationToken)
        {
            if (_greeting is null && _openingPrompt is null)
            {
                return;
            }

            try
            {
                var history = await ChatHistoryReader
                    .ReadAsync(_agent!, _session!, driver._chatHistory, cancellationToken)
                    .ConfigureAwait(false);

                if (history.Count > 0)
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is TraconException or InvalidOperationException or NotSupportedException or JsonException)
            {
                driver._logger.LogWarning(exception, "The session history could not be read, so the conversation was not opened.");
                return;
            }

            bool begun;

            lock (_state)
            {
                begun = _state.BeginGreeting() == VoiceTransitionOutcome.Accepted;
            }

            if (!begun)
            {
                return;
            }

            _turnCancellation?.Dispose();
            _turnCancellation = new CancellationTokenSource();
            _turn = ProcessOpeningAsync(_turnCancellation.Token);
        }

        /// <summary>Speaks the greeting, or runs the opening prompt, as the first turn of the connection.</summary>
        private async Task ProcessOpeningAsync(CancellationToken cancellationToken)
        {
            _turnRunId = null;
            var spoken = new StringBuilder();
            var cancelled = false;
            var failed = false;
            string? attachmentId = null;

            try
            {
                // The opening runs in the Responding state that BeginGreeting entered; nothing else moves it. A greeting is not a
                // run and asks nothing; an opening prompt is one, and is asked like a turn.
                if (_greeting is { } greeting)
                {
                    attachmentId = await SayGreetingAsync(greeting, spoken, cancellationToken).ConfigureAwait(false);
                }
                else if (await RunRefusalAsync(_agentName, cancellationToken).ConfigureAwait(false) is { } refusal)
                {
                    failed = true;
                    await SendAsync(Error(refusal)).ConfigureAwait(false);
                }
                else
                {
                    attachmentId = await RespondAsync(_openingPrompt!, spoken, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }
            catch (Exception exception) when (exception is TraconException or HttpRequestException or InvalidOperationException or OperationCanceledException)
            {
                failed = true;
                Interlocked.Increment(ref _failedTurns);

                var correlationId = SafeErrorText.NewCorrelationId();
                driver._logger.LogError(exception, "The voice opening failed. (ref: {CorrelationId})", correlationId);
                await SendAsync(await FailureAsync(exception, correlationId, isOpening: true).ConfigureAwait(false)).ConfigureAwait(false);
            }

            if (cancelled)
            {
                await driver._history.RecordInterruptionAsync(_agent!, _session!, spoken.ToString()).ConfigureAwait(false);
            }

            // The opening is not a turn of the user's: it is not counted, and `done` says so with the turn number it found.
            FinishTurn(counted: false);

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerDone,
                Cancelled = cancelled,
                Turn = _state.Turns,
                AttachmentId = attachmentId,
            }).ConfigureAwait(false);

            await EndIfTheAgentAskedAsync(interruptedOrFailed: cancelled || failed).ConfigureAwait(false);
        }

        /// <summary>Says a fixed text the way an answer is said, and records that it was said.</summary>
        /// <returns>The attachment identifier when the audio was stored.</returns>
        private async Task<string?> SayGreetingAsync(string greeting, StringBuilder spoken, CancellationToken cancellationToken)
        {
            spoken.Append(greeting);

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerText,
                Delta = greeting,
            }).ConfigureAwait(false);

            var segmenter = CreateSegmenter();
            var spokenCharacters = 0;

            using var audio = _options.PersistAudio ? new MemoryStream() : null;

            foreach (var segment in segmenter.Append(greeting))
            {
                spokenCharacters = await SpeakAsync(segment, spokenCharacters, audio, cancellationToken).ConfigureAwait(false);
            }

            if (segmenter.Flush() is { Length: > 0 } tail)
            {
                spokenCharacters = await SpeakAsync(tail, spokenCharacters, audio, cancellationToken).ConfigureAwait(false);
            }

            // The agent has to know it greeted: the next turn's model reads this history.
            await driver._history
                .RecordTurnAsync(_agent!, _session!, [new ChatMessage(ChatRole.Assistant, greeting)])
                .ConfigureAwait(false);

            return audio is null
                ? null
                : await PersistAudioAsync(audio, cancellationToken).ConfigureAwait(false);
        }

        private VoiceSpeechSegmenter CreateSegmenter()
            // A segment longer than the synthesizer accepts would be refused mid-turn, after the captions already streamed. A
            // limit that is not positive is a broken implementation; the default limit then applies.
            => new(
                synthesizer.MaxCharactersPerRequest is > 0 and var limit
                    ? Math.Min(VoiceSpeechSegmenter.DefaultMaxSegmentLength, limit)
                    : VoiceSpeechSegmenter.DefaultMaxSegmentLength);

        /// <summary>
        /// Ends the conversation when the answer just spoken asked for it: it decides the end and wakes the receive loop, and
        /// the shutdown writes the record, tells the client and closes the connection.
        /// </summary>
        /// <remarks>
        /// An answer the user cut off (barge-in) or that failed does not end the conversation: the agent asked to end it
        /// after saying goodbye, and the user interrupted that goodbye.
        /// </remarks>
        private async Task EndIfTheAgentAskedAsync(bool interruptedOrFailed)
        {
            if (!_endRequested || interruptedOrFailed)
            {
                _endRequested = false;
                return;
            }

            _endRequested = false;

            // 🚨 This only DECIDES: the `ended` frame is not sent from here. The record is written before the client is told,
            // so that a client that reads `ended` and looks for the record finds it, and the record is written by the shutdown
            // that the wake below starts. When something else decided first (a limit, the host stopping), no frame is owed: it
            // would say "agent" over a record and a close that say otherwise.
            if (!TrySetEndReason(VoiceSessionEndReason.Agent))
            {
                return;
            }

            lock (_state)
            {
                _state.Stop();
            }

            // The receive loop is waiting for the next frame; waking it is what lets the connection close.
            _wake.TrySetResult();
        }

        private async Task<SpeechTranscript?> TranscribeAsync(
            VoiceUtterance utterance,
            CancellationToken cancellationToken)
        {
            using var audio = new MemoryStream(utterance.Data, writable: false);

            return await transcriber
                .TranscribeAsync(audio, utterance.MediaType, options: null, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Runs the agent, streams the text as captions and speaks it sentence by
        /// sentence.
        /// </summary>
        /// <returns>The attachment identifier when the audio was stored.</returns>
        private async Task<string?> RespondAsync(
            string prompt,
            StringBuilder spoken,
            CancellationToken cancellationToken)
        {
            var runId = TraconId.NewId();
            _turnRunId = runId;

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerRunStarted,
                RunId = runId.ToString("D"),
            }).ConfigureAwait(false);

            var segmenter = CreateSegmenter();
            var spokenCharacters = 0;

            // The run is registered BEFORE it starts: the end_conversation tool finds this connection through the run's
            // identifier, and only a run this connection started can end this connection.
            _endRequested = false;
            using var endLease = driver._endRegistry.Register(runId, () => _endRequested = true);

            using var audio = _options.PersistAudio ? new MemoryStream() : null;

            // The agent is resolved again for every turn. A compiled agent embeds
            // its tool objects, and an MCP tool object calls the connection it was
            // discovered on: the agent resolved at `start` kept calling a closed
            // connection for the rest of the connection after its server was edited
            // or deleted. A cache hit while nothing changed; the name stays the one
            // `start` named. The newest instance also writes the history.
            _agent = await driver._catalog.ResolveAsync(_agentName!, ResolveOptions, cancellationToken).ConfigureAwait(false)
                ?? throw new TraconException($"There is no agent named '{_agentName}'.");

            // A harness loop hands over its final iteration only: every
            // update below is spoken, and a draft must not be.
            var updates = AgentAnswerStream.RunAsync(
                _agent,
                [new ChatMessage(ChatRole.User, prompt)],
                _session,
                new TraconRunOptions
                {
                    RunId = runId,
                    SessionId = request.SessionId,

                    // Values the host's resolver decided are the host's own, whatever the front end said.
                    ParameterSource = _hostDecided ? ParameterValueSource.Host : null,
                },
                cancellationToken);

            await foreach (var update in updates.ConfigureAwait(false))
            {
                if (update.Text is { Length: > 0 } delta)
                {
                    spoken.Append(delta);

                    await SendAsync(new VoiceServerMessage
                    {
                        Type = VoiceConversationProtocol.ServerText,
                        Delta = delta,
                    }).ConfigureAwait(false);

                    foreach (var segment in segmenter.Append(delta))
                    {
                        spokenCharacters = await SpeakAsync(segment, spokenCharacters, audio, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                // 🚨 A tool call ends what the model has said so far. The tool runs when this loop asks for the next update,
                // and the segmenter holds back the last sentence until a character follows it (it cannot tell the end of a
                // sentence from "3." until then); with a tool call in between, the character arrives only after the tool
                // has finished, and a sentence such as "One moment, I will check" is heard after the wait it announces. The
                // words before a tool call are spoken now.
                if (update.Contents.Any(static content => content is FunctionCallContent)
                    && segmenter.Flush() is { Length: > 0 } beforeTool)
                {
                    spokenCharacters = await SpeakAsync(beforeTool, spokenCharacters, audio, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (segmenter.Flush() is { Length: > 0 } tail)
            {
                spokenCharacters = await SpeakAsync(tail, spokenCharacters, audio, cancellationToken)
                    .ConfigureAwait(false);
            }

            await driver._sessions
                .SaveSessionAsync(_agent, _session!, cancellationToken)
                .ConfigureAwait(false);

            return audio is null
                ? null
                : await PersistAudioAsync(audio, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Speaks one sentence and streams its chunks.</summary>
        /// <returns>The updated count of spoken characters.</returns>
        private async Task<int> SpeakAsync(
            string segment,
            int spokenCharacters,
            MemoryStream? audio,
            CancellationToken cancellationToken)
        {
            if (spokenCharacters >= _options.MaxSpokenCharactersPerTurn)
            {
                // The limit is reached: the remaining text is NOT SPOKEN, but it keeps
                // streaming as captions. The user still sees the whole answer.
                return spokenCharacters;
            }

            // Counted when the sentence is handed to the provider, not when the turn ends: a sentence that was
            // sent and then cut off by a barge-in or a failure was still billed.
            _outputChars += segment.Length;

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerAudioStart,
                MediaType = _options.OutputMediaType,
            }).ConfigureAwait(false);

            await foreach (var chunk in synthesizer
                .SynthesizeStreamingAsync(
                    new SpeechRequest { Text = segment, VoiceId = _voiceId },
                    cancellationToken)
                .ConfigureAwait(false))
            {
                await SendBinaryAsync(chunk, cancellationToken).ConfigureAwait(false);

                if (audio is not null)
                {
                    await audio.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                }
            }

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerAudioEnd,
            }).ConfigureAwait(false);

            return spokenCharacters + segment.Length;
        }

        /// <summary>Stores the spoken response as an attachment.</summary>
        /// <returns>The attachment identifier, or <see langword="null"/> when it could not be stored.</returns>
        private Task<string?> PersistAudioAsync(MemoryStream audio, CancellationToken cancellationToken)
            => driver._audioArchive.SaveAsync(audio.ToArray(), request, cancellationToken);

        // --- state machine gates ---

        private bool IsClosed()
        {
            lock (_state)
            {
                return _state.IsClosed;
            }
        }

        private void Stop()
        {
            lock (_state)
            {
                _state.Stop();
            }
        }

        private void FinishTurn(bool counted)
        {
            lock (_state)
            {
                _state.FinishTurn(counted);
            }
        }

        private async Task FailAsync(string message)
        {
            await SendAsync(Error(message)).ConfigureAwait(false);
            Stop();
        }

        private static VoiceServerMessage Error(string message)
            => new() { Type = VoiceConversationProtocol.ServerError, Message = message };

        /// <summary>
        /// The <c>error</c> frame of a turn, or of the opening, that ended with <paramref name="exception"/>: Tracon's code and
        /// text, or what the host's turn error resolver decided.
        /// </summary>
        /// <param name="exception">The failure; already logged with <paramref name="correlationId"/>.</param>
        /// <param name="correlationId">The reference the log line carries.</param>
        /// <param name="isOpening">Whether the opening of the conversation failed.</param>
        private async Task<VoiceServerMessage> FailureAsync(Exception exception, string correlationId, bool isOpening)
        {
            var code = SafeErrorText.CodeOf(exception);
            var message = SafeErrorText.ForPersistence(exception, correlationId);

            if (_options.ResolveTurnError is not { } resolve)
            {
                return new VoiceServerMessage { Type = VoiceConversationProtocol.ServerError, Code = code, Message = message };
            }

            var context = new VoiceTurnErrorContext
            {
                AgentName = _agentName,
                SessionId = request.SessionId,
                TenantId = request.TenantId,
                User = request.User ?? new ClaimsPrincipal(new ClaimsIdentity()),
                RunId = _turnRunId,
                IsOpening = isOpening,
                Exception = exception,
                ErrorType = (exception as TraconException)?.ErrorType,
                CorrelationId = correlationId,
                Code = code,
                Message = message,
            };

            VoiceTurnError? decided;

            try
            {
                decided = await resolve(context, _connectionToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_connectionToken.IsCancellationRequested)
            {
                // The client left while the resolver ran: nobody is left to read the frame, and nothing failed.
                decided = null;
            }
            catch (Exception resolverFailure)
            {
                // The client is told about the failure either way; a resolver that cannot decide leaves Tracon's text.
                driver._logger.LogError(
                    resolverFailure,
                    "The voice turn error resolver failed for agent '{AgentName}', session {SessionId}; the error frame carries Tracon's own text. (ref: {CorrelationId})",
                    _agentName,
                    request.SessionId,
                    correlationId);

                decided = null;
            }

            return new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerError,
                Code = string.IsNullOrWhiteSpace(decided?.Code) ? code : decided.Code,
                Message = string.IsNullOrWhiteSpace(decided?.Message) ? message : decided.Message,
            };
        }

        private static VoiceServerMessage Idle()
            => new() { Type = VoiceConversationProtocol.ServerIdle };

    }
}
