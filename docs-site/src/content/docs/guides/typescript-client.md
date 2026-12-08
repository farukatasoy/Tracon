---
title: TypeScript client
description: Call the Tracon management API from TypeScript or JavaScript with a client generated from the OpenAPI document, typed end to end.
---

:::note[Preview package]
`@tracon/client` is published as `1.0.0-preview.12`. Install the `next` tag or pin
the exact version; do not use a floating range in production.
:::

`@tracon/client` is the npm counterpart to [`Tracon.Client`](/guides/cli/):
a typed client for the management API (`/api/*`), generated from the same
[OpenAPI document](/openapi/tracon.json), for a caller that is not on .NET —
a Node.js service, a browser admin panel, or a script.

```mermaid
flowchart LR
    accTitle: How the TypeScript client is generated and used
    accDescr: The published OpenAPI document generates typed schema types, createTraconClient wraps them with request signing and error handling, and a call to a running instance either resolves with typed data or throws TraconError.
    DOC["OpenAPI document"] -->|"openapi-typescript"| SCHEMA["Generated types<br/>paths + schemas"]
    SCHEMA --> CLIENT["createTraconClient()"]
    CLIENT -->|"HTTP: baseUrl + /api/*"| SERVER["Running Tracon instance"]
    SERVER -->|"2xx"| DATA["typed data"]
    SERVER -->|"4xx / 5xx"| ERROR["thrown TraconError"]
```

## Install

```bash
npm install @tracon/client@next
```

## Create a client

```ts
import { createTraconClient } from '@tracon/client';

const client = createTraconClient({
  // The application root PLUS the MapTracon prefix. The default prefix
  // is "/tracon"; an app that called MapTracon("/control") needs
  // "https://example.com/control" instead.
  baseUrl: 'https://example.com/tracon',
  token: 'a-secret-token', // or a function called per request
  onUnauthorized: ({ token }) => {
    // The server answered 401 — your app decides what that means: drop the
    // stored token, redirect to sign-in, or prompt for a new one. `token` is
    // the one the refused request carried (`null` for none). Drop a stored
    // token only when it still equals `token`: an answer can arrive after the
    // user entered a new one.
  },
});
```

`baseUrl` needs the prefix because `MapTracon`'s mount point is a runtime
parameter, not a fixed value. The published OpenAPI document does carry the
default `/tracon` prefix; generation strips it into a throwaway intermediate
so the generated paths are mount-independent, and `baseUrl` supplies the mount
back at run time. If a request went to a generated bare path with no `baseUrl`
prefix, a server mounted anywhere but the default would answer every call with a
silent `404`.

`token` can be a function instead of a fixed string, so a caller whose token
rotates or is read from storage per request never has to rebuild the client.

## A typed call

```ts
const { data: agents } = await client.GET('/api/agents');
```

The path, its parameters, its request body, and its response are all checked
at compile time against the OpenAPI document. A schema type is also exported
by name for every schema in the document, so a response can be typed without
indexing into the generated `components` object:

```ts
import type { RunRecord } from '@tracon/client';
```

## A request needs only what the schema requires

A body type lists every member, and only the ones the schema marks required have to be
there:

```ts
await client.POST('/api/agents', {
  body: { name: 'support', model: { provider: 'openai', model: 'gpt-5.4-mini' } },
});
```

A free-form member — a model's `providerSettings`, the `metadata` of an agent or a skill —
takes a string-keyed object, `null`, or nothing at all. An eval suite's `checks` takes an
array of checks, and a schedule's `payload` takes any JSON value (usually an array of
items); both also take `null` or nothing. The server reads `null` and a missing member the
same way: as empty.

```ts
await client.POST('/api/agents', {
  body: {
    name: 'support',
    model: {
      provider: 'anthropic',
      model: 'claude-sonnet-4-5',
      providerSettings: { 'anthropic.promptCaching': true },
    },
    metadata: { owner: 'platform' },
  },
});
```

A member the server fills in when it is left out stays optional in the type, and the
type's `@default` note says what the server applies: an MCP server's `enabled` and
`requiresApproval` are both `true`, so `{ endpoint }` alone registers an enabled server
whose tools still ask for approval.

## Errors are thrown, not returned

The underlying `openapi-fetch` library returns `{ data, error }` for every
call. This client wraps that so a failed response instead **throws**
`TraconError` — a call either resolves with `data`, or the call rejects:

```ts
import { TraconError } from '@tracon/client';

try {
  await client.GET('/api/agents/{name}', { params: { path: { name: 'missing' } } });
} catch (error) {
  if (error instanceof TraconError) {
    console.error(error.status, error.title, error.detail);
  }
}
```

`title` and `detail` come from the server's `application/problem+json` body
and are shown exactly as the server wrote them — this client does not
translate them, the same rule the server itself follows for error text.

## Streaming responses

Seven operations answer `text/event-stream` instead of JSON: agent `run`, the
run event stream, workflow `run`/`resume`/`respond`, and the OpenAI-compatible
`responses` and `chat/completions` endpoints.

These go through the same typed client. Pass `parseAs: 'stream'` so the body is
not parsed as JSON, then decode the frames with `readSse`:

```ts
import { createTraconClient, readSse } from '@tracon/client';

const { response } = await client.POST('/api/agents/{name}/run', {
  params: { path: { name: 'support' } },
  body: { message: 'Where is order 4182?' },
  parseAs: 'stream',
});

for await (const frame of readSse(response)) {
  console.log(frame.id, frame.event, frame.data);
}
```

`readSse` yields one `SseFrame` per event — `{ id, event, data }`, with
multi-line `data` joined by newlines and comment keep-alives skipped. It decodes
incrementally, so a frame split across network chunks is reassembled rather than
mis-parsed. `SseDecoder` is exported too, for a transport that is not a `fetch`
`Response`.

### Noticing a connection that died quietly

A connection can stop without closing: a laptop sleeps, a proxy times out, a
network changes underneath an open body. Nothing throws — the reader waits on a
chunk that never comes, and a caller cannot tell that apart from a run that is
still working. Give `readSse` an idle timeout and it ends the stream with an
`SseIdleTimeoutError` instead:

```ts
import { readSse, SseIdleTimeoutError } from '@tracon/client';

try {
  for await (const frame of readSse(response, { idleTimeoutMs: 30_000 })) {
    console.log(frame.event, frame.data);
  }
} catch (error) {
  if (error instanceof SseIdleTimeoutError) {
    // The run itself is unaffected — reconnect and the events replay.
  }
}
```

The threshold counts **bytes, not frames**. Tracon sends a `: waiting` comment
on a run's event stream every `RunEventPollInterval` (250 ms by default), and on
every other stream - a workflow run, an agent run - whenever it has written
nothing for `StreamKeepAliveInterval` (15 seconds by default). `readSse` skips
comments, so a run that is thinking yields no frames at all while it thinks,
and a frame-based timeout would cut it off. The run event stream also opens with a
`retry: 3000` block, the delay a browser's `EventSource` waits before it reconnects;
it carries no data, so `readSse` drops it the same way. Set the threshold above the
longer of those intervals, with room for a slow link. Leave the option out
and the stream waits forever, which is the behavior every existing caller
already has.

`EventSource` is deliberately not used here: it cannot send an `Authorization`
header and cannot issue a `POST`, and these endpoints need both.

The two OpenAI-compatible endpoints choose JSON or SSE from the `stream` flag in
the request body, so send `stream: true` when you read them this way — see
[the OpenAI-compatible API guide](/guides/openai-api/).

## Talk to a voice conversation

A host that called `UseVoiceConversation()` serves a WebSocket, and `createVoiceConversation`
speaks its [protocol](/reference/voice-conversation-protocol/): it opens the socket with the
token in a subprotocol (never in the address), sends `start`, and gives you every frame as a
typed value.

```ts
import { createVoiceConversation } from '@tracon/client';

const conversation = createVoiceConversation({
  baseUrl: 'https://example.com/tracon', // the same base as createTraconClient
  sessionId: 'lesson-42',
  agent: 'coach',
  token: () => currentToken(),
  inputFormat: 'pcm16',
});

await conversation.ready; // rejects with the server's text if start was refused

conversation.sendAudio(pcmChunk); // from your AudioWorklet
conversation.commit(); // your voice activity detection decided the utterance ended

for await (const event of conversation.events()) {
  if (event.kind === 'frame') {
    switch (event.frame.type) {
      case 'text':
        caption(event.frame.delta);
        break;
      case 'done':
      case 'idle': // a commit that closed no turn: listen again
        listen();
        break;
      case 'ended': // the agent or the host's time limit ended it (event.frame.reason); do not reconnect
        break;
    }
  } else if (event.kind === 'audio') {
    play(event.data); // between an audioStart and an audioEnd
  } else if (event.kind === 'closed') {
    break;
  }
}
```

A host that has its own sign-in offers its token in a subprotocol of its own with
`subProtocols` (a list, or a function that returns one when the socket opens), for example
`subProtocols: () => ['host.bearer.' + currentJwt()]`. Keep `token` for Tracon's own token. The
[voice guide](/guides/voice-conversation-lifecycle/#carry-your-own-token-from-the-browser) shows the host side. A value the
subprotocol header cannot carry, the protocol itself and the prefix of Tracon's own token are refused
with a `TypeError` before the socket opens.

An installation that sets `Tracon:Identity:Name` speaks its own subprotocol names, such as
`acme.voice.v1` and `acme.token.`. Pass them as `protocol: { subProtocol, tokenPrefix }`, after you
read them from `GET /api/meta` (`protocol.voiceSubProtocol`, `protocol.voiceTokenSubProtocolPrefix`)
with the caller's token. The same installation renames the target tenant header; give
`createTraconClient` its name as `targetTenantHeader` (`protocol.targetTenantHeader`). See
[the names Tracon shows on the wire](/getting-started/security/#the-names-tracon-shows-on-the-wire).

Three rules the client enforces so you do not learn them by hanging. Audio, `commit` and
`cancel` are refused until `ready` has arrived, and after the conversation ended or closed:
they throw `VoiceConversationStateError` instead of writing to a socket that will ignore them.
`events()` can be taken once. And a text frame the client does not know (a newer server) comes
as `{ kind: 'unknown' }` and is safe to ignore.

The runtime needs a global `WebSocket`: browsers and Node 22 and later have one. For an older
Node, pass `webSocket: (url, protocols) => new WebSocket(url, protocols)` from the `ws`
package. The client does not record the microphone, play the audio or detect the end of
speech: the server runs no voice activity detection, so `commit()` is your call.

## What this client does not cover

**Token storage.** This client reads the token you supply on every request —
it never reads or writes `localStorage`, a cookie, or anything else. Store it
however the rest of your application already does.

## Checking for schema drift

The generated types ship as part of the package, committed rather than built
on install. If you work in the Tracon repository itself and change the
OpenAPI document, regenerate the client's types before committing:

```bash
npm run generate   # OpenAPI document -> generated types (committed)
npm run build       # compiles the package
npm test            # includes a schema-drift check against the OpenAPI document
```

`npm run generate` is a development step — it is not part of `npm run build`
and does not run automatically. A committed type that no longer matches the
OpenAPI document fails the drift check rather than shipping silently out of
sync.

## Read next

- [Typed client and CLI](/guides/cli/) — the .NET counterpart, generated from the same document
- [Versions and upgrades](/reference/versioning/) — how this package's version tracks the NuGet family
- [HTTP API conventions](/http-api/) — authentication, paging, and error shapes this client wraps
