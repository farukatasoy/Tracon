import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor, within } from '../test/render';
import { McpScreen } from './mcp';

/**
 * What the create form SENDS. `authorizationConfigurationKey` is
 * gone from the API: a credential header is a row of `headerConfigurationKeys`,
 * and a form with no row sends no map at all, because an absent map keeps the
 * stored one while `{}` erases it.
 */
describe('McpScreen create form', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  /** A stored server the way the list returns it: key names only, never a value. */
  const stored = (name: string, headerConfigurationKeys: Record<string, string>) => ({
    id: '01a14729-a429-7415-9d8c-0415a1de8dd8',
    tenantId: 'default',
    name,
    description: null,
    endpoint: 'https://mcp.example.com/mcp',
    transport: 'StreamableHttp',
    headers: {},
    headerConfigurationKeys,
    enabled: true,
    oauthEnabled: false,
    oauthClientId: null,
    oauthClientSecretConfigurationKey: null,
    oauthScopes: null,
    oauthAuthorizationMode: 'AuthorizationCode',
    requiresApproval: true,
    createdAt: '2026-10-17T00:00:00Z',
    updatedAt: '2026-10-17T00:00:00Z',
  });

  /** Adds one row to the headers read from configuration. */
  async function addKeyHeader(user: ReturnType<typeof userEvent.setup>, header: string, key: string): Promise<void> {
    await user.click(screen.getByTestId('header-key-add'));
    await user.type(screen.getAllByRole('textbox', { name: 'Header name' }).at(-1)!, header);
    await user.type(screen.getAllByRole('textbox', { name: 'Configuration key name' }).at(-1)!, key);
  }

  async function save(
    fill: (user: ReturnType<typeof userEvent.setup>) => Promise<void>,
    existing: unknown[] = [],
    extra: Parameters<typeof installApiMock>[0] = [],
  ): Promise<Record<string, unknown>> {
    let sent: Record<string, unknown> | undefined;

    restoreFetch = installApiMock([
      fixture('GET', 'api/mcp-servers', existing),
      fixture('GET', 'api/approvals/rules', []),
      ...(extra ?? []),
      {
        method: 'PUT',
        pattern: 'api/mcp-servers/:name',
        handler: (_params, _url, body) => {
          sent = body as Record<string, unknown>;
          return {};
        },
      },
    ]);

    const user = userEvent.setup();

    renderScreen(<McpScreen meta={testMeta} />);

    await user.click(await screen.findByRole('button', { name: 'Add server' }));
    await user.type(screen.getByLabelText(/^Name/), 'github');
    await user.type(screen.getByLabelText(/^Endpoint/), 'https://mcp.example.com/mcp');
    await fill(user);
    // Save is not available until the stored list has answered: the headers it keeps come from that list.
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toHaveProperty('disabled', false));
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(sent).toBeDefined());

    return sent!;
  }

  it('sends a key row as headerConfigurationKeys', async () => {
    const body = await save(async (user) => {
      await addKeyHeader(user, 'Authorization', 'Tracon:McpSecrets:GithubToken');
    });

    expect(body.headerConfigurationKeys).toStrictEqual({ Authorization: 'Tracon:McpSecrets:GithubToken' });
    expect(body).not.toHaveProperty('authorizationConfigurationKey');
    expect(body).not.toHaveProperty('headers');
  });

  it('sends no header map at all when there is no header row', async () => {
    const body = await save(async () => {});

    expect(body).not.toHaveProperty('headerConfigurationKeys');
    expect(body).not.toHaveProperty('headers');
    expect(body).not.toHaveProperty('authorizationConfigurationKey');
  });

  // 🚨 The server saves by name: a second server under a stored name used to replace the first one without a word.
  // Also 🚨 the stored list is where the name is checked, so Save waits for it.
  it('refuses a new server under a taken name, and waits for the list to know the names', async () => {
    let releaseList: () => void = () => undefined;
    const listHeld = new Promise<void>((resolve) => {
      releaseList = resolve;
    });
    const sent: unknown[] = [];

    restoreFetch = installApiMock([
      {
        method: 'GET',
        pattern: 'api/mcp-servers',
        handler: async () => {
          await listHeld;
          return [stored('github', { 'X-Api-Key': 'Tracon:McpSecrets:SearchKey' })];
        },
      },
      fixture('GET', 'api/approvals/rules', []),
      {
        method: 'PUT',
        pattern: 'api/mcp-servers/:name',
        handler: (_params, _url, body) => {
          sent.push(body);
          return {};
        },
      },
    ]);

    const user = userEvent.setup();

    renderScreen(<McpScreen meta={testMeta} />);

    await user.click(await screen.findByRole('button', { name: 'Add server' }));
    await user.type(screen.getByLabelText(/^Name/), 'github');
    await user.type(screen.getByLabelText(/^Endpoint/), 'https://mcp.example.com/mcp');

    // The list has not answered: the button is off, and Enter in a field does not submit around it.
    expect(screen.getByRole('button', { name: 'Save' })).toHaveProperty('disabled', true);
    await user.type(screen.getByLabelText(/^Endpoint/), '{Enter}');
    expect(sent).toHaveLength(0);

    releaseList();
    expect((await screen.findByRole('alert')).textContent).toContain('already exists');
    expect(screen.getByRole('button', { name: 'Save' })).toHaveProperty('disabled', true);
    await user.type(screen.getByLabelText(/^Endpoint/), '{Enter}');
    expect(sent).toHaveLength(0);
  });

  it('does not touch another server\'s headers', async () => {
    const body = await save(
      async (user) => {
        await addKeyHeader(user, 'Authorization', 'Tracon:McpSecrets:NewToken');
      },
      [stored('another', { 'X-Api-Key': 'Tracon:McpSecrets:SearchKey' })],
    );

    expect(body.headerConfigurationKeys).toStrictEqual({ Authorization: 'Tracon:McpSecrets:NewToken' });
  });

  it('does not send Authorization while OAuth is on', async () => {
    const body = await save(async (user) => {
      await addKeyHeader(user, 'Authorization', 'Tracon:McpSecrets:GithubToken');
      await user.click(screen.getByLabelText(/OAuth \(Authorization Code\)/));
      await user.type(screen.getByLabelText(/OAuth client ID/), 'tracon-client');
    });

    expect(body.oauthEnabled).toBe(true);
    expect(body).not.toHaveProperty('headerConfigurationKeys');
  });

  const documentAddress = 'https://tracon.example.test/tracon/api/mcp-servers/github/oauth/client-metadata';

  it('sends no client id or secret key for a client ID metadata document, and shows its address', async () => {
    const body = await save(
      async (user) => {
        await user.click(screen.getByLabelText(/OAuth \(Authorization Code\)/));
        await user.type(screen.getByLabelText(/OAuth client ID/), 'typed-before-the-switch');
        await user.type(screen.getByLabelText(/client secret configuration key/), 'Tracon:McpSecrets:Secret');
        await user.selectOptions(screen.getByLabelText(/Client registration/), 'ClientMetadataDocument');

        expect(screen.queryByLabelText(/OAuth client ID/)).toBeNull();
        expect(screen.queryByLabelText(/client secret configuration key/)).toBeNull();
        await waitFor(() =>
          expect(screen.getByLabelText(/Client metadata document/)).toHaveProperty('value', documentAddress),
        );
      },
      [],
      [fixture('GET', 'api/mcp-servers/:name/oauth/client-metadata', { client_id: documentAddress })],
    );

    expect(body.oauthClientRegistration).toBe('ClientMetadataDocument');
    expect(body.oauthClientId).toBeNull();
    expect(body.oauthClientSecretConfigurationKey).toBeNull();
  });

  it('says so when the application does not publish the document', async () => {
    await save(
      async (user) => {
        await user.click(screen.getByLabelText(/OAuth \(Authorization Code\)/));
        await user.selectOptions(screen.getByLabelText(/Client registration/), 'ClientMetadataDocument');

        await screen.findByText(/MapMcpOAuthClientMetadata/);
        expect(screen.getByLabelText(/Client metadata document/)).toHaveProperty('value', '');
      },
      [],
      [fixture('GET', 'api/mcp-servers/:name/oauth/client-metadata', { title: 'Not published' }, 404)],
    );
  });
});

/** What the screen does with a server that is already stored. */
describe('McpScreen changing a stored server', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  const server = {
    id: '01a14729-a429-7415-9d8c-0415a1de8dd8',
    tenantId: 'default',
    name: 'search',
    description: null,
    endpoint: 'https://mcp.example.com/mcp',
    transport: 'StreamableHttp',
    headers: { 'X-Team': '***' },
    headerConfigurationKeys: { Authorization: 'Tracon:McpSecrets:Token', 'X-Api-Key': 'Tracon:McpSecrets:SearchKey' },
    enabled: true,
    oauthEnabled: false,
    oauthClientId: null,
    oauthClientRegistration: 'PreRegistered',
    oauthClientSecretConfigurationKey: null,
    oauthScopes: null,
    oauthAuthorizationMode: 'AuthorizationCode',
    requiresApproval: true,
    createdAt: '2026-10-17T00:00:00Z',
    updatedAt: '2026-10-17T00:00:00Z',
  };

  function open(extra: FixtureRoute[] = []): { bodies: Record<string, unknown>[] } {
    const bodies: Record<string, unknown>[] = [];

    restoreFetch = installApiMock([
      fixture('GET', 'api/mcp-servers', [server]),
      fixture('GET', 'api/approvals/rules', []),
      ...extra,
      {
        method: 'PUT',
        pattern: 'api/mcp-servers/:name',
        handler: (_params, _url, body) => {
          bodies.push(body as Record<string, unknown>);
          return {};
        },
      },
    ]);

    renderScreen(<McpScreen meta={testMeta} />);

    return { bodies };
  }

  it('switches a server off from its row, with its own fields and no header map', async () => {
    const user = userEvent.setup();
    const { bodies } = open();

    await user.click(await screen.findByRole('button', { name: 'Disable' }));
    await waitFor(() => expect(bodies).toHaveLength(1));

    expect(bodies[0]).toStrictEqual({
      description: null,
      endpoint: server.endpoint,
      transport: 'StreamableHttp',
      enabled: false,
      requiresApproval: true,
      oauthEnabled: false,
      oauthClientId: null,
      oauthClientRegistration: 'PreRegistered',
      oauthClientSecretConfigurationKey: null,
      oauthScopes: null,
      oauthAuthorizationMode: 'AuthorizationCode',
      oauthIssuer: null,
    });
  });

  it('keeps the name and drops the stored Authorization key when OAuth is switched on', async () => {
    const user = userEvent.setup();
    const { bodies } = open();

    await user.click(await screen.findByRole('button', { name: 'Edit' }));
    expect(screen.getByLabelText(/^Name/)).toHaveProperty('readOnly', true);

    await user.click(screen.getByLabelText(/OAuth \(Authorization Code\)/));
    await user.type(screen.getByLabelText(/OAuth client ID/), 'tracon-client');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(bodies).toHaveLength(1));

    expect(bodies[0]!['headerConfigurationKeys']).toStrictEqual({ 'X-Api-Key': 'Tracon:McpSecrets:SearchKey' });
    expect(bodies[0]).not.toHaveProperty('headers');
  });

  it('names the headers that go along when the endpoint moves to another host', async () => {
    const user = userEvent.setup();

    open();

    await user.click(await screen.findByRole('button', { name: 'Edit' }));
    expect(screen.queryByTestId('header-host-warning')).toBeNull();

    const endpoint = screen.getByLabelText(/^Endpoint/);

    await user.clear(endpoint);
    await user.type(endpoint, 'https://mcp.example.net/mcp');

    expect(screen.getByTestId('header-host-warning').textContent).toContain('X-Team, Authorization, X-Api-Key');
  });

  it('shows the server sentence when an approval waiver is refused', async () => {
    const user = userEvent.setup();

    restoreFetch = installApiMock([
      fixture('GET', 'api/mcp-servers', [server]),
      fixture('GET', 'api/approvals/rules', []),
      fixture(
        'PUT',
        'api/mcp-servers/:name',
        { title: 'Insufficient scope', detail: "requires the 'SecurityAdmin' scope as well." },
        403,
      ),
    ]);

    renderScreen(<McpScreen meta={testMeta} />);

    await user.click(await screen.findByRole('button', { name: 'Edit' }));
    await user.click(screen.getByLabelText('Require approval'));
    await user.click(screen.getByRole('button', { name: 'Save' }));

    expect((await screen.findByRole('alert')).textContent).toContain("requires the 'SecurityAdmin' scope");
  });

  // Saving the form of a deleted server would create it again WITHOUT its headers: the maps are not sent and there
  // is nothing stored to keep.
  it('closes the form of a server that is deleted', async () => {
    const user = userEvent.setup();

    open([fixture('DELETE', 'api/mcp-servers/:name', null, 204)]);

    await user.click(await screen.findByRole('button', { name: 'Edit' }));
    expect(screen.getByLabelText(/^Endpoint/)).toBeDefined();

    await user.click(screen.getByRole('button', { name: /Removes the registration|Remove server/ }));

    await waitFor(() => expect(screen.queryByLabelText(/^Endpoint/)).toBeNull());
  });

  it('offers no edit or switch to a reader', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/mcp-servers', [server])]);

    renderScreen(<McpScreen meta={{ ...testMeta, roles: { canRead: true, canOperate: false, canAdminister: false, canAdministerPlatform: false } }} />);

    await screen.findByText('search');
    expect(screen.queryByRole('button', { name: 'Edit' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Disable' })).toBeNull();
  });
});

describe('McpScreen with a form open while the list moves on', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  const stored = {
    id: '01a14729-a429-7415-9d8c-0415a1de8dd8',
    tenantId: 'default',
    name: 'search',
    description: 'before',
    endpoint: 'https://mcp.example.com/mcp',
    transport: 'StreamableHttp',
    headers: { 'X-Team': '***' },
    headerConfigurationKeys: { 'X-Api-Key': 'Tracon:McpSecrets:SearchKey' },
    enabled: true,
    oauthEnabled: false,
    oauthClientId: null,
    oauthClientRegistration: 'PreRegistered',
    oauthClientSecretConfigurationKey: null,
    oauthScopes: null,
    oauthAuthorizationMode: 'AuthorizationCode',
    requiresApproval: true,
    createdAt: '2026-10-17T00:00:00Z',
    updatedAt: '2026-10-17T00:00:00Z',
  };

  const other = { ...stored, id: '01a14729-a429-7415-9d8c-0415a1de8dd9', name: 'billing', description: 'other' };

  /** A request the test answers when it chooses to. */
  function held(): { wait: Promise<void>; release: () => void } {
    let release: () => void = () => undefined;
    const wait = new Promise<void>((resolve) => {
      release = resolve;
    });

    return { wait, release };
  }

  function row(name: string): ReturnType<typeof within> {
    return within(screen.getByText(name, { exact: true }).closest('tr')!);
  }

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
    const user = userEvent.setup();
    let changed = false;
    const saved: unknown[] = [];

    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/mcp-servers', handler: () => [changed ? after : before, other] },
      fixture('GET', 'api/approvals/rules', []),
      {
        method: 'PUT',
        pattern: 'api/mcp-servers/:name',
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

    renderScreen(<McpScreen meta={testMeta} />);

    await screen.findByText(before.name, { exact: true });
    await user.click(row(before.name).getByRole('button', { name: 'Edit' }));
    await user.click(row(other.name).getByRole('button', { name: 'Disable' }));
    await screen.findByText(after.description);

    const again = row(before.name).getByRole('button', { name: 'Edit' });

    await waitFor(() => expect(again).toHaveProperty('disabled', false));
    await user.click(again);

    return saved;
  }

  // 🚨 The draft is seeded once. When the stored maps it was compared with moved under it, a map nobody had touched
  // read as emptied and the save sent `{}` for both: the headers were deleted.
  it('keeps headers added elsewhere when Edit is pressed again and nothing is touched', async () => {
    const saved = await reopenAfter(
      { ...stored, headers: {}, headerConfigurationKeys: {} },
      { ...stored, description: 'changed elsewhere' },
    );

    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(saved).toHaveLength(1));

    expect(saved[0]).not.toHaveProperty('headers');
    expect(saved[0]).not.toHaveProperty('headerConfigurationKeys');
  });

  it('does not report a host move nobody typed', async () => {
    await reopenAfter(stored, {
      ...stored,
      endpoint: 'https://mcp.example.net/mcp',
      description: 'changed elsewhere',
    });

    expect(screen.queryByTestId('header-host-warning')).toBeNull();
  });

  // Saving the form would undo a switch made from the row it was opened on.
  it('keeps the row switch off for the server whose form is open, and only for it', async () => {
    const user = userEvent.setup();
    const saved: unknown[] = [];

    restoreFetch = installApiMock([
      fixture('GET', 'api/mcp-servers', [stored, other]),
      fixture('GET', 'api/approvals/rules', []),
      {
        method: 'PUT',
        pattern: 'api/mcp-servers/:name',
        handler: (_params, _url, body) => {
          saved.push(body);

          return {};
        },
      },
    ]);

    renderScreen(<McpScreen meta={testMeta} />);

    await screen.findByText(stored.name, { exact: true });
    await user.click(row(stored.name).getByRole('button', { name: 'Edit' }));

    expect(row(stored.name).getByRole('button', { name: 'Disable' })).toHaveProperty('disabled', true);
    expect(row(other.name).getByRole('button', { name: 'Disable' })).toHaveProperty('disabled', false);
    await user.click(row(stored.name).getByRole('button', { name: 'Disable' }));
    expect(saved).toHaveLength(0);
  });

  // A save that finishes closes the form. A form opened meanwhile would be the one that is closed.
  it('opens no other form while a save is on its way', async () => {
    const user = userEvent.setup();
    const answer = held();

    restoreFetch = installApiMock([
      fixture('GET', 'api/mcp-servers', [stored, other]),
      fixture('GET', 'api/approvals/rules', []),
      {
        method: 'PUT',
        pattern: 'api/mcp-servers/:name',
        handler: async () => {
          await answer.wait;

          return {};
        },
      },
    ]);

    renderScreen(<McpScreen meta={testMeta} />);

    await screen.findByText(stored.name, { exact: true });
    await user.click(row(stored.name).getByRole('button', { name: 'Edit' }));
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() =>
      expect(row(other.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', true),
    );
    expect(screen.getByRole('button', { name: 'Add server' })).toHaveProperty('disabled', true);

    answer.release();

    await waitFor(() => expect(screen.queryByLabelText(/^Endpoint/)).toBeNull());
    await waitFor(() =>
      expect(row(other.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', false),
    );
  });

  // A form and a row switch both take their values from the list, which shows the old ones until it is read again.
  it('keeps Edit and the switch off until a switched row is read back', async () => {
    const user = userEvent.setup();
    const list = held();
    let reads = 0;
    let enabled = true;

    restoreFetch = installApiMock([
      {
        method: 'GET',
        pattern: 'api/mcp-servers',
        handler: async () => {
          reads += 1;

          if (reads > 1) {
            await list.wait;
          }

          return [{ ...stored, enabled }];
        },
      },
      fixture('GET', 'api/approvals/rules', []),
      {
        method: 'PUT',
        pattern: 'api/mcp-servers/:name',
        handler: () => {
          enabled = false;

          return {};
        },
      },
    ]);

    renderScreen(<McpScreen meta={testMeta} />);

    await screen.findByText(stored.name, { exact: true });
    await user.click(row(stored.name).getByRole('button', { name: 'Disable' }));
    await waitFor(() => expect(reads).toBe(2));

    expect(row(stored.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', true);

    list.release();

    const edit = row(stored.name).getByRole('button', { name: 'Edit' });

    await waitFor(() => expect(edit).toHaveProperty('disabled', false));
    await user.click(edit);

    expect(screen.getByLabelText('Enabled')).toHaveProperty('checked', false);
  });

  // A form opened on a row that is being deleted would create the record again, without its headers.
  it('opens no form while a delete is on its way', async () => {
    const user = userEvent.setup();
    const answer = held();

    restoreFetch = installApiMock([
      fixture('GET', 'api/mcp-servers', [stored]),
      fixture('GET', 'api/approvals/rules', []),
      {
        method: 'DELETE',
        pattern: 'api/mcp-servers/:name',
        status: 204,
        handler: async () => {
          await answer.wait;

          return null;
        },
      },
    ]);

    renderScreen(<McpScreen meta={testMeta} />);

    await screen.findByText(stored.name, { exact: true });
    await user.click(screen.getByRole('button', { name: /Removes the registration/ }));

    await waitFor(() =>
      expect(row(stored.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', true),
    );

    answer.release();
    await waitFor(() =>
      expect(row(stored.name).getByRole('button', { name: 'Edit' })).toHaveProperty('disabled', false),
    );
  });
});
