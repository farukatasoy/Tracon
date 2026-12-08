import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import type { TraconMetaResponse } from '@tracon/client';
import { setToken } from '../lib/auth';
import { installApiMock, testMeta } from '../test/api-fixtures';
import { renderScreen, screen } from '../test/render';
import { AccessGate } from './access-gate';

const TOKEN = 'operator-token';

/** What the server answers a caller it does not admit: the authentication method, never the version or the stores. */
const narrow: TraconMetaResponse = {
  ...testMeta,
  version: null,
  storage: null,
  authentication: { requiresBearerToken: true, allowRemoteAccess: false, requiresAuthorizationPolicy: false },
};

const full: TraconMetaResponse = {
  ...narrow,
  version: '1.2.3',
  storage: testMeta.storage,
};

const signedIn = (headers?: Headers) => headers?.get('Authorization') === `Bearer ${TOKEN}`;

describe('AccessGate', () => {
  let restoreFetch: () => void = () => {};

  afterEach(() => {
    restoreFetch();
    setToken(null);
  });

  it('reads the meta again after sign-in, so the console shows the version the server gives only then', async () => {
    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/meta', handler: (_params, _url, _body, headers) => (signedIn(headers) ? full : narrow) },
      {
        method: 'GET',
        pattern: 'api/agents',
        handler: (_params, _url, _body, headers) =>
          signedIn(headers)
            ? []
            : new Response(JSON.stringify({ title: 'Authentication failed', status: 401 }), {
                status: 401,
                headers: { 'Content-Type': 'application/problem+json' },
              }),
      },
    ]);

    const user = userEvent.setup();

    renderScreen(
      <AccessGate>
        {(meta) => (
          <p>
            version {meta.version ?? 'none'} · storage {meta.storage?.runStore ?? 'none'}
          </p>
        )}
      </AccessGate>,
    );

    await user.type(await screen.findByLabelText('Token'), TOKEN);
    await user.click(screen.getByRole('button', { name: 'Continue' }));

    expect(await screen.findByText('version 1.2.3 · storage Test')).toBeTruthy();
    expect(screen.queryByText(/version none/)).toBeNull();
  });

  it('names no server setting when the token is refused', async () => {
    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/meta', handler: () => narrow },
      {
        method: 'GET',
        pattern: 'api/agents',
        handler: () =>
          new Response(JSON.stringify({ title: 'Authentication failed', status: 401 }), {
            status: 401,
            headers: { 'Content-Type': 'application/problem+json' },
          }),
      },
    ]);

    const user = userEvent.setup();

    renderScreen(<AccessGate>{() => <p>inside</p>}</AccessGate>);

    await user.type(await screen.findByLabelText('Token'), 'wrong');
    await user.click(screen.getByRole('button', { name: 'Continue' }));

    const alert = await screen.findByRole('alert');

    expect(alert.textContent).toContain('The server rejected that token.');
    expect(alert.textContent).not.toMatch(/Tracon|AuthToken/);
  });
});
