import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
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

    renderScreen(<McpScreen meta={{ ...testMeta, roles: { canRead: true, canOperate: false, canAdminister: false } }} />);

    await screen.findByText('search');
    expect(screen.queryByRole('button', { name: 'Edit' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Disable' })).toBeNull();
  });
});
