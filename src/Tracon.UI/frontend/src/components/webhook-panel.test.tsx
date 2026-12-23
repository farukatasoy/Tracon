import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fixture, installApiMock, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor, within } from '../test/render';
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

    const addAgain = await screen.findByRole('button', { name: 'Add webhook' });

    await waitFor(() => expect(addAgain).toHaveProperty('disabled', false));
    await userEvent.click(addAgain);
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

/** A request the test answers when it chooses to. */
function held(): { wait: Promise<void>; release: () => void } {
  let release: () => void = () => undefined;
  const wait = new Promise<void>((resolve) => {
    release = resolve;
  });

  return { wait, release };
}

/** A second stored subscription, whose row is not the one under test. */
const other = { ...stored, id: '01a14729-a429-7415-9d8c-0415a1de8dda', name: 'billing', consecutiveFailures: 0 };

function row(name: string): ReturnType<typeof within> {
  return within(screen.getByText(name, { exact: true }).closest<HTMLElement>('[data-testid="webhook-row"]')!);
}

async function clickWhenEnabled(button: HTMLElement): Promise<void> {
  await waitFor(() => expect(button).toHaveProperty('disabled', false));
  await userEvent.click(button);
}

describe('WebhookPanel with a form open while the list moves on', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  /** The stored record with header maps of any content, the empty one included. */
  type Stored = Omit<typeof stored, 'headers' | 'headerConfigurationKeys'> & {
    headers: Record<string, string>;
    headerConfigurationKeys: Record<string, string>;
  };

  /**
   * Opens the form of `before`, lets another session turn the stored record into `after`, refetches the list by
   * switching another row and presses Edit again on the open form.
   */
  async function reopenAfter(before: Stored, after: Stored): Promise<unknown[]> {
    let changed = false;
    const saved: unknown[] = [];

    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/webhooks', handler: () => [changed ? after : before, other] },
      {
        method: 'PUT',
        pattern: 'api/webhooks/:name',
        handler: (params, _url, body) => {
          if (params['name'] === other.name) {
            changed = true;
          } else {
            saved.push(body);
          }

          return {};
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await screen.findByText(before.name, { exact: true });
    await userEvent.click(row(before.name).getByRole('button', { name: 'Edit' }));
    await userEvent.click(row(other.name).getByTestId('webhook-switch'));
    await screen.findByText(`${after.consecutiveFailures} failing`);
    await clickWhenEnabled(row(before.name).getByRole('button', { name: 'Edit' }));

    return saved;
  }

  // 🚨 The draft is seeded once. When the stored maps it was compared with moved under it, a map nobody had touched
  // read as emptied and the save sent `{}` for both: the headers were deleted.
  it('keeps headers added elsewhere when Edit is pressed again and nothing is touched', async () => {
    const saved = await reopenAfter(
      { ...stored, headers: {}, headerConfigurationKeys: {}, consecutiveFailures: 0 },
      { ...stored, consecutiveFailures: 3 },
    );

    await userEvent.click(screen.getByTestId('webhook-save'));
    await waitFor(() => expect(saved).toHaveLength(1));

    expect(saved[0]).not.toHaveProperty('headers');
    expect(saved[0]).not.toHaveProperty('headerConfigurationKeys');
  });

  it('does not report a host move nobody typed', async () => {
    await reopenAfter(
      { ...stored, consecutiveFailures: 0 },
      { ...stored, url: 'https://hooks.example.net/tracon', consecutiveFailures: 3 },
    );

    expect(screen.queryByTestId('header-host-warning')).toBeNull();
  });

  // Saving the form would undo a switch made from the row it was opened on.
  it('keeps the row switch off for the subscription whose form is open, and only for it', async () => {
    const saved: unknown[] = [];

    restoreFetch = installApiMock([
      fixture('GET', 'api/webhooks', [stored, other]),
      {
        method: 'PUT',
        pattern: 'api/webhooks/:name',
        handler: (_params, _url, body) => {
          saved.push(body);

          return {};
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await screen.findByText(stored.name, { exact: true });
    await userEvent.click(row(stored.name).getByRole('button', { name: 'Edit' }));

    expect(row(stored.name).getByTestId('webhook-switch')).toHaveProperty('disabled', true);
    expect(row(other.name).getByTestId('webhook-switch')).toHaveProperty('disabled', false);
    await userEvent.click(row(stored.name).getByTestId('webhook-switch'));
    expect(saved).toHaveLength(0);
  });

  // A save that finishes closes the form. A form opened meanwhile would be the one that is closed.
  it('opens no other form while a save is on its way', async () => {
    const answer = held();

    restoreFetch = installApiMock([
      fixture('GET', 'api/webhooks', [stored, other]),
      {
        method: 'PUT',
        pattern: 'api/webhooks/:name',
        handler: async () => {
          await answer.wait;

          return {};
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await screen.findByText(stored.name, { exact: true });
    await userEvent.click(row(stored.name).getByRole('button', { name: 'Edit' }));
    await userEvent.click(screen.getByTestId('webhook-save'));

    await waitFor(() =>
      expect(row(other.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', true),
    );
    expect(screen.getByRole('button', { name: 'Close' })).toHaveProperty('disabled', true);

    answer.release();

    await waitFor(() => expect(screen.queryByTestId('webhook-save')).toBeNull());
    await waitFor(() =>
      expect(row(other.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', false),
    );
  });

  // A form and a row switch both take their values from the list, which shows the old ones until it is read again.
  it('keeps Edit and the switch off until a switched row is read back', async () => {
    const list = held();
    let reads = 0;
    let enabled = true;

    restoreFetch = installApiMock([
      {
        method: 'GET',
        pattern: 'api/webhooks',
        handler: async () => {
          reads += 1;

          if (reads > 1) {
            await list.wait;
          }

          return [{ ...stored, enabled }];
        },
      },
      {
        method: 'PUT',
        pattern: 'api/webhooks/:name',
        handler: () => {
          enabled = false;

          return {};
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await screen.findByText(stored.name, { exact: true });
    await userEvent.click(row(stored.name).getByTestId('webhook-switch'));
    await waitFor(() => expect(reads).toBe(2));

    expect(row(stored.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', true);
    expect(row(stored.name).getByTestId('webhook-switch')).toHaveProperty('disabled', true);

    list.release();
    await clickWhenEnabled(row(stored.name).getByRole('button', { name: 'Edit' }));

    expect(screen.getByTestId('webhook-enabled')).toHaveProperty('checked', false);
  });

  // A form opened on a row that is being deleted would create the record again, without its headers.
  it('opens no form while a delete is on its way', async () => {
    const answer = held();

    restoreFetch = installApiMock([
      fixture('GET', 'api/webhooks', [stored]),
      {
        method: 'DELETE',
        pattern: 'api/webhooks/:name',
        status: 204,
        handler: async () => {
          await answer.wait;

          return null;
        },
      },
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }));

    await waitFor(() =>
      expect(row(stored.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', true),
    );

    answer.release();
    await waitFor(() =>
      expect(row(stored.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', false),
    );
  });
});

/** A delivery the way the history returns it. */
function delivery(id: string, status: string, error: string | null = null) {
  return {
    id,
    subscriptionId: stored.id,
    tenantId: 'default',
    eventType: 'run.failed',
    payload: '{}',
    status,
    attempt: 5,
    responseCode: status === 'Delivered' ? 204 : 500,
    error,
    createdAt: '2026-10-17T00:00:00Z',
    deliveredAt: null,
  };
}

describe('WebhookPanel delivery history', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  async function openDeliveries(routes: FixtureRoute[]): Promise<void> {
    restoreFetch = installApiMock([fixture('GET', 'api/webhooks', [stored]), ...routes]);

    renderScreen(<WebhookPanel canAdminister />);

    await userEvent.click(await screen.findByRole('button', { name: 'Deliveries' }));
  }

  it('shows the error of a delivery and offers to send again only one that ended without success', async () => {
    await openDeliveries([
      fixture('GET', 'api/webhooks/:name/deliveries', [
        delivery('failed', 'Failed', 'HTTP 500'),
        delivery('dropped', 'Dropped', 'The subscription was not found or is disabled.'),
        delivery('pending', 'Pending', 'HTTP 503'),
        delivery('delivered', 'Delivered'),
      ]),
    ]);

    expect(await screen.findByText('HTTP 500')).toBeDefined();
    expect(screen.getByText('The subscription was not found or is disabled.')).toBeDefined();
    expect(screen.getByText('HTTP 503')).toBeDefined();
    expect(screen.getAllByRole('button', { name: 'Redeliver' })).toHaveLength(2);
  });

  it('sends a delivery again and reads the history back', async () => {
    const sent: string[] = [];
    let status = 'Failed';

    await openDeliveries([
      { method: 'GET', pattern: 'api/webhooks/:name/deliveries', handler: () => [delivery('d1', status, 'HTTP 500')] },
      {
        method: 'POST',
        pattern: 'api/webhooks/:name/deliveries/:id/redeliver',
        status: 202,
        handler: (params) => {
          sent.push(`${params['name']}/${params['id']}`);
          status = 'Pending';

          return delivery('d1', status, 'HTTP 500');
        },
      },
    ]);

    await userEvent.click(await screen.findByRole('button', { name: 'Redeliver' }));

    await screen.findByText('pending', { selector: 'span' });
    expect(sent).toEqual(['order-service/d1']);
    expect(screen.queryByRole('button', { name: 'Redeliver' })).toBeNull();
  });

  it('shows the server sentence when a delivery cannot be sent again', async () => {
    await openDeliveries([
      fixture('GET', 'api/webhooks/:name/deliveries', [delivery('d1', 'Dropped')]),
      fixture(
        'POST',
        'api/webhooks/:name/deliveries/:id/redeliver',
        { title: 'Subscription invalid', detail: "Subscription 'order-service' is disabled; enable it first." },
        400,
      ),
    ]);

    await userEvent.click(await screen.findByRole('button', { name: 'Redeliver' }));

    expect((await screen.findByRole('alert')).textContent).toContain('enable it first');
  });

  it('asks the server for one status and says when that status has no delivery', async () => {
    const asked: (string | null)[] = [];

    await openDeliveries([
      {
        method: 'GET',
        pattern: 'api/webhooks/:name/deliveries',
        handler: (_params, url) => {
          const status = url.searchParams.get('status');
          asked.push(status);

          return status === 'Failed' ? [] : [delivery('d1', 'Delivered')];
        },
      },
    ]);

    // The filter's options hold the same words, so the badge is looked up as a span.
    await screen.findByText('delivered', { selector: 'span' });
    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Filter by status' }), 'Failed');

    expect(await screen.findByText('No delivery with this status.')).toBeDefined();
    expect(asked).toEqual([null, 'Failed']);
    // The filter stays on an empty result, so it can be changed back.
    await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Filter by status' }), '');
    expect(await screen.findByText('delivered', { selector: 'span' })).toBeDefined();
  });
});

describe('WebhookPanel linked from another screen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('opens the delivery history of the subscription the address names and brings it into view', async () => {
    window.history.replaceState(null, '', '/settings?webhook=order-service');
    const scroll = vi.spyOn(Element.prototype, 'scrollIntoView').mockImplementation(() => {});
    restoreFetch = installApiMock([
      fixture('GET', 'api/webhooks', [stored, { ...stored, id: 'other', name: 'other-service' }]),
      fixture('GET', 'api/webhooks/:name/deliveries', [delivery('failed', 'Failed', 'HTTP 500')]),
    ]);

    renderScreen(<WebhookPanel canAdminister />);

    expect(await screen.findByText('HTTP 500')).toBeTruthy();
    expect(screen.getAllByRole('button', { name: 'Redeliver' })).toHaveLength(1);
    const rows = screen.getAllByTestId('webhook-row');
    expect(within(rows[0] as HTMLElement).getByText('HTTP 500')).toBeTruthy();
    expect(within(rows[1] as HTMLElement).queryByText('HTTP 500')).toBeNull();
    expect(scroll.mock.contexts).toEqual([rows[0]]);
    scroll.mockRestore();
  });
});
