import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fixture, installApiMock, type FixtureRoute } from '../test/api-fixtures';
import { act, createTestQueryClient, renderScreen, screen, waitFor, within } from '../test/render';
import { SessionDetailScreen } from './session-detail';
import { setToken } from '../lib/auth';

const sessionId = 'session-1';

function session(messages: unknown[], pendingRequestIds?: string[]) {
  return {
    id: sessionId,
    agentName: 'looper',
    tenantId: 'default',
    createdAt: '2026-11-13T10:00:00Z',
    updatedAt: '2026-11-13T10:01:00Z',
    messages,
    pendingRequestIds,
    state: {},
  };
}

const approvalRequest = {
  $type: 'toolApprovalRequest',
  requestId: 'req-1',
  toolCall: { $type: 'functionCall', callId: 'c1', name: 'cancel_order', arguments: { orderId: 'ORD-7' } },
};

describe('SessionDetailScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('keeps the feedback a loop gave the model in a message of its own, apart from the answers around it', async () => {
    // The history of a looping agent holds the feedback as a `user` message between two answers, so the screen
    // already shows it apart (measured on a real run). This holds that: it must not fold into the next answer.
    restoreFetch = installApiMock([
      fixture(
        'GET',
        'api/sessions/:sessionId',
        session([
          { role: 'user', contents: [{ $type: 'text', text: 'write the episode' }] },
          { role: 'assistant', contents: [{ $type: 'text', text: 'first draft' }] },
          { role: 'user', contents: [{ $type: 'text', text: 'Reviewer findings (round 1): add a heading' }] },
          { role: 'assistant', contents: [{ $type: 'text', text: 'final answer' }] },
        ]),
      ),
      fixture('GET', 'api/runs', []),
    ]);

    renderScreen(<SessionDetailScreen id={sessionId} />);

    // Exact: the answer is a paragraph of its own.
    const answer = await screen.findByText('final answer');
    const feedback = screen.getByText('Reviewer findings (round 1): add a heading');

    expect(feedback).not.toBe(answer);

    // Each text sits in the block of its own message, and the feedback's block says `user`.
    const answerBlock = answer.closest('div.px-4.py-3') as HTMLElement;
    const feedbackBlock = feedback.closest('div.px-4.py-3') as HTMLElement;

    expect(answerBlock).not.toBe(feedbackBlock);
    expect(within(feedbackBlock).getByText('user')).toBeTruthy();
    expect(within(answerBlock).getByText('assistant')).toBeTruthy();
  });
  it('shows an approval the session no longer waits for as answered, and one it still waits for as waiting', async () => {
    // A run applied the answer and its caller left before the run saved the session: the history holds the request and no
    // answer, and the session reports the request is no longer open. The card must not ask again for a decision that was made.
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([{ role: 'assistant', contents: [approvalRequest] }], [])),
      fixture('GET', 'api/runs', []),
    ]);

    renderScreen(<SessionDetailScreen id={sessionId} />);

    const card = await screen.findByTestId('approval-card');

    expect(within(card).getByText('answered')).toBeTruthy();
    expect(within(card).queryByText('approval required')).toBeNull();
  });

  it('keeps an approval the session still waits for as waiting', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([{ role: 'assistant', contents: [approvalRequest] }], ['req-1'])),
      fixture('GET', 'api/runs', []),
    ]);

    renderScreen(<SessionDetailScreen id={sessionId} />);

    const card = await screen.findByTestId('approval-card');

    expect(within(card).getByText('approval required')).toBeTruthy();
  });
});

function usage(tenantBytes: number | null = 2048) {
  return {
    sessionFiles: 2,
    sessionBytes: 3072,
    maxSessionBytes: 52428800,
    tenantBytes,
    maxTenantBytes: 524288000,
    maxFileBytes: 1048576,
  };
}

function workspaceFile(agent: string, path: string, bytes = 12) {
  return { agent, path, bytes, updatedAt: '2026-11-13T10:02:00Z' };
}

function textResponse(text: string): Response {
  return new Response(text, { status: 200, headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
}

async function openWorkspace() {
  const user = userEvent.setup();

  renderScreen(<SessionDetailScreen id={sessionId} />);
  await user.click(await screen.findByRole('tab', { name: 'Workspace' }));

  return user;
}

describe('SessionDetailScreen workspace tab', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('lists the files grouped by agent with the quota the session and the tenant use', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/sessions/:sessionId/workspace', {
        sessionId,
        files: [workspaceFile('drafter', 'notes/plan.md'), workspaceFile('reviewer', 'review.md', 4096)],
        totalFiles: 2,
        usage: usage(),
      }),
    ]);

    await openWorkspace();

    const files = await screen.findAllByTestId('workspace-file');

    expect(files.map((file) => file.textContent)).toEqual(['notes/plan.md', 'review.md']);
    expect(screen.getByText('drafter')).toBeTruthy();
    expect(screen.getByText('reviewer')).toBeTruthy();
    expect(screen.getByText('3 KiB')).toBeTruthy();
    expect(screen.getByText('4 KiB')).toBeTruthy();
    expect(screen.getByText('2 KiB')).toBeTruthy();
  });

  it('draws a file that holds HTML and a script as text, with no element made from it', async () => {
    const hostile = '<script>window.__pwned = true</script><img src=x onerror="window.__pwned = true">';

    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/sessions/:sessionId/workspace', {
        sessionId,
        files: [workspaceFile('drafter', 'page.html')],
        totalFiles: 1,
        usage: usage(),
      }),
      { method: 'GET', pattern: 'api/sessions/:sessionId/workspace/file', handler: () => textResponse(hostile) },
    ]);

    const user = await openWorkspace();

    await user.click(await screen.findByTestId('workspace-file'));

    const shown = await screen.findByText(hostile);

    expect(shown.closest('pre')).not.toBeNull();
    expect(document.querySelector('script')).toBeNull();
    expect(document.querySelector('img')).toBeNull();
    expect((window as { __pwned?: boolean }).__pwned).toBeUndefined();
  });

  it('says what the workspace is for when a session has no files', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/sessions/:sessionId/workspace', { sessionId, files: [], totalFiles: 0, usage: usage(0) }),
    ]);

    await openWorkspace();

    expect(await screen.findByText('This session has no workspace files')).toBeTruthy();
    expect(screen.queryByTestId('workspace-file')).toBeNull();
  });

  it('keeps the tenant total out of sight when the server withholds it', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/sessions/:sessionId/workspace', {
        sessionId,
        files: [workspaceFile('drafter', 'a.md')],
        totalFiles: 1,
        usage: usage(null),
      }),
    ]);

    await openWorkspace();

    expect(await screen.findByText(/Shown only to callers who manage sessions/)).toBeTruthy();
  });

  it('asks the server for the next page with the skip of the page it shows', async () => {
    const skips: string[] = [];

    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      {
        method: 'GET',
        pattern: 'api/sessions/:sessionId/workspace',
        handler: (_params, url) => {
          const skip = url.searchParams.get('skip') ?? '';
          skips.push(skip);
          const first = skip === '0';

          return {
            sessionId,
            files: first
              ? Array.from({ length: 100 }, (_, index) => workspaceFile('drafter', `f${String(index).padStart(3, '0')}.md`))
              : [workspaceFile('drafter', 'f100.md')],
            totalFiles: 101,
            usage: usage(),
          };
        },
      },
    ]);

    const user = await openWorkspace();

    expect(await screen.findAllByTestId('workspace-file')).toHaveLength(100);

    await user.click(screen.getByRole('button', { name: /next/i }));

    await waitFor(() => expect(screen.getAllByTestId('workspace-file')).toHaveLength(1));
    expect(skips).toEqual(['0', '100']);
    expect(screen.getByText('f100.md')).toBeTruthy();
  });

  it('offers no next page when the files fill the last page exactly', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/sessions/:sessionId/workspace', {
        sessionId,
        files: Array.from({ length: 100 }, (_, index) => workspaceFile('drafter', `f${String(index).padStart(3, '0')}.md`)),
        totalFiles: 100,
        usage: usage(),
      }),
    ]);

    await openWorkspace();

    expect(await screen.findAllByTestId('workspace-file')).toHaveLength(100);
    expect(screen.queryByRole('button', { name: /next/i })).toBeNull();
  });

  it('shows the error of a listing that failed, with a retry', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/sessions/:sessionId/workspace', { title: 'Service unavailable', status: 503 }, 503),
    ]);

    await openWorkspace();

    expect(await screen.findByTestId('error-retry')).toBeTruthy();
    expect(screen.queryByTestId('workspace-file')).toBeNull();
  });
});

function attachment(id: string, fileName: string, owner = sessionId) {
  return {
    id,
    tenantId: 'default',
    sessionId: owner,
    fileName,
    mediaType: 'text/plain',
    byteSize: 12,
    sha256: 'abc',
    createdBy: 'ops',
    createdAt: '2026-11-13T10:02:00Z',
  };
}

/** Attachments of two sessions, answered by the `sessionId` filter the screen sends, as the server does. */
function attachmentRoutes(store: { rows: ReturnType<typeof attachment>[]; deleted: string[] }): FixtureRoute[] {
  return [
    fixture('GET', 'api/sessions/:sessionId', session([])),
    fixture('GET', 'api/runs', []),
    {
      method: 'GET',
      pattern: 'api/attachments',
      handler: (_params, url) => store.rows.filter((row) => row.sessionId === url.searchParams.get('sessionId')),
    },
    {
      method: 'DELETE',
      pattern: 'api/attachments/:id',
      status: 204,
      handler: (params) => {
        store.deleted.push(params['id'] ?? '');
        store.rows = store.rows.filter((row) => row.id !== params['id']);

        return null;
      },
    },
  ];
}

async function openTab(name: string, canOperate = true) {
  const user = userEvent.setup();

  renderScreen(<SessionDetailScreen id={sessionId} canOperate={canOperate} />);
  await user.click(await screen.findByRole('tab', { name }));

  return user;
}

describe('SessionDetailScreen attachments tab', () => {
  let restoreFetch: () => void;
  const createObjectUrl = vi.fn((_blob: Blob) => 'blob:attachment');
  const revokeObjectUrl = vi.fn();
  const originalCreate = URL.createObjectURL;
  const originalRevoke = URL.revokeObjectURL;

  beforeEach(() => {
    URL.createObjectURL = createObjectUrl;
    URL.revokeObjectURL = revokeObjectUrl;
  });

  afterEach(() => {
    restoreFetch();
    createObjectUrl.mockClear();
    revokeObjectUrl.mockClear();
    URL.createObjectURL = originalCreate;
    URL.revokeObjectURL = originalRevoke;
  });

  const rows = () => [attachment('a-1', 'mine.txt'), attachment('a-2', 'other.txt', 'session-2')];

  it('lists the files of this session only', async () => {
    restoreFetch = installApiMock(attachmentRoutes({ rows: rows(), deleted: [] }));

    await openTab('Attachments');

    expect(await screen.findByText('mine.txt')).toBeTruthy();
    expect(screen.queryByText('other.txt')).toBeNull();
    expect(screen.getByText('12 B')).toBeTruthy();
  });

  it('downloads the bytes with the bearer token and saves them under the file name', async () => {
    let authorization: string | null | undefined;
    restoreFetch = installApiMock([
      ...attachmentRoutes({ rows: rows(), deleted: [] }),
      {
        method: 'GET',
        pattern: 'api/attachments/:id',
        handler: (_params, _url, _body, headers) => {
          authorization = headers?.get('Authorization');

          return new Response('file content', { status: 200, headers: { 'Content-Type': 'text/plain' } });
        },
      },
    ]);
    const saved: { name: string; href: string | null }[] = [];
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      saved.push({ name: this.download, href: this.getAttribute('href') });
    });
    setToken('operator-token');

    try {
      const user = await openTab('Attachments');
      await user.click(await screen.findByRole('button', { name: 'Download mine.txt' }));

      await waitFor(() => expect(saved).toEqual([{ name: 'mine.txt', href: 'blob:attachment' }]));
      const blob = createObjectUrl.mock.calls[0]?.[0] as Blob;
      expect(await blob.text()).toBe('file content');
      expect(revokeObjectUrl).toHaveBeenCalledWith('blob:attachment');
      // A plain link to the endpoint would carry no token and no tenant.
      expect(authorization).toBe('Bearer operator-token');
      expect(document.querySelector('a[href*="api/attachments"]')).toBeNull();
    } finally {
      setToken(null);
      click.mockRestore();
    }
  });

  it('shows a failed download on the row it failed for', async () => {
    restoreFetch = installApiMock([
      ...attachmentRoutes({ rows: [attachment('a-1', 'mine.txt')], deleted: [] }),
      {
        method: 'GET',
        pattern: 'api/attachments/:id',
        handler: () => new Response(JSON.stringify({ title: 'Attachment not found' }), { status: 404 }),
      },
    ]);

    const user = await openTab('Attachments');
    await user.click(await screen.findByRole('button', { name: 'Download mine.txt' }));

    expect(await screen.findByText(/Attachment not found/)).toBeTruthy();
    expect(createObjectUrl).not.toHaveBeenCalled();
  });

  it('asks before it deletes and reads the list again', async () => {
    const store = { rows: rows(), deleted: [] as string[] };
    restoreFetch = installApiMock(attachmentRoutes(store));

    const user = await openTab('Attachments');
    await user.click(await screen.findByRole('button', { name: 'Delete mine.txt' }));
    expect(store.deleted).toEqual([]);

    await user.click(screen.getByTestId('confirm-accept'));

    expect(await screen.findByText('This session has no attachments')).toBeTruthy();
    expect(store.deleted).toEqual(['a-1']);
  });

  it('offers no delete to a caller that cannot operate', async () => {
    restoreFetch = installApiMock(attachmentRoutes({ rows: rows(), deleted: [] }));

    await openTab('Attachments', false);

    expect(await screen.findByRole('button', { name: 'Download mine.txt' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Delete mine.txt' })).toBeNull();
  });

  it('shows the error of a listing that failed, with a retry', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/attachments', { title: 'Attachments unavailable' }, 503),
    ]);

    await openTab('Attachments');

    expect(await screen.findByText(/Attachments unavailable/)).toBeTruthy();
    expect(screen.getByTestId('error-retry')).toBeTruthy();
  });
});

describe('SessionDetailScreen voice tab', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('draws no voice tab when the session has no voice connection', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/voice/sessions', []),
    ]);
    const queryClient = createTestQueryClient();

    renderScreen(<SessionDetailScreen id={sessionId} />, { queryClient });

    await screen.findByRole('tab', { name: 'Chat history' });
    // The empty list is read and drawn before anything is asserted about it.
    await waitFor(() => expect(queryClient.getQueryState(['session', sessionId, 'voice', 0])?.status).toBe('success'));
    await act(() => new Promise<void>((done) => setTimeout(done, 0)));
    expect(screen.queryByRole('tab', { name: 'Voice' })).toBeNull();
  });

  it('lists the voice connections of this session with their turns', async () => {
    let filter: string | null = null;
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      {
        method: 'GET',
        pattern: 'api/voice/sessions',
        handler: (_params, url) => {
          filter = url.searchParams.get('sessionId');

          return [
            {
              id: 'voice-1',
              tenantId: 'default',
              sessionId,
              agentName: 'looper',
              startedAt: '2026-11-13T10:00:00Z',
              endedAt: '2026-11-13T10:01:05Z',
              turns: 3,
              failedTurns: 1,
              inputSeconds: 12.5,
              outputChars: 420,
              endReason: 'Client',
            },
          ];
        },
      },
    ]);

    await openTab('Voice');

    const row = (await screen.findByText('Client')).closest('tr') as HTMLElement;
    expect(within(row).getByText('looper')).toBeTruthy();
    expect(within(row).getByText('3')).toBeTruthy();
    expect(within(row).getByText('1 failed')).toBeTruthy();
    expect(within(row).getByText('420')).toBeTruthy();
    expect(filter).toBe(sessionId);
  });

  it('draws the tab with the error when the voice connections cannot be read', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/sessions/:sessionId', session([])),
      fixture('GET', 'api/runs', []),
      fixture('GET', 'api/voice/sessions', { title: 'Voice records unavailable' }, 503),
    ]);

    await openTab('Voice');

    expect(await screen.findByText(/Voice records unavailable/)).toBeTruthy();
    expect(screen.getByTestId('error-retry')).toBeTruthy();
  });
});
