import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta } from '../test/api-fixtures';
import { renderScreen, screen } from '../test/render';
import { JobDetailScreen } from './job-detail';

function detail(overrides: Record<string, unknown>) {
  return {
    job: {
      id: 'job-1',
      tenantId: 'default',
      handlerKey: 'tracon.webhook-delivery',
      targetName: 'order-service',
      status: 'Failed',
      lane: 'default',
      payload: {},
      attempt: 5,
      maxAttempts: 5,
      totalItems: 0,
      doneItems: 0,
      failedItems: 0,
      scheduledFor: '2026-12-23T10:00:00Z',
      createdAt: '2026-12-23T10:00:00Z',
      ...overrides,
    },
    items: [],
  };
}

const operator = { ...testMeta, roles: { canRead: true, canOperate: true, canAdminister: false, canAdministerPlatform: false } };
const reader = { ...testMeta, roles: { canRead: true, canOperate: false, canAdminister: false, canAdministerPlatform: false } };

describe('JobDetailScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('links a webhook job to the subscription and names redeliver as the way to run it again', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/jobs/:id', detail({}))]);

    renderScreen(<JobDetailScreen id="job-1" meta={testMeta} />);

    const target = await screen.findByRole('link', { name: 'order-service' });

    expect(target.getAttribute('href')).toContain('settings?webhook=order-service');
    expect(screen.getByRole('link', { name: 'Redeliver from the webhook' }).getAttribute('href')).toContain(
      'settings?webhook=order-service',
    );
  });

  it('leaves the target of a host job as plain text and offers no way to run it again', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/jobs/:id', detail({ handlerKey: 'contoso.report', targetName: 'monthly' })),
    ]);

    renderScreen(<JobDetailScreen id="job-1" meta={testMeta} />);

    expect(await screen.findByText(/monthly/)).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'monthly' })).toBeNull();
    expect(screen.queryByTestId('job-retry')).toBeNull();
  });

  it('shows the way to run it again only to a caller whose role reaches it', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/jobs/:id', detail({}))]);

    // Redeliver is an administrator action: an operator sees the link to the target, not the action.
    renderScreen(<JobDetailScreen id="job-1" meta={operator} />);

    expect(await screen.findByRole('link', { name: 'order-service' })).toBeTruthy();
    expect(screen.queryByTestId('job-retry')).toBeNull();
  });

  it('sends only an administrator to the schedule: the jobs screen lists schedules for no one else', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/jobs/:id', detail({ handlerKey: 'tracon.agent-run', targetName: 'support', scheduleId: 's-1' })),
    ]);

    const view = renderScreen(<JobDetailScreen id="job-1" meta={operator} />);

    expect(await screen.findByRole('link', { name: 'support' })).toBeTruthy();
    expect(screen.queryByTestId('job-retry')).toBeNull();
    view.unmount();

    renderScreen(<JobDetailScreen id="job-1" meta={testMeta} />);

    expect((await screen.findByRole('link', { name: 'Trigger its schedule' })).getAttribute('href')).toContain('jobs');
  });

  it('shows an operator where to replay a failed agent run, and a reader nothing', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/jobs/:id', detail({ handlerKey: 'tracon.agent-run', targetName: 'support' })),
    ]);

    const view = renderScreen(<JobDetailScreen id="job-1" meta={operator} />);

    expect((await screen.findByRole('link', { name: 'Replay its run' })).getAttribute('href')).toContain('runs/job-1');
    view.unmount();

    renderScreen(<JobDetailScreen id="job-1" meta={reader} />);

    expect(await screen.findByRole('link', { name: 'support' })).toBeTruthy();
    expect(screen.queryByTestId('job-retry')).toBeNull();
  });
});
