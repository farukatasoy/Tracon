import { TARGET_TENANT_HEADER, VOICE_SUBPROTOCOL, VOICE_TOKEN_PREFIX, type TraconProtocolMeta } from '@tracon/client';

/**
 * The header and sub-protocol names the installation uses.
 *
 * An installation can name its own identity (`Tracon:Identity:Name`), which renames the target tenant header and the
 * voice sub-protocols. The server tells a caller it admits in `GET /api/meta` (`protocol`); `AccessGate` stores that
 * answer here before any other request is sent. Until then, and for a caller the server does not tell, the default
 * names apply.
 */
export const DEFAULT_PROTOCOL: TraconProtocolMeta = {
  targetTenantHeader: TARGET_TENANT_HEADER,
  voiceSubProtocol: VOICE_SUBPROTOCOL,
  voiceTokenSubProtocolPrefix: VOICE_TOKEN_PREFIX,
  unresolvedConversationsHeader: 'X-Tracon-Unresolved-Conversations',
};

let current: TraconProtocolMeta = DEFAULT_PROTOCOL;

/** The names in effect. */
export function getProtocol(): TraconProtocolMeta {
  return current;
}

/** Stores the names the server reported; `null` or `undefined` goes back to the defaults. */
export function setProtocol(protocol: TraconProtocolMeta | null | undefined): void {
  current = protocol ?? DEFAULT_PROTOCOL;
}
