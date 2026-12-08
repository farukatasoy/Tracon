// Generated — every path, operation and schema, including a readable
// root-level type alias per schema (e.g. `RunRecord`, `AgentDefinition`).
export * from './schema.js';

import type { components } from './schema.js';

/** Wire contracts, by schema name. Example: `Schemas['RunRecord']`. */
export type Schemas = components['schemas'];

// Hand-written — the thin layer over the generated types.
export { TraconError } from './error.js';
export {
  createTraconClient,
  TARGET_TENANT_HEADER,
  type TraconClient,
  type TraconClientOptions,
  type UnauthorizedContext,
} from './client.js';

// Streaming. A `text/event-stream` endpoint needs no special client method —
// pass `parseAs: 'stream'`, or read the `response` every call returns — but it
// does need a decoder, and writing one per consumer is how framing bugs get
// duplicated.
export {
  readSse,
  SseDecoder,
  SseIdleTimeoutError,
  type ReadSseOptions,
  type SseFrame,
} from './sse.js';

// The voice conversation WebSocket: typed frames, the handshake, and the rules a client
// otherwise learns by hanging. See https://tracon.dev/reference/voice-conversation-protocol/.
export {
  createVoiceConversation,
  parseVoiceFrame,
  VOICE_SERVER_FRAME_TYPES,
  VOICE_SUBPROTOCOL,
  VOICE_TOKEN_PREFIX,
  voiceStreamUrl,
  voiceSubProtocols,
  VoiceConversationStateError,
  type VoiceClientFrame,
  type VoiceConversation,
  type VoiceConversationOptions,
  type VoiceEvent,
  type VoiceInputFormat,
  type VoiceProtocolNames,
  type VoiceReadyFrame,
  type VoiceServerFrame,
  type WebSocketFactory,
  type WebSocketLike,
} from './voice.js';
