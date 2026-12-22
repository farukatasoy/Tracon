import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
import { WebhookPanel } from './webhook-panel';

describe('WebhookPanel creating a subscription', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  // A subscription sends data out of the installation, so a new one is saved switched off unless the person says
  // otherwise: the server's save request defaults to off, and the form no longer sends `true` on its own.
  it('opens switched off and saves what the checkbox says', async () => {
    const bodies: unknown[] = [];

    restoreFetch = installApiMock([
      fixture('GET', 'api/webhooks', []),
      {
        method: 'PUT',
        pattern: 'api/webhooks/:name',
        handler: (_params, _url, body) => {
          bodies.push(body);

          return {};
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await userEvent.click(await screen.findByRole('button', { name: 'Add webhook' }));

    const enabled = screen.getByTestId('webhook-enabled') as HTMLInputElement;

    expect(enabled.checked).toBe(false);

    await userEvent.type(screen.getByTestId('webhook-name'), 'orders');
    await userEvent.type(screen.getByTestId('webhook-url'), 'https://example.com/hook');
    // Save waits for the stored list: the new name is checked against it.
    await waitFor(() => expect(screen.getByTestId('webhook-save')).toHaveProperty('disabled', false));
    await userEvent.click(screen.getByTestId('webhook-save'));

    await waitFor(() => expect(bodies).toHaveLength(1));
    expect(bodies[0]).toMatchObject({ enabled: false });

    await userEvent.click(await screen.findByRole('button', { name: 'Add webhook' }));
    await userEvent.click(screen.getByTestId('webhook-enabled'));
    await userEvent.type(screen.getByTestId('webhook-name'), 'billing');
    await userEvent.type(screen.getByTestId('webhook-url'), 'https://example.com/billing');
    await waitFor(() => expect(screen.getByTestId('webhook-save')).toHaveProperty('disabled', false));
    await userEvent.click(screen.getByTestId('webhook-save'));

    await waitFor(() => expect(bodies).toHaveLength(2));
    expect(bodies[1]).toMatchObject({ enabled: true });
  });
});

/** A stored subscription the way the list returns it: plain header values masked. */
const stored = {
  id: '01a14729-a429-7415-9d8c-0415a1de8dd9',
  tenantId: 'default',
  name: 'order-service',
  url: 'https://example.com/hooks/tracon',
  events: ['run.failed'],
  secretConfigurationKey: 'Tracon:WebhookSecrets:order-service',
  headers: { 'X-Team': '***' },
  headerConfigurationKeys: { 'X-Api-Key': 'Tracon:WebhookSecrets:ApiKey' },
  enabled: false,
  consecutiveFailures: 5,
  createdAt: '2026-10-17T00:00:00Z',
  updatedAt: '2026-10-17T00:00:00Z',
};

describe('WebhookPanel changing a stored subscription', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  function open(extra: FixtureRoute[] = []): { bodies: unknown[] } {
    const bodies: unknown[] = [];

    restoreFetch = installApiMock([
      fixture('GET', 'api/webhooks', [stored]),
      ...extra,
      {
        method: 'PUT',
        pattern: 'api/webhooks/:name',
        handler: (_params, _url, body) => {
          bodies.push(body);

          return {};
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    return { bodies };
  }

  it('turns a paused subscription on from its row, with its own fields and no header map', async () => {
    const { bodies } = open();

    await userEvent.click(await screen.findByRole('button', { name: 'Enable' }));
    await waitFor(() => expect(bodies).toHaveLength(1));

    expect(bodies[0]).toStrictEqual({
      url: stored.url,
      events: stored.events,
      secretConfigurationKey: stored.secretConfigurationKey,
      enabled: true,
    });
  });

  it('shows the server sentence when the row switch is refused', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/webhooks', [stored]),
      fixture('PUT', 'api/webhooks/:name', { title: 'Webhook invalid', detail: 'Address not allowed.' }, 400),
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await userEvent.click(await screen.findByRole('button', { name: 'Enable' }));

    expect((await screen.findByRole('alert')).textContent).toContain('Address not allowed.');
  });

  it('names the headers that go along when the address moves to another host', async () => {
    const { bodies } = open();

    await userEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    expect(screen.queryByTestId('header-host-warning')).toBeNull();

    const url = screen.getByTestId('webhook-url');

    // The same host with another path says nothing.
    await userEvent.clear(url);
    await userEvent.type(url, 'https://example.com/other');
    expect(screen.queryByTestId('header-host-warning')).toBeNull();

    await userEvent.clear(url);
    await userEvent.type(url, 'https://hooks.example.net/tracon');

    expect(screen.getByTestId('header-host-warning').textContent).toContain('X-Team, X-Api-Key');

    await userEvent.click(screen.getByTestId('webhook-save'));
    await waitFor(() => expect(bodies).toHaveLength(1));
    expect(bodies[0]).not.toHaveProperty('headers');
    expect(bodies[0]).not.toHaveProperty('headerConfigurationKeys');
  });

  it('keeps Save off while a rewritten header has no value', async () => {
    const { bodies } = open();

    await userEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    await userEvent.click(screen.getByTestId('header-plain-rewrite'));

    expect(screen.getByTestId('webhook-save')).toHaveProperty('disabled', true);

    await userEvent.type(screen.getByRole('textbox', { name: 'Header value' }), 'orders');
    await userEvent.click(screen.getByTestId('webhook-save'));

    await waitFor(() => expect(bodies).toHaveLength(1));
    expect(bodies[0]).toMatchObject({ headers: { 'X-Team': 'orders' } });
  });

  it('refuses a new subscription under a name that is taken', async () => {
    const { bodies } = open();

    await userEvent.click(await screen.findByRole('button', { name: 'Add webhook' }));
    await screen.findByTestId('webhook-row');
    await userEvent.type(screen.getByTestId('webhook-name'), 'order-service');
    await userEvent.type(screen.getByTestId('webhook-url'), 'https://example.com/hook');

    expect(screen.getByRole('alert').textContent).toContain('already exists');
    expect(screen.getByTestId('webhook-save')).toHaveProperty('disabled', true);
    expect(bodies).toHaveLength(0);
  });

  it('does not let a new subscription be saved before the stored list has answered', async () => {
    let releaseList: () => void = () => undefined;
    const listHeld = new Promise<void>((resolve) => {
      releaseList = resolve;
    });

    restoreFetch = installApiMock([
      {
        method: 'GET',
        pattern: 'api/webhooks',
        handler: async () => {
          await listHeld;

          return [];
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await userEvent.click(screen.getByRole('button', { name: 'Add webhook' }));
    await userEvent.type(screen.getByTestId('webhook-name'), 'order-service');
    await userEvent.type(screen.getByTestId('webhook-url'), 'https://example.com/hook');

    expect(screen.getByTestId('webhook-save')).toHaveProperty('disabled', true);

    releaseList();
    await waitFor(() => expect(screen.getByTestId('webhook-save')).toHaveProperty('disabled', false));
  });

  // Saving the form of a deleted subscription would create it again WITHOUT its headers: the maps are not sent and
  // there is nothing stored to keep.
  it('closes the form of a subscription that is deleted', async () => {
    open([fixture('DELETE', 'api/webhooks/:name', null, 204)]);

    await userEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    expect(screen.getByTestId('webhook-save')).toBeDefined();

    await userEvent.click(screen.getByRole('button', { name: 'Delete' }));

    await waitFor(() => expect(screen.queryByTestId('webhook-save')).toBeNull());
  });
});
