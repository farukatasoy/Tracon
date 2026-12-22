---
title: Provider-hosted live voice
description: Let the provider host a full-duplex spoken conversation over WebRTC while Tracon creates the session, applies its gates, and turns delegations into runs.
---

Some providers now host the whole spoken conversation themselves: the model listens,
speaks, detects turns, and carries the audio straight to the browser over WebRTC. It
is genuinely full duplex — the caller can interrupt mid-sentence — which a one-turn-at-a-time
pipeline cannot reproduce no matter how fast it gets.

Tracon stands in exactly two places on that path:

1. **It creates the session.** The browser sends an SDP offer to Tracon, not to the
   provider. Tenancy, role, authorization and concurrency gates all apply before
   anything is created, and your API key never reaches the browser.
2. **It attaches a sideband.** A server-side control connection joins the same session.
   When the model hands work back — a lookup, a calculation, anything needing your
   tools — Tracon turns that delegation into an **ordinary run**, with the same
   tool registry, content guard, quota, cost accounting and audit trail as
   `POST /api/agents/{name}/run`. The run belongs to the user your
   `IRunAttributionContext` named when the session started. The quota is asked for each delegation:
   when it is spent, no run starts and the caller hears that the usage limit is reached.

The provider runs the conversation; your agents do the work.

## Where a turn of the pipeline waits

`UseVoiceConversation()` runs a turn as four steps, one after the other, and the caller hears
nothing until the last one starts:

| Step | What it waits for | What moves it |
|---|---|---|
| End of speech | The silence your client's voice activity detection waits for before it sends `commit`; the server runs none | The client's silence threshold |
| Transcription | The whole utterance, sent in one request after the commit | The transcriber's speed and the utterance's length |
| The agent | The first sentence of the answer: at least 12 characters and a sentence end, or 240 characters | The model's time to its first words; a reasoning level adds to it |
| Synthesis | The first audio of that sentence | The synthesizer's time to its first bytes |

The caller can interrupt with `cancel`, but only the client decides when. When a product needs
an answer that starts about a second after the caller stops, and an interruption the model hears
mid-sentence, the provider-hosted path on this page is the one built for it.

```mermaid
sequenceDiagram
    accTitle: How a provider-hosted live voice session is created and supervised
    accDescr: The browser sends an SDP offer to Tracon, which applies its gates and creates the session at the provider with its own key. The answer goes back to the browser, which then exchanges audio directly with the provider. Tracon separately attaches a control connection and converts each delegation into an ordinary run.
    participant B as Browser
    participant A as Tracon
    participant P as Provider
    B->>A: POST /api/voice/live/sessions (SDP offer)
    A->>A: tenant, role, authorization, concurrency
    A->>P: create session (server-side key)
    P-->>A: SDP answer + session id
    A-->>B: SDP answer + voiceSessionId
    B<<->>P: audio over WebRTC
    A->>P: attach control connection
    P-->>A: transcript, delegation
    A->>A: delegation becomes a run
    A->>P: append the result
```

## Enable it

`UseLiveVoice()` turns the layer on; a provider registration supplies the model. Both
calls are needed, and they are separate on purpose: the provider connection is billed
by the second, so an application opts into that spend explicitly rather than inheriting
it from an unrelated call.

```csharp
var tracon = builder.AddTracon()
    .UseOpenAI(builder.Configuration.GetSection(OpenAIProviderOptions.SectionName))
    .UseOpenAILive(builder.Configuration.GetSection(OpenAILiveOptions.SectionName))
    .UseLiveVoice(options =>
    {
        options.MaxConcurrentSessionsPerTenant = 3;
        options.MaxConcurrentDelegations = 2;
        options.MaxSessionDuration = TimeSpan.FromMinutes(30);
        options.PendingSessionTimeout = TimeSpan.FromMinutes(2);
        options.PersistTranscript = true;
        options.Instructions = "Delegate any lookup to the client; never guess.";
    });

var app = builder.Build();
app.MapTracon("/tracon");
```

`UseLiveVoice()` is independent of `UseVoiceConversation()`. Enable either, both, or
neither. Without `UseLiveVoice()` the live routes do not exist at all and the address
returns `404`; with the layer on but no provider registered, it returns `501` naming
the call that is missing.

`UseOpenAILive()` reuses the key from `UseOpenAI()`, so that call has to come first.
Validation says so by name at startup if it does not. An application that registers its
own `ILiveVoiceProvider` does not call `UseOpenAILive()`: it would ask for an OpenAI key
that provider never uses.

## Settings

The live layer reads `Tracon:Voice:Live`, bound to `VoiceLiveOptions`:

| Setting | Default | What it does |
|---|---|---|
| `MaxConcurrentSessionsPerTenant` | `3` | How many live sessions one tenant may hold open. Checked before the provider is called, so a rejected request never leaves a billed session behind. |
| `MaxSessionDuration` | `00:30:00` | How long a session may stay open before it is closed. |
| `PendingSessionTimeout` | `00:02:00` | How long a created session waits for its media peer. After this the record closes as `Abandoned` — not `Error`, because an unused session is not a failure. |
| `MaxConcurrentDelegations` | `2` | How many delegations may run at once in one session. The provider decides when to delegate, so without this ceiling it decides how many agent runs you start. |
| `MaxAppendsPerDelegation` | `12` | How many appends one delegation may push back into the conversation. |
| `DelegationTimeout` | `00:02:00` | How long one delegated run may take. |
| `MaxTranscriptLedgerCharacters` | `20000` | How much transcript is kept for cutting delegations from. Oldest entries drop first, so a long conversation cannot grow without limit. |
| `MaxLedgerEntriesPerDelegation` | `40` | How many transcript entries one delegation's prompt may carry. |
| `DelegationMode` | `Client` | Who executes delegated work. `Client` means your agents do, and it is the only mode. A name that is not a mode stops the host at startup. |
| `Instructions` | *(none)* | System instructions for the live model — for example, telling it to delegate rather than guess. |
| `PersistTranscript` | `true` | Whether the conversation text is written to durable session history. See [Privacy and retention](/guides/voice/#privacy-and-retention). |

The OpenAI provider reads `Tracon:Providers:OpenAI:Live`, bound to
`OpenAILiveOptions`:

| Setting | Default | What it does |
|---|---|---|
| `Model` | `gpt-live-1` | The live model. |
| `Voice` | *(provider default)* | The output voice. |
| `Endpoint` | `https://api.openai.com/v1/` | The API root. |
| `EndpointConfigurationName` | *(none)* | The name of a configuration key the API root is read from when a session opens. A value that is not an absolute address leaves the last valid one in place. |
| `MaxAppendCharacters` | `1000` | The per-append ceiling. The provider states its limit in tokens; Tracon ships no tokenizer, so the limit is converted once and conservatively — text over it is split, never dropped. |
| `Timeout` | `00:00:30` | The timeout of the session-creation call. |

The API key comes from `Tracon:Providers:OpenAI:ApiKey`; the live provider does
not take one of its own. When `UseOpenAI()` names a configuration key for the key
([change the provider key without a restart](/guides/model-providers/#change-the-provider-key-without-a-restart)),
a session reads the key and the live address **once**, before it is created, and uses that
pair for the creation and for the sideband attach, so a rotation between the two calls
never splits one session across two keys. The sideband socket keeps the key it opened with;
the next session reads the new one. The live address always goes through the outbound
address guard, whether you write it in code or name a configuration key for it.

## Tenant policy and credentials

A live session is bound to a tenant, and it obeys the tenant's provider rules exactly
as a model call does ([egress and per-tenant credentials](/concepts/governance/)).
Before anything else happens — no session row, no concurrency slot, no provider call:

- The tenant's egress policy must allow the live provider's name (`openai` for
  `UseOpenAILive()`). Otherwise `POST /api/voice/live/sessions` answers `403` and the
  tenant's audio never reaches the provider.
- A tenant with its own binding for that provider gets its own key on **both** calls:
  the session creation and the sideband attach. A binding whose configuration key has
  no value answers `403`; the session does not fall back to the shared key.
- A binding that sets an endpoint override answers `403`: the override names a chat API
  base, not a live session surface, so the session is not opened rather than sent
  somewhere the tenant did not choose.

A custom `ILiveVoiceProvider` receives the tenant's key only if it sets
`SupportsTenantCredentials` to `true` and implements `AttachSessionAsync`; the key then
arrives in `LiveVoiceCreateRequest.Credential` and `LiveVoiceAttachRequest.Credential`.
A provider that does not opt in is refused (`403`) for a tenant with its own binding,
because it would open the session on its own configured key — the wrong account.

## The endpoints

| Method | Path | Role | Purpose |
|---|---|---|---|
| `POST` | `/api/voice/live/sessions` | Operator | Relay the SDP offer, create the session, attach the sideband |
| `DELETE` | `/api/voice/live/sessions/{voiceSessionId}` | Operator | Close the session and write its record |
| `GET` | `/api/voice/live/sessions/{voiceSessionId}` | Reader | Report state, duration and delegation count |

These are plain HTTP, so they use the ordinary bearer layer — the subprotocol token
that the conversation WebSocket needs does not apply here.

`POST` takes `{ sessionId, agent, sdp, voice? }` and answers
`{ voiceSessionId, sdp, model, persistTranscript }`. Hand the `sdp` to
`RTCPeerConnection.setRemoteDescription` and the media flows.

A provider that refuses the create call, or accepts it and then refuses the sideband handshake, is answered `502`.

A caller that may not reach a session is told the session does not exist, in exactly
the words a genuinely missing session produces. That is deliberate: a distinguishable
`403` would tell an attacker which session ids are real in someone else's tenant.

## Know when a session has ended

A session writes its record twice: once when the provider session opens, and once when the
session ends (the client closes it, the provider closes it, the session times out or the host
stops). Register an `IVoiceSessionObserver` to be told about the second one. It is called once
for each session, after the closing record was written, with that record and whether the store
took it; the record that opens the session never calls it.

```csharp
using Microsoft.Extensions.Logging;

public sealed class LogEndedSessions(ILogger<LogEndedSessions> logger) : IVoiceSessionObserver
{
    public ValueTask OnEndedAsync(VoiceSessionEnded ended, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Voice session {SessionId} ended: {Reason}", ended.Record.SessionId, ended.Record.EndReason);

        return ValueTask.CompletedTask;
    }
}

builder.Services.AddSingleton<IVoiceSessionObserver, LogEndedSessions>();
```

The rules every observer follows are in
[the conversation lifecycle guide](/guides/voice-conversation-lifecycle/#know-when-a-conversation-has-ended):
queue the work and return, ten seconds for all observers together, and a failing observer
changes nothing for the others. The same observers serve the conversation Tracon runs itself
and this path, so tell them apart by `Record.Provider` and `Record.EndReason`. A session that
fails to open (the provider refuses it) ends with `Error` and is announced too, although its
opening record was never written.

The observers are told **in the background**. A session closed with `DELETE` answers once its
record is written, so an observer that hangs never holds an operator's request, and the sweeper
that closes expired sessions is not slowed by it. A host that stops writes the closing record of
every open session first, one session at a time, and only then waits for the observers that are
still running: they run together, so the wait is ten seconds at most however many sessions were
open. A `ShutdownTimeout` shorter than that ends the wait early and the observers still running
are cut off; the records are already written.

## What the provider-hosted path gives up

This is a real trade, and the honest list is short but sharp:

| What you lose | Why it matters |
|---|---|
| **Tracon does not see most of the conversation** | The media flows between the browser and the provider. The content guard never inspects what is spoken, so the model can say a sentence Tracon never reviewed. |
| **Not every turn is a run** | Only delegations produce runs. Token accounting, quota and guards cover the **delegated work**, not the chat around it. |
| **`PersistAudio` does not apply** | There is no audio passing through Tracon to store. That setting belongs to `UseVoiceConversation()` and is ignored here. |
| **The caller's audio goes to a third party** | Nothing is stored by Tracon, but the transmission itself is a change worth telling your users about. |
| **The transcript text is durable by default** | See [Privacy and retention](/guides/voice/#privacy-and-retention) below. |
| **Your own speech providers are unused** | `ISpeechTranscriber` and `ISpeechSynthesizer` are not called on this path. |
| **The spend ceiling is duration, not quota** | Voice seconds are not a quota unit. `MaxSessionDuration` and `MaxConcurrentSessionsPerTenant` are what bound the cost. |

None of this makes `UseVoiceConversation()` obsolete. For any provider without a
realtime API, it remains the right layer.

## Cost

A live session is billed by wall-clock duration, and the number in the record is the
**provider's**, not a local stopwatch: Tracon does not carry the media and cannot
time it honestly. When the provider reports nothing, `liveSeconds` stays `null` rather
than being invented.

Price the model per minute:

```json
{
  "Tracon": {
    "Pricing": {
      "Currency": "USD",
      "Voice": { "openai": { "gpt-live-1": { "PerMinute": 0.60 } } }
    }
  }
}
```

`GET /api/voice/sessions` then reports `provider`, `model`, `liveSeconds` and a `cost`
object. With no price configured, `cost` is `null` — never `0`, which would claim the
conversation was free.

:::caution[This figure is not the whole bill]
`cost` covers the **voice connection only**. Every delegated task also produces a
`runs` row with its own token cost, which is deliberately not repeated here. The
honest total is this cost plus the session's run costs.
:::

## Read next

- [Voice and live conversation](/guides/voice/) — speech tools and the WebSocket conversation Tracon runs itself
- [Model providers](/guides/model-providers/) — the providers that offer a hosted live session
- [Governance](/concepts/governance/) — the tenant policy and credentials a session uses
