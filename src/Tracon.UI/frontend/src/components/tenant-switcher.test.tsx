import type { ReactNode } from 'react';
import userEvent from '@testing-library/user-event';
import { useQuery } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { client, openStream, unwrapAs } from '../lib/api';
import { setProtocol } from '../lib/protocol';
import { getTargetTenant } from '../lib/tenant';
import { voiceSubProtocols } from '../lib/voice';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { act, renderScreen, screen, waitFor } from '../test/render';
import { routes } from '../app';
import { matchRoute } from '../lib/router';
import type { RunRecord } from '../lib/server-types';
import { AccessGate } from './access-gate';
import { ActiveTenantBanner, TenantSwitcher, effectiveMeta } from './tenant-switcher';

const HEADER = 'X-Tracon-Target-Tenant';

function current(mode: 'Off' | 'ReadOnly' | 'ReadWrite', canSwitch = mode !== 'Off'): FixtureRoute {
  return {
    method: 'GET',
    pattern: 'api/tenants/current',
    handler: () => ({
      tenantId: getTargetTenant() ?? 'host',
      ownTenantId: 'host',
      canSwitchTenant: canSwitch,
      crossTenantAccess: canSwitch ? mode : 'Off',
    }),
  };
}

const directory = fixture('GET', 'api/tenants/directory', [
  { tenantId: 'acme', displayName: 'Acme Corp' },
  { tenantId: 'host', displayName: 'Host' },
  { tenantId: 'globex', displayName: null },
]);

/** A run list that answers from whichever tenant the request was sent for, the way the server does. */
const runs: FixtureRoute = {
  method: 'GET',
  pattern: 'api/runs',
  handler: () => [{ id: `run-of-${getTargetTenant() ?? 'host'}` }],
};

function RunList(): ReactNode {
  const list = useQuery({
    queryKey: ['runs'],
    queryFn: () => unwrapAs<RunRecord[]>()(client.GET('/api/runs')),
  });

  return <ul>{list.data?.map((run) => <li key={run.id}>{run.id}</li>)}</ul>;
}

function Console(): ReactNode {
  return (
    <>
      <TenantSwitcher />
      <ActiveTenantBanner />
      <RunList />
    </>
  );
}

/** The target tenant header of every request sent so far. */
function sentTargets(): (string | null)[] {
  return vi.mocked(fetch).mock.calls.map(([input, init]) =>
    input instanceof Request ? input.headers.get(HEADER) : new Headers(init?.headers).get(HEADER));
}

async function choose(user: ReturnType<typeof userEvent.setup>, tenantId: string): Promise<void> {
  await user.click(await screen.findByTestId('tenant-switcher'));
  await user.click(await screen.findByTestId(`tenant-option-${tenantId}`));
}

describe('TenantSwitcher', () => {
  let restore: () => void;

  beforeEach(() => {
    window.sessionStorage.clear();
  });

  afterEach(async () => {
    restore();
    setProtocol(null);

    // Back to the operator's own tenant, so the module state does not leak into the next test.
    const banner = screen.queryByTestId('tenant-return');

    if (banner) {
      await act(async () => banner.click());
    }
  });

  it('renders nothing when the caller may not switch tenants', async () => {
    restore = installApiMock([current('Off'), runs]);

    renderScreen(<Console />);

    expect(await screen.findByText('run-of-host')).toBeTruthy();
    expect(screen.queryByTestId('tenant-switcher')).toBeNull();
    expect(screen.queryByTestId('tenant-banner')).toBeNull();
  });

  it('lists the directory with the own tenant first and moves every request to the chosen tenant', async () => {
    restore = installApiMock([current('ReadOnly'), directory, runs]);
    const user = userEvent.setup();

    renderScreen(<Console />);
    expect(await screen.findByText('run-of-host')).toBeTruthy();

    await user.click(await screen.findByTestId('tenant-switcher'));
    const options = await screen.findAllByTestId(/^tenant-option-/);
    expect(options[0]?.dataset['testid']).toBe('tenant-option-host');

    await user.click(screen.getByTestId('tenant-option-acme'));

    // The previous tenant's row is gone, not merely refreshed behind the new one.
    expect(await screen.findByText('run-of-acme')).toBeTruthy();
    expect(screen.queryByText('run-of-host')).toBeNull();
    expect(getTargetTenant()).toBe('acme');
    expect(window.sessionStorage.getItem('tracon.targetTenant')).toBe('acme');
    expect(sentTargets().at(-1)).toBe('acme');

    const banner = await screen.findByTestId('tenant-banner');
    expect(banner.textContent).toContain('Acme Corp (acme)');
    expect((await screen.findByTestId('tenant-banner-mode')).textContent).toContain('Read-only');
  });

  it('returns to the own tenant from the banner and stops sending the header', async () => {
    restore = installApiMock([current('ReadWrite'), directory, runs]);
    const user = userEvent.setup();

    renderScreen(<Console />);
    await choose(user, 'globex');
    expect(await screen.findByText('run-of-globex')).toBeTruthy();
    expect((await screen.findByTestId('tenant-banner-mode')).textContent).toContain('Read and write');

    await user.click(screen.getByTestId('tenant-return'));

    expect(await screen.findByText('run-of-host')).toBeTruthy();
    expect(screen.queryByTestId('tenant-banner')).toBeNull();
    expect(getTargetTenant()).toBeNull();
    expect(window.sessionStorage.getItem('tracon.targetTenant')).toBeNull();
    expect(sentTargets().at(-1)).toBeNull();
  });

  it('still accepts a typed tenant when the directory fails', async () => {
    restore = installApiMock([current('ReadOnly'), fixture('GET', 'api/tenants/directory', { title: 'Tenant directory unavailable' }, 500), runs]);
    const user = userEvent.setup();

    renderScreen(<Console />);
    await user.click(await screen.findByTestId('tenant-switcher'));

    expect(await screen.findByTestId('tenant-directory-error')).toBeTruthy();

    await user.type(screen.getByTestId('tenant-search'), 'Initech');
    await user.click(screen.getByTestId('tenant-go-typed'));

    expect(await screen.findByText('run-of-initech')).toBeTruthy();
  });

  it('does not offer a value that cannot be a tenant id', async () => {
    restore = installApiMock([current('ReadOnly'), directory, runs]);
    const user = userEvent.setup();

    renderScreen(<Console />);
    await user.click(await screen.findByTestId('tenant-switcher'));
    await user.type(screen.getByTestId('tenant-search'), '../etc');

    expect(screen.queryByTestId('tenant-go-typed')).toBeNull();
  });

  it('keeps the banner and its way back when the server refuses the tenant', async () => {
    const refusing: FixtureRoute = {
      method: 'GET',
      pattern: 'api/tenants/current',
      handler: () =>
        getTargetTenant() === null
          ? { tenantId: 'host', ownTenantId: 'host', canSwitchTenant: true, crossTenantAccess: 'ReadOnly' }
          : new Response(JSON.stringify({ title: 'Platform authority required', detail: 'Withdrawn.' }), {
              status: 403,
              headers: { 'Content-Type': 'application/problem+json' },
            }),
    };
    restore = installApiMock([refusing, directory, runs]);
    const user = userEvent.setup();

    renderScreen(<Console />);
    await choose(user, 'acme');

    await waitFor(() => expect(screen.getByTestId('tenant-banner').textContent).toContain('Withdrawn.'));

    await user.click(screen.getByTestId('tenant-return'));
    expect(await screen.findByText('run-of-host')).toBeTruthy();
    expect(screen.queryByTestId('tenant-banner')).toBeNull();
  });

  it('asks the access gate as the own tenant, so a refused target cannot lock the console', async () => {
    restore = installApiMock([current('ReadOnly'), directory, runs, fixture('GET', 'api/meta', testMeta), fixture('GET', 'api/agents', [])]);
    const user = userEvent.setup();

    renderScreen(<Console />);
    await choose(user, 'acme');
    await screen.findByText('run-of-acme');

    renderScreen(<AccessGate>{() => <p>shell</p>}</AccessGate>);
    expect(await screen.findByText('shell')).toBeTruthy();

    const gateCalls = vi.mocked(fetch).mock.calls.filter(([input]) =>
      input instanceof Request && /\/api\/(meta|agents)$/.test(new URL(input.url).pathname));
    expect(gateCalls.length).toBeGreaterThan(0);

    for (const [input] of gateCalls) {
      expect((input as Request).headers.get(HEADER)).toBe('');
    }
  });

  it('switches with the header an installation with its own identity names, and never sends the default one', async () => {
    const acme = {
      targetTenantHeader: 'X-Acme-Target-Tenant',
      voiceSubProtocol: 'acme.voice.v1',
      voiceTokenSubProtocolPrefix: 'acme.token.',
      unresolvedConversationsHeader: 'X-Acme-Unresolved-Conversations',
    };
    restore = installApiMock([
      current('ReadWrite'),
      directory,
      runs,
      fixture('GET', 'api/meta', { ...testMeta, protocol: acme }),
      fixture('GET', 'api/agents', []),
      fixture('GET', 'api/runs/:id/events', ''),
    ]);
    const user = userEvent.setup();

    renderScreen(<AccessGate>{() => <Console />}</AccessGate>);
    await choose(user, 'acme');
    await screen.findByText('run-of-acme');
    await openStream('api/runs/r1/events').catch(() => undefined);

    const named = vi.mocked(fetch).mock.calls.map(([input, init]) =>
      input instanceof Request ? input.headers.get(acme.targetTenantHeader) : new Headers(init?.headers).get(acme.targetTenantHeader));

    expect(named.filter((value) => value === 'acme').length).toBeGreaterThanOrEqual(2);
    expect(named.at(-1)).toBe('acme');
    expect(sentTargets().every((value) => value === null)).toBe(true);
    expect(voiceSubProtocols('secret')).toEqual(['acme.voice.v1', 'acme.token.secret']);

    // Back to the own tenant while the fixtures still answer: the gate refetches its answer on every switch.
    await user.click(await screen.findByTestId('tenant-return'));
    expect(await screen.findByText('run-of-host')).toBeTruthy();
  });

  it('sends the header on an event stream too', async () => {
    restore = installApiMock([current('ReadOnly'), directory, runs, fixture('GET', 'api/runs/:id/events', '')]);
    const user = userEvent.setup();

    renderScreen(<Console />);
    await choose(user, 'acme');
    await screen.findByText('run-of-acme');

    await openStream('api/runs/r1/events').catch(() => undefined);

    expect(sentTargets().at(-1)).toBe('acme');
  });
});

describe('effectiveMeta', () => {
  it('takes the write roles away only for a read-only target', () => {
    // Platform authority stays: the routes it opens name their tenant and go as the operator's own tenant.
    expect(effectiveMeta(testMeta, true).roles).toEqual({
      canRead: true,
      canOperate: false,
      canAdminister: false,
      canAdministerPlatform: true,
    });
    expect(effectiveMeta(testMeta, false)).toBe(testMeta);
  });
});

describe('playground while another tenant is shown', () => {
  it('is replaced by an explanation, because its routes never act on another tenant', async () => {
    const restore = installApiMock([]);

    for (const path of ['playground', 'playground/support']) {
      const route = routes(testMeta, testMeta, true).find((candidate) => matchRoute(candidate.pattern, path) !== null);
      const view = renderScreen(<>{route?.render(matchRoute(route.pattern, path)?.params ?? {})}</>);

      expect(await screen.findByText('The playground runs in your own tenant')).toBeTruthy();
      expect(screen.queryByTestId('playground-input')).toBeNull();
      view.unmount();
    }

    restore();
  });
});
