import userEvent from '@testing-library/user-event';
import { QueryClient } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installApiMock, testMeta } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
import { switchTenant } from '../lib/tenant';
import { visibleNavigation } from '../components/navigation';
import { TenantsScreen } from './tenants';

const HEADER = 'X-Tracon-Target-Tenant';

const acme = { id: '01a12790-0000-7000-8000-00000000000a', slug: 'acme', displayName: 'Acme' };

/** The requests the screen sent to the tenant routes, with the target tenant header each carried. */
function tenantCalls(): { method: string; path: string; target: string | null }[] {
  return vi
    .mocked(fetch)
    .mock.calls.filter(([input]) => input instanceof Request && /\/api\/tenants(\/|$)/.test(new URL(input.url).pathname))
    .map(([input]) => {
      const request = input as Request;

      return { method: request.method, path: new URL(request.url).pathname, target: request.headers.get(HEADER) };
    })
    .filter((call) => !call.path.endsWith('/current'));
}

describe('TenantsScreen', () => {
  let restoreFetch: () => void;

  beforeEach(() => {
    window.sessionStorage.clear();
    vi.mocked(fetch).mockClear();
  });

  afterEach(async () => {
    restoreFetch();
    await switchTenant(new QueryClient(), null);
  });

  it('is not offered and sends no request without platform authority', () => {
    restoreFetch = installApiMock([]);
    const rights = { ...testMeta.roles, canAdministerPlatform: false };

    renderScreen(<TenantsScreen meta={{ ...testMeta, roles: rights }} />);

    expect(screen.getByTestId('unauthorized')).toBeTruthy();
    expect(tenantCalls()).toEqual([]);
    const paths = visibleNavigation(rights).flatMap((group) => group.items.map((item) => item.path));
    expect(paths).not.toContain('tenants');
    expect(visibleNavigation(testMeta.roles).flatMap((group) => group.items.map((item) => item.path))).toContain('tenants');
  });

  it('writes every record as the operator’s own tenant while the console visits another one', async () => {
    const user = userEvent.setup();
    const saved: unknown[] = [];
    await switchTenant(new QueryClient(), 'globex');
    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/tenants', handler: () => [acme] },
      {
        method: 'PUT',
        pattern: 'api/tenants/:slug',
        handler: (params, _url, body) => {
          saved.push({ slug: params['slug'], body });

          return { ...acme, slug: params['slug'] };
        },
      },
      { method: 'DELETE', pattern: 'api/tenants/:slug', handler: () => null, status: 204 },
    ]);

    renderScreen(<TenantsScreen meta={testMeta} />);

    await screen.findByTestId('tenant-record-row-acme');

    await user.type(screen.getByTestId('tenant-record-key'), ' Initech ');
    await user.type(screen.getByTestId('tenant-record-name'), 'Initech Ltd');
    await user.click(screen.getByTestId('tenant-record-add'));

    await user.click(screen.getByTestId('tenant-rename-acme'));
    await user.clear(screen.getByTestId('tenant-rename-input'));
    await user.type(screen.getByTestId('tenant-rename-input'), 'Acme Inc');
    await user.click(screen.getByTestId('tenant-rename-save'));

    await user.click(screen.getByTestId('tenant-remove-acme'));

    await waitFor(() => expect(tenantCalls().some((call) => call.method === 'DELETE')).toBe(true));
    expect(saved).toEqual([
      { slug: 'initech', body: { displayName: 'Initech Ltd' } },
      { slug: 'acme', body: { displayName: 'Acme Inc' } },
    ]);

    for (const call of tenantCalls()) {
      expect(call.target).toBe('');
    }
  });

  it('refuses a key that already has a record and one outside the tenant alphabet', async () => {
    const user = userEvent.setup();
    restoreFetch = installApiMock([{ method: 'GET', pattern: 'api/tenants', handler: () => [acme] }]);

    renderScreen(<TenantsScreen meta={testMeta} />);
    await screen.findByTestId('tenant-record-row-acme');
    const add = screen.getByTestId('tenant-record-add') as HTMLButtonElement;

    await user.type(screen.getByTestId('tenant-record-key'), 'ACME');
    expect(add.disabled).toBe(true);
    expect(screen.getByTestId('tenant-record-taken')).toBeTruthy();

    await user.clear(screen.getByTestId('tenant-record-key'));
    await user.type(screen.getByTestId('tenant-record-key'), 'no spaces');
    expect(add.disabled).toBe(true);
  });

  it('says on the screen what removing a record stops, before the button is pressed', async () => {
    restoreFetch = installApiMock([{ method: 'GET', pattern: 'api/tenants', handler: () => [acme] }]);

    renderScreen(<TenantsScreen meta={testMeta} />);

    const consequence = await screen.findByTestId('tenant-records-consequence');
    expect(consequence.textContent).toContain('MCP');
    expect(consequence.textContent).toContain('retention');
    expect(consequence.textContent).toContain('quota usage');
    expect(screen.getByTestId('tenant-remove-acme').getAttribute('aria-describedby')).toBe(consequence.id);
    expect(tenantCalls().map((call) => call.method)).toEqual(['GET']);
  });

  it('offers no settings link while another tenant is shown read-only', async () => {
    await switchTenant(new QueryClient(), 'globex');
    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/tenants', handler: () => [acme] },
      {
        method: 'GET',
        pattern: 'api/tenants/current',
        handler: () => ({ tenantId: 'globex', ownTenantId: 'host', canSwitchTenant: true, crossTenantAccess: 'ReadOnly' }),
      },
    ]);

    renderScreen(<TenantsScreen meta={testMeta} />);
    await screen.findByTestId('tenant-record-row-acme');

    // The records are the installation's and stay writable; the tenant panel would refuse a read-only visit.
    expect(screen.getByTestId('tenant-remove-acme')).toBeTruthy();
    expect(screen.queryByTestId('tenant-settings-acme')).toBeNull();
  });

  it('links a record to the tenant panel with its key filled in', async () => {
    restoreFetch = installApiMock([{ method: 'GET', pattern: 'api/tenants', handler: () => [acme] }]);

    renderScreen(<TenantsScreen meta={testMeta} />);

    expect((await screen.findByTestId('tenant-settings-acme')).getAttribute('href')).toBe('/settings?tenant=acme');
  });
});
