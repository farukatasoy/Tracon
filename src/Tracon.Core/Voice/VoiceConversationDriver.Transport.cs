using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

// VoiceConversationDriver: shutdown, session persistence, pricing, and WebSocket framing.
internal sealed partial class VoiceConversationDriver
{
    private sealed partial class VoiceConnection
    {
        /// <summary>Closes the connection: it ends the pending turn, writes the record, says why it ended and closes.</summary>
        /// <remarks>
        /// The order is the promise to the client: the turn in progress is over (<c>done</c> went out), then the record is written,
        /// then <c>ended</c> goes out, then the close. A client that has read <c>ended</c> finds the record in the store. The host's
        /// observers are told last, after the socket is closed, so that none of them can keep the client waiting.
        /// </remarks>
        private async Task ShutdownAsync(Guid recordId, DateTimeOffset started, VoiceSessionEndReason reason)
        {
            _turnCancellation?.Cancel();

            try
            {
                await _turn.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TraconException or InvalidOperationException)
            {
                // At shutdown a failure of the pending turn must not block the record.
                driver._logger.LogDebug(exception, "The pending voice turn ended during shutdown.");
            }

            VoiceSessionRecord? record = null;
            var recordSaved = false;

            // The record is observability, and the close is what the client reads: a record that cannot be written must not
            // take `ended` or the close with it.
            try
            {
                (record, recordSaved) = await WriteRecordAsync(recordId, started, reason).ConfigureAwait(false);

                await SendEndedAsync(reason).ConfigureAwait(false);
            }
            finally
            {
                await CloseSocketAsync(reason).ConfigureAwait(false);
            }

            if (record is not null)
            {
                await driver._recorder.NotifyEndedAsync(record, recordSaved).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Tells the client that the server ended the conversation, for the two ends that say so: the agent's, and the limit
        /// the host set for the connection.
        /// </summary>
        /// <remarks>
        /// Every other end closes without the frame: a client that is told nothing but the close reconnects, and the global
        /// limit, the idle limit, the host stopping and a failed start have always meant exactly that.
        /// </remarks>
        private async Task SendEndedAsync(VoiceSessionEndReason reason)
        {
            // The limit the host set tells the client not to come back, after the turn it cut off has said so: the client reads
            // `done`, then `ended`.
            var endedBy = reason switch
            {
                VoiceSessionEndReason.Agent => VoiceConversationProtocol.EndedByAgent,
                VoiceSessionEndReason.DurationLimit when _hostLimitReached => VoiceConversationProtocol.EndedByDuration,
                _ => null,
            };

            if (endedBy is null)
            {
                return;
            }

            await SendAsync(new VoiceServerMessage
            {
                Type = VoiceConversationProtocol.ServerEnded,
                Reason = endedBy,
            }).ConfigureAwait(false);
        }

        /// <summary>Starts the read that waits for the client's next message.</summary>
        /// <remarks>
        /// The read is marked observed the moment it starts, not when the connection ends. It stays pending while the
        /// conversation is closing, and a client that goes away in that time makes it fail, with nobody left to await it: a
        /// handler that is still waiting for the client's answer to the close (or that the host abandoned) never reaches the
        /// end of the connection, and the read was reported as a task nobody observed. The loop still awaits it and still
        /// sees its failure; observing marks the task, it does not swallow the exception.
        /// </remarks>
        private Task<VoiceFrame> StartReceive(CancellationToken cancellationToken)
        {
            var read = ReceiveAsync(cancellationToken);

            _ = read.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return read;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _turnCancellation?.Dispose();
            _sendGate.Dispose();
        }

        /// <summary>Builds the closing record and writes it.</summary>
        /// <returns>
        /// The record and whether the store took it; the record is <see langword="null"/> only when it could not be built.
        /// </returns>
        private async Task<(VoiceSessionRecord? Record, bool Saved)> WriteRecordAsync(
            Guid recordId,
            DateTimeOffset started,
            VoiceSessionEndReason reason)
        {
            int turns;

            lock (_state)
            {
                turns = _state.Turns;
            }

            VoiceSessionRecord record;

            try
            {
                var cost = PriceConversation();

                record = new VoiceSessionRecord
                {
                    Provider = ProviderLabel(),
                    Model = _transcriptionModel,
                    Cost = cost,
                    Id = recordId,
                    TenantId = request.TenantId,
                    SessionId = request.SessionId,
                    AgentName = _agentName.Length > 0 ? _agentName : "-",
                    StartedAt = started,
                    EndedAt = driver._timeProvider.GetUtcNow(),
                    Turns = turns,
                    FailedTurns = Volatile.Read(ref _failedTurns),
                    InputSeconds = _inputSeconds > 0 ? _inputSeconds : null,
                    OutputChars = _outputChars > 0 ? _outputChars : null,
                    EndReason = reason,
                    CreatedBy = request.CreatedBy,
                };
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
            {
                // A provider's name is the host's code and may throw anything; observability does not break functionality.
                driver._logger.LogWarning(exception, "The voice record could not be built.");

                return (null, false);
            }

            return (record, await driver._recorder.TrySaveAsync(record).ConfigureAwait(false));
        }

        /// <summary>The speech provider the connection ran on: one name, or both when the two directions differ.</summary>
        private string ProviderLabel()
            => string.Equals(transcriber.ProviderName, synthesizer.ProviderName, StringComparison.OrdinalIgnoreCase)
                ? synthesizer.ProviderName
                : $"{transcriber.ProviderName}+{synthesizer.ProviderName}";

        /// <summary>
        /// Prices what the connection used, once, as the record is written: the price is a snapshot, so a later change to the
        /// price table never re-prices a conversation that is over.
        /// </summary>
        /// <returns>
        /// The cost; <see langword="null"/> when nothing was priced. A direction with no price stays <see langword="null"/>
        /// and is never written as zero, which would claim it was free.
        /// </returns>
        private VoiceSessionCost? PriceConversation()
        {
            if (driver._pricing is not { } pricing)
            {
                return null;
            }

            decimal? characterCost;
            decimal? durationCost;

            try
            {
                characterCost = _outputChars > 0
                    ? pricing.ForSynthesis(synthesizer.ProviderName, modelId: null, _outputChars)
                    : null;

                durationCost = _inputSeconds > 0
                    ? pricing.ForTranscription(transcriber.ProviderName, _transcriptionModel, TimeSpan.FromSeconds((double)_inputSeconds))
                    : null;
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
            {
                // A price table is the host's code and may throw anything; the record is still written, unpriced.
                driver._logger.LogWarning(exception, "The voice conversation could not be priced.");

                return null;
            }

            return characterCost is null && durationCost is null
                ? null
                : new VoiceSessionCost
                {
                    CharacterCost = characterCost,
                    DurationCost = durationCost,
                    Currency = pricing.Currency,
                };
        }

        private async Task CloseSocketAsync(VoiceSessionEndReason reason)
        {
            if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            {
                return;
            }

            var description = reason switch
            {
                VoiceSessionEndReason.DurationLimit when _hostLimitReached => "The conversation reached its time limit.",
                VoiceSessionEndReason.DurationLimit => "The connection reached the duration limit.",
                VoiceSessionEndReason.IdleTimeout => "The connection stayed idle.",
                VoiceSessionEndReason.ServerShutdown => "The server is shutting down.",
                VoiceSessionEndReason.Agent => "The conversation was ended by the agent.",
                VoiceSessionEndReason.Error => "The conversation closed with an error.",
                _ => "The conversation closed.",
            };

            // The close handshake waits for the client's answer, and a client that reads nothing never sends it.
            using var bound = new CancellationTokenSource(CloseTimeout, driver._timeProvider);

            try
            {
                await socket
                    .CloseAsync(WebSocketCloseStatus.NormalClosure, description, bound.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // The other side may be gone, or it did not answer within the bound: the connection is dropped, and the handler
                // returns, so the tenant's connection slot is released.
                driver._logger.LogDebug(exception, "The voice socket could not be closed cleanly.");
                socket.Abort();
            }
        }

        // --- transport ---

        private async Task<VoiceFrame> ReceiveAsync(CancellationToken cancellationToken)
        {
            using var payload = new MemoryStream();
            WebSocketMessageType type;

            while (true)
            {
                var result = await socket
                    .ReceiveAsync(_receiveBuffer.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return VoiceFrame.Close;
                }

                type = result.MessageType;
                payload.Write(_receiveBuffer, 0, result.Count);

                if (result.EndOfMessage)
                {
                    break;
                }

                if (payload.Length > _options.MaxUtteranceBytes)
                {
                    throw new TraconException("The voice frame exceeded the allowed size.");
                }
            }

            return new VoiceFrame(type, payload.ToArray());
        }

        private Task SendAsync(VoiceServerMessage message)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(
                message,
                VoiceConversationJsonContext.Default.VoiceServerMessage);

            // 🚨 The cancellation token is NOT PASSED: the error and `done` frames are
            // written AFTER the cancellation that interrupted the turn. A cancellable
            // send would leave the client without ever learning why the turn ended.
            return SendFrameAsync(json, WebSocketMessageType.Text, CancellationToken.None);
        }

        private Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            => SendFrameAsync(data, WebSocketMessageType.Binary, cancellationToken);

        /// <summary>
        /// Sends one frame through a single gate, because a <see cref="WebSocket"/>
        /// supports only one send at a time.
        /// </summary>
        /// <remarks>
        /// The receive loop and the turn task both write; without the gate the frames
        /// interleave and the client reads broken JSON.
        /// </remarks>
        private async Task SendFrameAsync(
            ReadOnlyMemory<byte> payload,
            WebSocketMessageType type,
            CancellationToken cancellationToken)
        {
            try
            {
                await _sendGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                if (socket.State != WebSocketState.Open)
                {
                    return;
                }

                await socket
                    .SendAsync(payload, type, endOfMessage: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                driver._logger.LogDebug(exception, "The voice frame could not be sent.");
            }
            finally
            {
                _sendGate.Release();
            }
        }
    }
}
