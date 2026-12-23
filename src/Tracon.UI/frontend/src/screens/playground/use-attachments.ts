import { useCallback, useRef, useState, type RefObject } from 'react';
import { client, unwrapAs } from '../../lib/api';
import type { AttachmentDescriptor } from '../../lib/server-types';

export interface UseAttachmentsResult {
  pending: AttachmentDescriptor[];
  uploading: boolean;
  error: unknown;
  fileInputRef: RefObject<HTMLInputElement | null>;
  upload: (files: FileList | File[]) => Promise<void>;
  remove: (id: string) => void;
  /** Clears pending state, e.g. when starting a new chat. */
  reset: () => void;
  /** Reads the current pending attachments and clears them in one step — what a send() needs. */
  take: () => AttachmentDescriptor[];
}

/**
 * Owns the "attach a file before sending" lifecycle: upload, remove, and the
 * hidden `<input type="file">` it is driven from.
 *
 * Uploaded ahead of the message, not bundled with it: the endpoint is a plain
 * multipart POST, independent from the SSE run request. A file is usable in
 * the *next* `run` call as soon as its descriptor comes back.
 *
 * Every upload is filed under a session, the chat's own one or the id reserved
 * for it, so the session screen lists what the chat attached.
 */
export function useAttachments(reserveSessionId: () => Promise<string>): UseAttachmentsResult {
  const [pending, setPending] = useState<AttachmentDescriptor[]>([]);
  const [uploading, setUploading] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);
  // Bumped by `reset`: an upload started before it belongs to a composer that is gone.
  const generation = useRef(0);

  const upload = useCallback(
    async (files: FileList | File[]) => {
      const started = generation.current;
      // A stale upload changes nothing here: not the pending files, the error or the busy state of the new composer. A
      // file it already stored is left to the `attachments` retention target, which removes it as unowned.
      const stale = (): boolean => generation.current !== started;

      setError(null);
      setUploading(true);
      // Copied before the first await: a picker's list is live, and the composer clears the picker right after this call.
      const selected = Array.from(files);

      try {
        const sessionId = await reserveSessionId();

        for (const file of selected) {
          if (stale()) {
            return;
          }

          const form = new FormData();

          form.append('file', file, file.name);

          const descriptor = await unwrapAs<AttachmentDescriptor>()(
            client.POST('/api/attachments', {
              params: { query: { sessionId } },
              body: form as unknown as { file: string },
            }),
          );

          if (stale()) {
            return;
          }

          setPending((current) => [...current, descriptor]);
        }
      } catch (caught) {
        if (!stale()) {
          setError(caught);
        }
      } finally {
        if (!stale()) {
          setUploading(false);
        }
      }
    },
    [reserveSessionId],
  );

  const remove = useCallback((id: string) => {
    setPending((current) => current.filter((attachment) => attachment.id !== id));
    void client
      .DELETE('/api/attachments/{id}', { params: { path: { id } } })
      .catch(() => {
        // Best effort: the reference is already gone from the next message
        // either way, and the row is orderless clutter at worst.
      });
  }, []);

  const reset = useCallback(() => {
    generation.current += 1;
    setPending([]);
    setError(null);
    setUploading(false);
  }, []);

  // Not `useCallback`: it must read the LATEST `pending` at call time (send()
  // calls it synchronously right before clearing the prompt), and a `pending`
  // dependency would make its identity change on every upload anyway.
  const take = (): AttachmentDescriptor[] => {
    const taken = pending;

    setPending([]);

    return taken;
  };

  return { pending, uploading, error, fileInputRef, upload, remove, reset, take };
}
