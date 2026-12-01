import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fixture, installApiMock } from '../test/api-fixtures';
import { renderScreen, screen, waitFor, within } from '../test/render';
import { switchTenant } from '../lib/tenant';
import { QuotaPanel, TenantQuotaSection } from './quota-panel';
import { QueryClient } from '@tanstack/react-query';

const HEADER = 'X-Tracon-Target-Tenant';

const globexUsage = {
  tenantId: 'globex',
  timeZone: 'UTC',
  usage: [],
  definitions: [
    {
      id: '01a12790-0000-7000-8000-000000000009',
      tenantId: 'globex',
      agentName: null,
      period: 'Daily',
      maxRuns: 100,
      maxTokens: null,
      maxCost: null,
      enabled: true,
      createdAt: '2026-11-30T09:00:00Z',
      updatedAt: '2026-11-30T09:00:00Z',
    },
  ],
  dailyResetsAt: '2026-12-01T00:00:00Z',
  monthlyResetsAt: '2027-01-01T00:00:00Z',
};

/** The requests the section sent to a tenant route, with the target tenant header each carried. */
function tenantRouteCalls(): { method: string; path: string; target: string | null }[] {
  return vi
    .mocked(fetch)
    .mock.calls.filter(([input]) => input instanceof Request && new URL(input.url).pathname.includes('/api/tenants/'))
    .map(([input]) => {
      const request = input as Request;

      return { method: request.method, path: new URL(request.url).pathname, target: request.headers.get(HEADER) };
    });
}

describe('TenantQuotaSection', () => {
  let restoreFetch: () => void;

  beforeEach(() => {
    window.sessionStorage.clear();
  });

  afterEach(async () => {
    restoreFetch();
    await switchTenant(new QueryClient(), null);
  });

  it('reads and writes the quota rules of the tenant in the route', async () => {
    let sent: unknown;
    const user = userEvent.setup();

    restoreFetch = installApiMock([
      fixture('GET', 'api/tenants/:tenantId/quotas/usage', globexUsage),
      {
        method: 'PUT',
        pattern: 'api/tenants/:tenantId/quotas',
        handler: (params, _url, body) => {
          sent = { tenantId: params.tenantId, body };

          return { ...globexUsage.definitions[0], maxTokens: 5000 };
        },
      },
    ]);

    renderScreen(<TenantQuotaSection tenantId="globex" />);

    expect(await screen.findByTestId('quota-row')).toBeTruthy();

    await user.click(screen.getByTestId('tenant-quota-add'));
    await user.type(screen.getByTestId('quota-max-tokens'), '5000');
    await user.click(screen.getByTestId('quota-save'));

    await waitFor(() =>
      expect(sent).toEqual({
        tenantId: 'globex',
        body: { agentName: null, period: 'Daily', maxRuns: null, maxTokens: 5000, maxCost: null, enabled: true },
      }),
    );
  });

  // A quota of another tenant is named by the route. While the console visits a tenant read-only, the visit header
  // would make the server refuse the write; the section sends the header empty, which is the operator's own tenant.
  it('sends the requests as the operator’s own tenant while the console visits another one', async () => {
    const user = userEvent.setup();

    await switchTenant(new QueryClient(), 'acme');

    restoreFetch = installApiMock([
      fixture('GET', 'api/tenants/:tenantId/quotas/usage', globexUsage),
      fixture('DELETE', 'api/tenants/:tenantId/quotas/:id', null, 204),
    ]);

    renderScreen(<TenantQuotaSection tenantId="globex" />);

    await user.click(await screen.findByRole('button', { name: 'Delete' }));

    await waitFor(() => expect(tenantRouteCalls().some((call) => call.method === 'DELETE')).toBe(true));

    const calls = tenantRouteCalls();

    expect(calls.length).toBeGreaterThan(1);

    for (const call of calls) {
      expect(call.path).toContain('/api/tenants/globex/quotas');
      expect(call.target).toBe('');
    }
  });

  // The console's own usage list shows the tenant it looks at; a write to that tenant's quotas from the tenant section must
  // not leave it stale on the same screen.
  it('refetches the console’s own usage after a tenant quota is deleted', async () => {
    const user = userEvent.setup();

    restoreFetch = installApiMock([
      fixture('GET', 'api/quotas/usage', globexUsage),
      fixture('GET', 'api/tenants/:tenantId/quotas/usage', globexUsage),
      fixture('DELETE', 'api/tenants/:tenantId/quotas/:id', null, 204),
    ]);

    const ownUsageReads = () =>
      vi.mocked(fetch).mock.calls.filter(([input]) => input instanceof Request && new URL(input.url).pathname.endsWith('/api/quotas/usage')).length;

    renderScreen(
      <>
        <QuotaPanel />
        <TenantQuotaSection tenantId="globex" />
      </>,
    );

    await waitFor(() => expect(ownUsageReads()).toBe(1));

    // The tenant section's own row, once it has loaded: the console's panel lists the same rule above it.
    await user.click(await within(await screen.findByTestId('tenant-quotas')).findByRole('button', { name: 'Delete' }));

    await waitFor(() => expect(ownUsageReads()).toBe(2));
  });
});
