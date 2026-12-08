import { useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { TraconError, client, ownTenantHeaders, unwrap } from '../lib/api';
import { setToken, useToken, useTokenRejected } from '../lib/auth';
import { setProtocol } from '../lib/protocol';
import { useT } from '../lib/i18n';
import { Button, Field, Loading, Panel, TextInput } from './ui';
import { TraconMark } from './icons';
import type { TraconMetaResponse as Meta } from '@tracon/client';
import type { AgentDescriptor } from '../lib/server-types';

/**
 * Decides whether the console can talk to the API, and explains it when it cannot.
 *
 * `/api/meta` is reachable without authentication precisely so
 * this screen can exist: the console has no other way to learn which of the
 * three access layers is switched on.
 */

export function AccessGate({ children }: { children: (meta: Meta) => ReactNode }): ReactNode {
  const t = useT();
  const token = useToken();
  const rejected = useTokenRejected();

  // Without a periodic refetch, an already-open tab had no way
  // to notice the server died short of a REAL window blur/focus cycle (a
  // synthetic focus event does not trigger TanStack Query's default
  // `refetchOnWindowFocus`, and Kestrel going down does not flip
  // `navigator.onLine`, so `refetchOnReconnect` never fires either) — the
  // 'unreachable' card below was reachable in principle but never actually
  // shown once the shell had already loaded successfully once. A failed
  // background refetch still flips `isError` even though `data` is kept from
  // the last success (TanStack Query's `QueryObserverRefetchErrorResult`), so
  // polling alone is enough to close this gap. The FIRST paint of a fully
  // cold load (server down before any JS runs) is a separate, browser-level
  // failure this cannot reach — see `.md`.
  // Keyed by the token: the server tells its version and stores only to a caller it admits, so the answer read before
  // sign-in is narrower than the one after it. A new key starts pending, so only the current answer is rendered.
  const meta = useQuery({
    queryKey: ['meta', token],
    // Asked as the operator's own tenant (an empty header is no header): a target tenant the server refuses must
    // not lock the whole console, because the banner that leads back is inside it.
    // The answer names the installation's headers and sub-protocols (`null` until the server admits the caller); they
    // are stored before the probe or any screen sends a request.
    queryFn: async () => {
      const answer = (await unwrap(client.GET('/api/meta', { headers: ownTenantHeaders() }))) as Meta;

      setProtocol(answer.protocol);

      return answer;
    },
    retry: false,
    refetchInterval: 30_000,
  });

  // The shell is served without the bearer-token check, so reaching this code
  // says nothing about whether data endpoints will answer. One cheap probe does.
  const probe = useQuery({
    queryKey: ['probe', token],
    queryFn: () => unwrap(client.GET('/api/agents', { headers: ownTenantHeaders() })) as Promise<AgentDescriptor[]>,
    enabled: meta.isSuccess,
    retry: false,
  });

  // 🚨 `rows={1}`, not the default four. This is the whole-app connect state:
  // there is no list arriving behind it whose height a skeleton should hold
  // open, so four bars would be a progress bar the user waits on rather than a
  // placeholder for something.
  if (meta.isPending) {
    return (
      <Centered>
        <Loading rows={1} label={t('access.connecting')} />
      </Centered>
    );
  }

  if (meta.isError) {
    return (
      <Centered>
        <Card title={t('access.unreachable.title')}>
          <p className="text-base text-muted">
            {t('access.unreachable.body', { path: 'api/meta' })}
          </p>
          <p className="mt-2 text-sm text-subtle">
            {meta.error instanceof Error ? meta.error.message : String(meta.error)}
          </p>
        </Card>
      </Centered>
    );
  }

  const error = probe.error;

  if (error instanceof TraconError && error.status === 401) {
    return <Centered><TokenPrompt failed={rejected} /></Centered>;
  }

  if (meta.data.authentication.requiresBearerToken && token === null) {
    return <Centered><TokenPrompt failed={false} /></Centered>;
  }

  if (error instanceof TraconError && error.status === 403) {
    return (
      <Centered>
        <Card title={t('access.denied.title')}>
          {/* Server text, shown as it came: the API contract is single-language. */}
          <p className="text-base text-muted">{error.detail ?? error.title}</p>
          {!meta.data.authentication.allowRemoteAccess && (
            <p className="mt-3 text-sm text-subtle">{t('access.denied.remote')}</p>
          )}
          {meta.data.authentication.requiresAuthorizationPolicy && (
            <p className="mt-3 text-sm text-subtle">{t('access.denied.policy')}</p>
          )}
        </Card>
      </Centered>
    );
  }

  if (probe.isPending) {
    return (
      <Centered>
        <Loading rows={1} label={t('access.connecting')} />
      </Centered>
    );
  }

  return children(meta.data);
}

function TokenPrompt({ failed }: { failed: boolean }): ReactNode {
  const t = useT();
  const [value, setValue] = useState('');

  return (
    <Card title={t('access.token.title')}>
      <p className="mb-4 text-base text-muted">{t('access.token.body')}</p>

      <form
        onSubmit={(event) => {
          event.preventDefault();
          setToken(value.trim());
        }}
      >
        <Field label={t('access.token.label')}>
          <TextInput
            type="password"
            autoFocus
            autoComplete="off"
            value={value}
            placeholder={t('access.token.placeholder')}
            onChange={(event) => setValue(event.target.value)}
          />
        </Field>

        {failed && (
          <p role="alert" className="mt-2 text-sm text-danger">
            {t('access.token.rejected')}
          </p>
        )}

        <div className="mt-4">
          <Button type="submit" tone="primary" disabled={value.trim().length === 0}>
            {t('access.continue')}
          </Button>
        </div>
      </form>
    </Card>
  );
}

function Centered({ children }: { children: ReactNode }): ReactNode {
  return <div className="flex min-h-screen items-center justify-center px-4">{children}</div>;
}

function Card({ title, children }: { title: string; children: ReactNode }): ReactNode {
  return (
    <div className="w-full max-w-md">
      <div className="mb-5 flex items-center gap-2.5">
        <TraconMark className="size-7 text-fg" />
        <span className="text-metric font-semibold tracking-tight">Tracon</span>
      </div>
      <Panel className="p-5">
        <h1 className="mb-2 text-section font-semibold">{title}</h1>
        {children}
      </Panel>
    </div>
  );
}
