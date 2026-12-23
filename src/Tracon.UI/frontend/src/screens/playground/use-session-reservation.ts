import { useCallback, useRef } from 'react';
import { client, unwrapAs } from '../../lib/api';
import type { ConversationResource } from '../../lib/server-types';

export interface SessionReservation {
  /** The session id of this chat: the one it has, or the one conversation reserved for it. */
  reserve: () => Promise<string>;
  /** Drops the reserved id, so the next chat reserves its own. */
  forget: () => void;
}

/**
 * The one conversation id of a chat that has not sent its first message.
 *
 * An upload, conversation mode and the first message all need the session id before any session exists. They share one
 * reservation, so a file attached before the first message belongs to the session that message opens. A reservation
 * writes nothing on the server: a chat left unsent leaves no session behind.
 */
export function useSessionReservation(sessionId: string | null): SessionReservation {
  // The promise, not the id: a send while an upload is still reserving waits for the same one.
  const reserved = useRef<Promise<string> | null>(null);

  const reserve = useCallback((): Promise<string> => {
    if (sessionId !== null) {
      return Promise.resolve(sessionId);
    }

    if (reserved.current !== null) {
      return reserved.current;
    }

    const asked = (async () => (await unwrapAs<ConversationResource>()(client.POST('/v1/conversations'))).id)();

    reserved.current = asked;
    // A refused reservation is not kept: the next attempt asks again. Only if it is still the current one: a new chat may
    // have reserved its own while this one was unanswered.
    asked.catch(() => {
      if (reserved.current === asked) {
        reserved.current = null;
      }
    });

    return asked;
  }, [sessionId]);

  const forget = useCallback(() => {
    reserved.current = null;
  }, []);

  return { reserve, forget };
}
