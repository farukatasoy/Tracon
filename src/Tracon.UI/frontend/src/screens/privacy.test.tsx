import userEvent from '@testing-library/user-event';
import { QueryClient } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
import { switchTenant } from '../lib/tenant';
import { DEFAULT_PROTOCOL, setProtocol } from '../lib/protocol';
import { PrivacyScreen } from './privacy';

const RUN_ID = '01a3b7c2-0000-7000-8000-000000000001';

interface ErasureCall {
  id: string;
  path: string;
  dryRun: string | null;
  force: string | null;
  /** The target tenant header the request carried, or `null` when it carried none. */
  target: string | null;
}

/**
 * The erasure endpoint: a preview answers `rows`, a real erasure `erased`, and a run in progress refuses the erasure
 * without `force`.
 */
function erasureRoute(calls: ErasureCall[], options: { activeRuns?: string[]; unresolved?: number } = {}): FixtureRoute {
  return {
    method: 'DELETE',
    pattern: 'api/data-subjects/:id',
    handler: (params, url, _body, headers) => {
      const call = {
        id: params['id'] ?? '',
        path: url.pathname,
        dryRun: url.searchParams.get('dryRun'),
        force: url.searchParams.get('force'),
        target: headers?.get('X-Tracon-Target-Tenant') ?? null,
      };
      calls.push(call);
      const active = options.activeRuns ?? [];

      if (call.dryRun !== 'false') {
        return {
          dryRun: true,
          rowsByTarget: { sessions: 2, runs: 3, conversations: 0 },
          activeRunIds: active,
          unresolvedConversations: options.unresolved ?? 0,
        };
      }

      if (active.length > 0 && call.force !== 'true') {
        return new Response(
          JSON.stringify({ title: 'Data subject has runs in progress', detail: `${active.length} run(s): ${active.join(', ')}` }),
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
        );
      }

      return {
        dryRun: false,
        rowsByTarget: { sessions: 2, runs: 3, conversations: 0 },
        activeRunIds: active,
        unresolvedConversations: 0,
      };
    },
  };
}

function problem(status: number, title: string, detail: string): Response {
  return new Response(JSON.stringify({ title, detail }), {
    status,
    headers: { 'Content-Type': 'application/problem+json' },
  });
}

function subjectInput(): HTMLElement {
  return screen.getByTestId('privacy-subject');
}

function button(testId: string): HTMLButtonElement {
  return screen.getByTestId(testId) as HTMLButtonElement;
}

function realErasures(calls: ErasureCall[]): ErasureCall[] {
  return calls.filter((call) => call.dryRun === 'false');
}

describe('PrivacyScreen', () => {
  let restoreFetch: () => void = () => {};
  const createObjectUrl = vi.fn<(blob: Blob) => string>(() => 'blob:privacy');
  const downloads: string[] = [];
  let click: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    window.sessionStorage.clear();
    downloads.length = 0;
    createObjectUrl.mockClear();
    URL.createObjectURL = createObjectUrl;
    URL.revokeObjectURL = vi.fn();
    click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      downloads.push(this.download);
    });
  });

  afterEach(async () => {
    restoreFetch();
    click.mockRestore();
    await switchTenant(new QueryClient(), null);
  });

  it('does not send anything without an id, and refuses a dot segment the browser would resolve away', async () => {
    const calls: ErasureCall[] = [];
    const user = userEvent.setup();
    restoreFetch = installApiMock([erasureRoute(calls)]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    expect(button('privacy-preview').disabled).toBe(true);
    expect(button('privacy-export').disabled).toBe(true);
    expect(button('privacy-delete').disabled).toBe(true);

    await user.type(subjectInput(), '   ');
    expect(button('privacy-preview').disabled).toBe(true);

    await user.clear(subjectInput());
    await user.type(subjectInput(), '..');
    expect(button('privacy-preview').disabled).toBe(true);
    expect(button('privacy-export').disabled).toBe(true);
    expect(screen.getByTestId('privacy-subject-invalid')).toBeTruthy();
    expect(calls).toEqual([]);
  });

  it('opens Delete only after a preview of the typed id, and closes it when the id changes', async () => {
    const calls: ErasureCall[] = [];
    const user = userEvent.setup();
    restoreFetch = installApiMock([erasureRoute(calls)]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    expect(button('privacy-delete').disabled).toBe(true);

    await user.click(button('privacy-preview'));
    const preview = await screen.findByTestId('privacy-preview-result');
    expect(preview.textContent).toContain('sessions');
    expect(preview.textContent).toContain('2');
    expect(button('privacy-delete').disabled).toBe(false);

    await user.type(subjectInput(), '3');
    expect(screen.queryByTestId('privacy-preview-result')).toBeNull();
    expect(button('privacy-delete').disabled).toBe(true);
    expect(realErasures(calls)).toEqual([]);
  });

  it('sends an id with a slash as one encoded path segment', async () => {
    const calls: ErasureCall[] = [];
    const user = userEvent.setup();
    restoreFetch = installApiMock([erasureRoute(calls)]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'team/42');
    await user.click(button('privacy-preview'));
    await screen.findByTestId('privacy-preview-result');

    expect(screen.queryByTestId('privacy-subject-invalid')).toBeNull();
    expect(calls[0]?.path).toContain('/api/data-subjects/team%2F42');
  });

  it('asks for the id before erasing, and sends one erasure for a double click', async () => {
    const calls: ErasureCall[] = [];
    const user = userEvent.setup();
    restoreFetch = installApiMock([erasureRoute(calls)]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    await user.click(button('privacy-preview'));
    await screen.findByTestId('privacy-preview-result');
    await user.click(button('privacy-delete'));

    expect(button('confirm-accept').disabled).toBe(true);
    await user.type(screen.getByTestId('privacy-confirm-id'), 'user-4');
    expect(button('confirm-accept').disabled).toBe(true);
    await user.type(screen.getByTestId('privacy-confirm-id'), '2');
    expect(button('confirm-accept').disabled).toBe(false);

    await user.dblClick(button('confirm-accept'));

    const result = await screen.findByTestId('privacy-result');
    expect(realErasures(calls)).toEqual([
      { id: 'user-42', path: expect.any(String), dryRun: 'false', force: null, target: null },
    ]);
    expect(result.textContent).toContain('user-42');
    expect(result.textContent).toContain('sessions');
    // The same preview must not open a second erasure.
    expect(button('privacy-delete').disabled).toBe(true);

    await user.click(screen.getByTestId('privacy-result-download'));
    expect(downloads).toEqual(['data-subject-erasure-user-42.json']);
    const saved = JSON.parse(await (createObjectUrl.mock.calls[0]?.[0] as Blob).text());
    expect(saved).toMatchObject({ subjectId: 'user-42', dryRun: false, rowsByTarget: { sessions: 2, runs: 3 } });
  });

  it('shows the 409 of a run in progress and asks for force separately', async () => {
    const calls: ErasureCall[] = [];
    const user = userEvent.setup();
    restoreFetch = installApiMock([erasureRoute(calls, { activeRuns: [RUN_ID] })]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    await user.click(button('privacy-preview'));
    const preview = await screen.findByTestId('privacy-preview-result');
    expect(preview.querySelector(`a[href$="runs/${RUN_ID}"]`)).not.toBeNull();

    await user.click(button('privacy-delete'));
    expect(screen.queryByTestId('privacy-force')).toBeNull();
    await user.type(screen.getByTestId('privacy-confirm-id'), 'user-42');
    await user.click(button('confirm-accept'));

    const force = await screen.findByTestId('privacy-force');
    expect(screen.getByRole('dialog').textContent).toContain('1 run(s)');
    expect(realErasures(calls)).toHaveLength(1);
    expect(screen.queryByTestId('privacy-result')).toBeNull();

    await user.click(force);
    await user.click(button('confirm-accept'));

    const result = await screen.findByTestId('privacy-result');
    expect(realErasures(calls).map((call) => call.force)).toEqual([null, 'true']);

    // The answer says to keep it: a run is followed in a new tab, which keeps the session (the opener is what
    // carries the token and the visited tenant over).
    const link = result.querySelector(`a[href$="runs/${RUN_ID}"]`);
    expect(link?.getAttribute('target')).toBe('_blank');
    expect(link?.getAttribute('rel')).toBe('opener');
  });

  it('warns that a conversation may stay when the preview could not read one', async () => {
    const calls: ErasureCall[] = [];
    const user = userEvent.setup();
    restoreFetch = installApiMock([erasureRoute(calls, { unresolved: 2 })]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    await user.click(button('privacy-preview'));

    expect((await screen.findByTestId('privacy-unresolved')).textContent).toContain('2');
  });

  it('says that nothing can be erased when the server counts no target at all', async () => {
    const user = userEvent.setup();
    restoreFetch = installApiMock([
      {
        method: 'DELETE',
        pattern: 'api/data-subjects/:id',
        handler: () => ({ dryRun: true, rowsByTarget: {}, activeRunIds: [], unresolvedConversations: 0 }),
      },
    ]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    await user.click(button('privacy-preview'));

    expect(await screen.findByTestId('privacy-no-storage')).toBeTruthy();
  });

  it('links to the resolver registration when the server has no resolver', async () => {
    const user = userEvent.setup();
    restoreFetch = installApiMock([
      {
        method: 'DELETE',
        pattern: 'api/data-subjects/:id',
        handler: () => problem(409, 'No data subject resolver registered', 'no data subject resolver is configured'),
      },
    ]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    await user.click(button('privacy-preview'));

    const link = await screen.findByTestId('privacy-resolver-help');
    expect(link.getAttribute('href')).toBe('https://tracon.dev/concepts/governance/#data-subject-rights');
    expect(screen.getByRole('alert').textContent).toContain('no data subject resolver is configured');
    expect(button('privacy-delete').disabled).toBe(true);
  });

  it('shows the server’s words when an agent cannot be compiled, without the resolver link', async () => {
    const user = userEvent.setup();
    restoreFetch = installApiMock([
      {
        method: 'GET',
        pattern: 'api/data-subjects/:id/export',
        handler: () => problem(400, 'Agent compilation failed', 'the tenant key has no value'),
      },
    ]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    await user.click(button('privacy-export'));

    expect((await screen.findByRole('alert')).textContent).toContain('the tenant key has no value');
    expect(screen.queryByTestId('privacy-resolver-help')).toBeNull();
    expect(downloads).toEqual([]);
  });

  it('downloads the export and reads the unresolved count from the header the server names', async () => {
    const user = userEvent.setup();
    restoreFetch = installApiMock([
      {
        method: 'GET',
        pattern: 'api/data-subjects/:id/export',
        handler: () =>
          new Response('{"sessions":[]}', {
            status: 200,
            headers: { 'Content-Type': 'application/json', 'X-Acme-Unresolved-Conversations': '3' },
          }),
      },
    ]);
    setProtocol({ ...DEFAULT_PROTOCOL, unresolvedConversationsHeader: 'X-Acme-Unresolved-Conversations' });

    try {
      renderScreen(<PrivacyScreen meta={testMeta} />);
      await user.type(subjectInput(), 'user/42');
      await user.click(button('privacy-export'));

      expect((await screen.findByTestId('privacy-export-result')).textContent).toContain('3');
    } finally {
      setProtocol(null);
    }

    expect(downloads).toEqual(['data-subject-export-user_42.json']);
    expect(await (createObjectUrl.mock.calls[0]?.[0] as Blob).text()).toBe('{"sessions":[]}');
  });

  it('names the visited tenant in the confirmation and acts on it in the export, the preview and the erasure', async () => {
    const calls: ErasureCall[] = [];
    const exported: (string | null)[] = [];
    const user = userEvent.setup();
    await switchTenant(new QueryClient(), 'acme');
    restoreFetch = installApiMock([
      erasureRoute(calls),
      {
        method: 'GET',
        pattern: 'api/data-subjects/:id/export',
        handler: (_params, _url, _body, headers) => {
          exported.push(headers?.get('X-Tracon-Target-Tenant') ?? null);

          return {};
        },
      },
      {
        method: 'GET',
        pattern: 'api/tenants/current',
        handler: () => ({ tenantId: 'acme', ownTenantId: 'host', canSwitchTenant: true, crossTenantAccess: 'ReadWrite' }),
      },
    ]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');
    await user.click(button('privacy-export'));
    await screen.findByTestId('privacy-export-result');
    await waitFor(() => expect(button('privacy-preview').disabled).toBe(false));
    await user.click(button('privacy-preview'));
    await screen.findByTestId('privacy-preview-result');
    await user.click(button('privacy-delete'));

    expect(screen.getByRole('dialog').textContent).toContain('acme');

    await user.type(screen.getByTestId('privacy-confirm-id'), 'user-42');
    await user.click(button('confirm-accept'));
    await screen.findByTestId('privacy-result');

    expect(exported).toEqual(['acme']);
    expect(calls.map((call) => [call.dryRun, call.target])).toEqual([
      ['true', 'acme'],
      ['false', 'acme'],
    ]);
  });

  it('previews and deletes nothing while another tenant is shown read-only', async () => {
    const calls: ErasureCall[] = [];
    const user = userEvent.setup();
    await switchTenant(new QueryClient(), 'acme');
    restoreFetch = installApiMock([
      erasureRoute(calls),
      {
        method: 'GET',
        pattern: 'api/tenants/current',
        handler: () => ({ tenantId: 'acme', ownTenantId: 'host', canSwitchTenant: true, crossTenantAccess: 'ReadOnly' }),
      },
    ]);
    renderScreen(<PrivacyScreen meta={testMeta} />);

    await user.type(subjectInput(), 'user-42');

    expect(await screen.findByTestId('privacy-read-only')).toBeTruthy();
    expect(button('privacy-preview').disabled).toBe(true);
    expect(button('privacy-delete').disabled).toBe(true);
    expect(button('privacy-export').disabled).toBe(false);
    expect(calls).toEqual([]);
  });

  it('refuses a caller without the administrator role and sends nothing', () => {
    restoreFetch = installApiMock([]);
    renderScreen(<PrivacyScreen meta={{ ...testMeta, roles: { ...testMeta.roles, canAdminister: false } }} />);

    expect(screen.getByTestId('unauthorized')).toBeTruthy();
    expect(screen.queryByTestId('privacy-subject')).toBeNull();
  });
});
