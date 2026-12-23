import { afterEach, describe, expect, it } from 'vitest';
import userEvent from '@testing-library/user-event';
import { routes as consoleRoutes } from '../app';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { fireEvent, renderScreen, screen, waitFor } from '../test/render';
import { RunDetailScreen } from './run-detail';

const runId = '11111111-1111-1111-1111-111111111111';
const newRunId = '99999999-9999-9999-9999-999999999999';

const checkpoints = [
  { checkpointId: 'c-first', parentCheckpointId: null, createdAt: '2026-09-01T10:00:01Z', stateMafVersion: '1.0' },
  { checkpointId: 'c-second', parentCheckpointId: 'c-first', createdAt: '2026-09-01T10:00:02Z', stateMafVersion: '1.0' },
];

function runRecord(overrides: Record<string, unknown> = {}) {
  return {
    id: runId,
    tenantId: 'default',
    kind: 'Workflow',
    agentName: 'chain',
    workflowName: 'chain',
    agentVersion: null,
    status: 'Failed',
    startedAt: '2026-09-01T10:00:00Z',
    completedAt: '2026-09-01T10:00:30Z',
    childRunCount: 0,
    parentRunId: null,
    ...overrides,
  };
}

/** What a resume sent: the two headers it is made of and the body. */
interface ResumeCall {
  key: string | null;
  prefer: string | null;
  body: unknown;
}

/**
 * The routes of a settled run. `resume` answers the Nth resume call; `calls`
 * and `seen` count what the screen asked for.
 */
function routes(
  record: ReturnType<typeof runRecord>,
  {
    list = checkpoints,
    resume,
    calls = [],
    seen = { checkpoints: 0, tools: 0 },
    extra = [],
  }: {
    list?: typeof checkpoints;
    resume?: (attempt: number) => Response | Promise<Response>;
    calls?: ResumeCall[];
    seen?: { checkpoints: number; tools: number };
    extra?: FixtureRoute[];
  } = {},
): FixtureRoute[] {
  return [
    fixture('GET', 'api/runs/:runId', record),
    {
      method: 'GET',
      pattern: 'api/runs/:runId/events',
      handler: () => new Response('', { status: 200, headers: { 'Content-Type': 'text/event-stream' } }),
    },
    fixture('GET', 'api/runs/:runId/trace', { spans: [] }),
    fixture('GET', 'api/runs/:runId/tree', []),
    {
      method: 'GET',
      pattern: 'api/runs/:runId/tools',
      handler: () => {
        seen.tools += 1;
        return [];
      },
    },
    {
      method: 'GET',
      pattern: 'api/workflows/runs/:runId/checkpoints',
      handler: () => {
        seen.checkpoints += 1;
        return list;
      },
    },
    {
      method: 'POST',
      pattern: 'api/workflows/runs/:runId/resume',
      handler: (_params, _url, body, headers) => {
        calls.push({ key: headers?.get('Idempotency-Key') ?? null, prefer: headers?.get('Prefer') ?? null, body });
        return resume?.(calls.length) ?? accepted();
      },
    },
    ...extra,
  ];
}

function accepted(): Response {
  return new Response(
    JSON.stringify({ runId: newRunId, jobId: newRunId, location: 'x', eventsLocation: 'y' }),
    { status: 202, headers: { 'Content-Type': 'application/json' } },
  );
}

function inProgress(): Response {
  return new Response(JSON.stringify({ title: 'Run is in progress', detail: 'Run x is still running.' }), {
    status: 409,
    headers: { 'Content-Type': 'application/problem+json' },
  });
}

describe('RunDetailScreen workflow resume', () => {
  let restoreFetch: () => void;

  afterEach(() => restoreFetch());

  it.each(['Failed', 'Canceled'])('offers a resume for a %s workflow run to an operator', async (status) => {
    restoreFetch = installApiMock(routes(runRecord({ status })));

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    expect(await screen.findByTestId('resume-run')).toBeTruthy();
  });

  it.each([
    ['a running workflow run', { status: 'Running' }, true],
    ['a queued workflow run', { status: 'Queued' }, true],
    ['a waiting workflow run', { status: 'AwaitingInput' }, true],
    ['a completed workflow run', { status: 'Completed' }, true],
    ['a failed agent run', { kind: 'Agent', workflowName: null }, true],
    ['a failed step run', { kind: 'Step', workflowName: null }, true],
    ['a failed workflow run, read by a reader', {}, false],
  ])('offers no resume and asks for no checkpoint on %s', async (_name, overrides, canOperate) => {
    const seen = { checkpoints: 0, tools: 0 };
    const record = runRecord(overrides);
    restoreFetch = installApiMock(routes(record, { seen }));

    renderScreen(<RunDetailScreen id={runId} canOperate={canOperate} />);

    await screen.findByRole('heading', { name: /Transcript/ });

    // A settled run reads its tool calls in the same commit a panel would mount in: once that
    // request arrived, a checkpoint request would have arrived too.
    if (record.status !== 'Running' && record.status !== 'Queued') {
      await waitFor(() => expect(seen.tools).toBeGreaterThan(0));
    }

    expect(screen.queryByTestId('resume-panel')).toBeNull();
    expect(seen.checkpoints).toBe(0);
  });

  it.each([
    ['an operator', true],
    ['a reader', false],
  ])('gives the run page of the route table the role of %s', async (_name, canOperate) => {
    const seen = { checkpoints: 0, tools: 0 };
    restoreFetch = installApiMock(routes(runRecord(), { seen }));
    const meta = { ...testMeta, roles: { canRead: true, canOperate, canAdminister: false, canAdministerPlatform: false } };
    const page = consoleRoutes(meta).find((route) => route.pattern === 'runs/:id');

    renderScreen(<>{page?.render({ id: runId })}</>);

    await screen.findByRole('heading', { name: /Transcript/ });
    await waitFor(() => expect(seen.tools).toBeGreaterThan(0));

    if (canOperate) {
      expect(await screen.findByTestId('resume-run')).toBeTruthy();
    } else {
      expect(screen.queryByTestId('resume-panel')).toBeNull();
      expect(seen.checkpoints).toBe(0);
    }
  });

  // A host may turn queuing (`Tracon:AsyncRun:Enabled`) or idempotency keys (`Tracon:Idempotency:Enabled`) off. The
  // console resumes only queued and keyed, so what the operator gets is the server's own explanation, as it wrote it.
  it.each([
    [
      'queuing',
      'Queuing not enabled',
      "The 'Prefer: respond-async' header was sent, but queued runs are not enabled on this server. Send the request without the header to run it now.",
    ],
    [
      'idempotency keys',
      'Idempotency support disabled',
      "The 'Idempotency-Key' header was sent, but idempotency support is disabled in this server.",
    ],
  ])('shows the answer of a server that has %s turned off and stays on the run', async (_name, title, detail) => {
    restoreFetch = installApiMock(
      routes(runRecord(), {
        resume: () =>
          new Response(JSON.stringify({ title, detail }), {
            status: 501,
            headers: { 'Content-Type': 'application/problem+json' },
          }),
      }),
    );
    const user = userEvent.setup();
    const before = window.location.pathname;

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    await user.click(await screen.findByTestId('resume-run'));
    await user.click(screen.getByTestId('confirm-accept'));

    expect((await screen.findByRole('alert')).textContent).toBe(`${title}: ${detail}`);
    expect(screen.getByRole('dialog')).toBeTruthy();
    expect(window.location.pathname).toBe(before);
  });

  it('sends one queued, keyed resume on a double click and opens the new run', async () => {
    const calls: ResumeCall[] = [];
    let answer: (response: Response) => void = () => {};
    const held = new Promise<Response>((done) => {
      answer = done;
    });
    restoreFetch = installApiMock(routes(runRecord(), { calls, resume: () => held }));
    const user = userEvent.setup();

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    await user.click(await screen.findByTestId('resume-run'));
    expect(screen.getByRole('dialog').textContent).toContain('can happen a second time');

    const confirm = screen.getByTestId('confirm-accept');
    fireEvent.click(confirm);
    fireEvent.click(confirm);

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]?.prefer).toBe('respond-async');
    expect(calls[0]?.key).toMatch(/^[0-9a-f]{32}$/);
    expect(calls[0]?.body).toEqual({ checkpointId: null, definitionVersion: null });

    answer(accepted());

    await waitFor(() => expect(window.location.pathname).toContain(`runs/${newRunId}`));
    expect(calls).toHaveLength(1);
  });

  it('shows the refusal, retries it under the same key and takes a new key for a new dialog', async () => {
    const calls: ResumeCall[] = [];
    // Each answer is held until the dialog shows the request in flight, as it does with a server that takes any time.
    const answers: ((response: Response) => void)[] = [];
    restoreFetch = installApiMock(
      routes(runRecord(), { calls, resume: () => new Promise<Response>((done) => answers.push(done)) }),
    );
    const user = userEvent.setup();
    const confirmAndAnswer = async (response: Response): Promise<void> => {
      await user.click(screen.getByTestId('confirm-accept'));
      await waitFor(() => expect((screen.getByTestId('confirm-accept') as HTMLButtonElement).disabled).toBe(true));
      answers.shift()?.(response);
      await waitFor(() => expect((screen.getByTestId('confirm-accept') as HTMLButtonElement).disabled).toBe(false));
    };

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    await user.click(await screen.findByTestId('resume-run'));
    await confirmAndAnswer(inProgress());

    expect(screen.getByRole('alert').textContent).toContain('Run is in progress: Run x is still running.');

    await confirmAndAnswer(inProgress());

    expect(calls).toHaveLength(2);
    expect(calls[1]?.key).toBe(calls[0]?.key);

    await user.click(screen.getByTestId('confirm-cancel'));
    await user.click(screen.getByTestId('resume-run'));

    // The refusal of the closed dialog is not carried into the next one.
    expect(screen.queryByRole('alert')).toBeNull();

    await user.click(screen.getByTestId('confirm-accept'));
    await waitFor(() => expect(calls).toHaveLength(3));
    expect(calls[2]?.key).not.toBe(calls[0]?.key);
  });

  it('says why when the run has no checkpoint', async () => {
    restoreFetch = installApiMock(routes(runRecord(), { list: [] }));

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    expect((await screen.findByTestId('resume-none')).textContent).toContain('has no checkpoint');
    expect(screen.queryByTestId('resume-run')).toBeNull();
  });

  it('sends a resumed run that wrote no checkpoint of its own back to the run it continued', async () => {
    const source = '33333333-3333-3333-3333-333333333333';
    restoreFetch = installApiMock(routes(runRecord({ continuedFromRunId: source }), { list: [] }));

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    const link = await screen.findByRole('link', { name: 'Resume the run it continued' });

    expect(link.getAttribute('href')).toContain(`/runs/${source}`);
    expect(screen.queryByTestId('resume-run')).toBeNull();
  });

  it('sends another checkpoint and another definition version only once the operator picks them', async () => {
    const calls: ResumeCall[] = [];
    restoreFetch = installApiMock(
      routes(runRecord({ agentVersion: 2 }), {
        calls,
        extra: [fixture('GET', 'api/workflows/:name/versions', [{ version: 3 }, { version: 2 }, { version: 1 }])],
      }),
    );
    const user = userEvent.setup();

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    await user.click(await screen.findByTestId('resume-choose'));

    // The latest checkpoint is the default; the recorded version is not offered a second time.
    expect((screen.getByRole('radio', { name: /Checkpoint 2/ }) as HTMLInputElement).checked).toBe(true);
    const version = screen.getByTestId('resume-version') as HTMLSelectElement;
    await waitFor(() => expect(version.options.length).toBe(3));
    expect([...version.options].map((option) => option.value)).toEqual(['', '3', '1']);

    await user.click(screen.getByRole('radio', { name: /Checkpoint 1/ }));
    await user.selectOptions(version, '3');
    await user.click(screen.getByTestId('resume-run'));
    await user.click(screen.getByTestId('confirm-accept'));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]?.body).toEqual({ checkpointId: 'c-first', definitionVersion: 3 });
  });

  it('drops a choice the operator closed, so nothing hidden is sent', async () => {
    const calls: ResumeCall[] = [];
    restoreFetch = installApiMock(routes(runRecord(), { calls }));
    const user = userEvent.setup();

    renderScreen(<RunDetailScreen id={runId} canOperate />);

    await user.click(await screen.findByTestId('resume-choose'));
    // A run of a workflow defined in code records no version: nothing to choose.
    expect(screen.queryByTestId('resume-version')).toBeNull();
    await user.click(screen.getByRole('radio', { name: /Checkpoint 1/ }));
    await user.click(screen.getByTestId('resume-choose'));
    await user.click(screen.getByTestId('resume-run'));
    await user.click(screen.getByTestId('confirm-accept'));

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0]?.body).toEqual({ checkpointId: null, definitionVersion: null });
  });
});
