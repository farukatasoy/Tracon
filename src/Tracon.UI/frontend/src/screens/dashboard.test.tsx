import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor, within } from '../test/render';
import { DashboardScreen } from './dashboard';

const HOUR = 3_600_000;

/** A statistics answer; the agent, model, error class and token counts say which window it was counted over. */
function statistics(
  agentName: string,
  errorClass: string,
  awaitingInputRuns: number,
  inputTokens = 10,
  outputTokens = 5,
) {
  const totalTokens = inputTokens + outputTokens;

  return {
    totalRuns: 3,
    completedRuns: 2,
    failedRuns: 1,
    canceledRuns: 0,
    runningRuns: 0,
    awaitingInputRuns,
    inputTokens,
    outputTokens,
    totalTokens,
    cachedInputTokens: 0,
    cacheWriteInputTokens: 0,
    cacheWriteLongInputTokens: 0,
    reasoningTokens: 0,
    audioInputTokens: 0,
    audioOutputTokens: 0,
    currencyCount: 0,
    runsWithUnknownPricing: 0,
    scoredRuns: 0,
    byAgent: [{ agentName, totalRuns: 3, failedRuns: 1, totalTokens }],
    byModel: [{ modelId: `${agentName}-model`, totalRuns: 3, inputTokens, outputTokens, totalTokens }],
    byVersion: [],
    byUser: [],
    byLabel: [],
    byErrorClass: [
      {
        class: errorClass,
        totalRuns: 1,
        topClusters: [
          { fingerprint: 'f', count: 1, sampleMessage: 'boom happened', sampleRunId: 'run-sample', lastSeenAt: '2026-12-22T10:00:00Z' },
        ],
      },
    ],
  };
}

const startedAfters: string[] = [];

/** Unranged answers count an unpriced run older than every range; ranged ones differ by how far back the window goes. */
const statsRoute: FixtureRoute = {
  method: 'GET',
  pattern: 'api/stats',
  handler: (_params, url) => {
    const startedAfter = url.searchParams.get('startedAfter');

    if (startedAfter === null) {
      return { ...statistics('every-agent', 'Timeout', 1), runsWithUnknownPricing: 1 };
    }

    startedAfters.push(startedAfter);
    const age = Date.now() - new Date(startedAfter).getTime();

    return age < 2 * HOUR
      ? statistics('hour-agent', 'RateLimited', 0, 110, 11)
      : statistics('week-agent', 'ProviderError', 0, 700, 77);
  },
};

/** The ranged answers, with the unranged query of the alert strip answered by `unranged`. */
function statsRouteWithAlerts(unranged: () => unknown): FixtureRoute {
  return {
    method: 'GET',
    pattern: 'api/stats',
    handler: (_params, url) =>
      url.searchParams.get('startedAfter') === null ? unranged() : statistics('ranged-agent', 'ProviderError', 0),
  };
}

function panel(title: string): HTMLElement {
  return screen.getByRole('heading', { name: title }).closest('section') as HTMLElement;
}

const otherRoutes: FixtureRoute[] = [
  fixture('GET', 'api/evaluation/online', { sampleCount: 0 }),
  fixture('GET', 'api/evaluation/scores/summary', { series: [] }),
];

describe('DashboardScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
    startedAfters.length = 0;
  });

  it('counts the selected range in every panel and keeps the alert strip on every run', async () => {
    restoreFetch = installApiMock([statsRoute, ...otherRoutes]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    await userEvent.click(screen.getByRole('button', { name: '7d' }));
    expect(await screen.findByText('week-agent')).toBeTruthy();
    expect(await screen.findByRole('link', { name: 'Provider error' })).toBeTruthy();
    expect(within(panel('Model breakdown')).getByText('week-agent-model')).toBeTruthy();
    expect(within(panel('Model breakdown')).getByText('777 tok')).toBeTruthy();
    expect(within(panel('Token breakdown')).getByText('700')).toBeTruthy();
    expect(within(panel('Token breakdown')).getByText('77')).toBeTruthy();

    await userEvent.click(screen.getByRole('button', { name: '1h' }));
    expect(await screen.findByText('hour-agent')).toBeTruthy();
    expect(screen.queryByText('week-agent')).toBeNull();
    expect(await screen.findByRole('link', { name: 'Rate limited' })).toBeTruthy();
    expect(within(panel('Model breakdown')).getByText('hour-agent-model')).toBeTruthy();
    expect(within(panel('Model breakdown')).getByText('121 tok')).toBeTruthy();
    expect(within(panel('Token breakdown')).getByText('110')).toBeTruthy();
    expect(within(panel('Token breakdown')).getByText('11')).toBeTruthy();

    // The unpriced run counted by the unranged query stays in the alerts, although no ranged window holds it.
    expect(await screen.findByText('1 run with an unpriced model')).toBeTruthy();

    // Every ranged window starts on a whole minute, so a render does not ask for a new one.
    for (const startedAfter of startedAfters) {
      expect(new Date(startedAfter).getTime() % 60_000).toBe(0);
    }
  });

  it('links an error class to the run list of the same window and its sample to the run', async () => {
    restoreFetch = installApiMock([statsRoute, ...otherRoutes]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    await userEvent.click(screen.getByRole('button', { name: '7d' }));
    const row = await screen.findByRole('link', { name: 'Provider error' });
    const href = new URL(row.getAttribute('href') ?? '', 'http://localhost');

    expect(href.pathname).toBe('/runs');
    expect(href.searchParams.get('status')).toBe('Failed');
    expect(href.searchParams.get('errorClass')).toBe('ProviderError');
    expect(href.searchParams.get('includeChildren')).toBe('true');
    // The 7d window the number was counted over, on a whole minute.
    const age = Date.now() - new Date(href.searchParams.get('startedAfter') ?? '').getTime();
    expect(age).toBeGreaterThanOrEqual(7 * 24 * HOUR);
    expect(age).toBeLessThan(7 * 24 * HOUR + 2 * 60_000);

    expect(screen.getByRole('link', { name: '1× · boom happened' }).getAttribute('href')).toBe('/runs/run-sample');
  });

  it('shows the failure in every panel of the statistics when they cannot be read', async () => {
    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/stats', handler: () => ({ title: 'Statistics unavailable' }), status: 500 },
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    // Model, token, agent, error, alert and feedback panels each say so; none of them claims an empty window.
    await waitFor(() => expect(screen.getAllByText(/Statistics unavailable/).length).toBe(6));
    expect(screen.queryByText('No failed run in this window.')).toBeNull();
    expect(screen.queryByText('No agent has run in this window yet.')).toBeNull();
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });

  it('does not say nothing needs attention while the alerts are still loading', async () => {
    let answer: (value: unknown) => void = () => {};
    const held = new Promise((resolve) => {
      answer = resolve;
    });
    restoreFetch = installApiMock([statsRouteWithAlerts(() => held), ...otherRoutes]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    await screen.findByText('ranged-agent');
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();

    answer(statistics('every-agent', 'Timeout', 0));
    expect(await screen.findByText('Nothing needs attention.')).toBeTruthy();
  });

  it('shows why the alerts cannot be read and keeps the provider alert', async () => {
    restoreFetch = installApiMock([
      statsRouteWithAlerts(
        () => new Response(JSON.stringify({ title: 'Alert statistics unavailable' }), { status: 500 }),
      ),
      fixture('GET', 'api/models/health', [{ provider: 'down', status: 'Unhealthy' }]),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    await screen.findByText('ranged-agent');
    expect(await within(panel('Alerts')).findByText(/Alert statistics unavailable/)).toBeTruthy();
    expect(within(panel('Alerts')).getByText('1 provider is unreachable')).toBeTruthy();
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });

  it('does not say nothing needs attention when the alerts cannot be read and no provider is down', async () => {
    restoreFetch = installApiMock([
      statsRouteWithAlerts(
        () => new Response(JSON.stringify({ title: 'Alert statistics unavailable' }), { status: 500 }),
      ),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    expect(await within(panel('Alerts')).findByText(/Alert statistics unavailable/)).toBeTruthy();
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });
});

describe('DashboardScreen alerts', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  const quiet = statsRouteWithAlerts(() => statistics('every-agent', 'Timeout', 0));
  const readOnly = {
    ...testMeta,
    roles: { canRead: true, canOperate: false, canAdminister: false, canAdministerPlatform: false },
  };

  it('shows why the provider health cannot be read and does not say nothing needs attention', async () => {
    restoreFetch = installApiMock([
      quiet,
      fixture('GET', 'api/models/health', { title: 'Provider health unavailable' }, 500),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    expect(await within(panel('Alerts')).findByText(/Provider health unavailable/)).toBeTruthy();
    expect(within(panel('Alerts')).getByTestId('error-retry')).toBeTruthy();
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });

  // An answered workflow run keeps the status `AwaitingInput`, so a count of the runs would never go back to zero.
  it('says nothing needs attention once every workflow request is answered, although its run keeps its status', async () => {
    let asked: URL | undefined;
    restoreFetch = installApiMock([
      statsRouteWithAlerts(() => statistics('every-agent', 'Timeout', 3)),
      {
        method: 'GET',
        pattern: 'api/workflows/requests',
        handler: (_params, url) => {
          asked = url;

          return [];
        },
      },
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    expect(await screen.findByText('Nothing needs attention.')).toBeTruthy();
    expect(asked?.searchParams.get('state')).toBe('pending');
  });

  it('counts the workflow requests that wait for an answer and leads to them', async () => {
    restoreFetch = installApiMock([
      quiet,
      fixture('GET', 'api/workflows/requests', [{ requestId: 'a' }, { requestId: 'b' }]),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    const link = await screen.findByRole('link', { name: '2 workflow requests await an answer' });
    expect(link.getAttribute('href')).toBe('/approvals');
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });

  it('says that more requests can wait than one page holds', async () => {
    restoreFetch = installApiMock([
      quiet,
      fixture('GET', 'api/workflows/requests', Array.from({ length: 200 }, (_, index) => ({ requestId: `r${index}` }))),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    expect(await screen.findByRole('link', { name: '200+ workflow requests await an answer' })).toBeTruthy();
  });

  it('takes a host without the workflow engine as one where no request waits', async () => {
    restoreFetch = installApiMock([
      quiet,
      fixture('GET', 'api/workflows/requests', { title: 'Workflow engine is not registered' }, 501),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    expect(await screen.findByText('Nothing needs attention.')).toBeTruthy();
  });

  it('shows why the workflow requests cannot be read and does not say nothing needs attention', async () => {
    restoreFetch = installApiMock([
      quiet,
      fixture('GET', 'api/workflows/requests', { title: 'Requests unavailable' }, 500),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    expect(await within(panel('Alerts')).findByText(/Requests unavailable/)).toBeTruthy();
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });

  it('counts the tool calls that wait for an approval and leads to them', async () => {
    restoreFetch = installApiMock([
      quiet,
      fixture('GET', 'api/approvals/pending', [{ id: 'a' }, { id: 'b' }]),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    const link = await screen.findByRole('link', { name: '2 tool calls await approval' });
    expect(link.getAttribute('href')).toBe('/approvals');
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });

  it('shows why the approvals cannot be read and does not say nothing needs attention', async () => {
    restoreFetch = installApiMock([
      quiet,
      fixture('GET', 'api/approvals/pending', { title: 'Approvals unavailable' }, 500),
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    expect(await within(panel('Alerts')).findByText(/Approvals unavailable/)).toBeTruthy();
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
  });

  // The server lists the waiting approvals to an operator only, so another role must not read "nothing" from it.
  it('asks for no approvals without the operator role, and says they are not counted', async () => {
    let asked = 0;
    restoreFetch = installApiMock([
      quiet,
      {
        method: 'GET',
        pattern: 'api/approvals/pending',
        handler: () => {
          asked += 1;

          return [];
        },
      },
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={readOnly} />);

    expect(await within(panel('Alerts')).findByText(/approvals that wait are counted only for a role/)).toBeTruthy();
    expect(screen.queryByText('Nothing needs attention.')).toBeNull();
    expect(asked).toBe(0);
  });
});

/**
 * The alert strip over `unpriced` runs without a price; the button fills `priced` of them. `held` keeps the fill
 * unanswered until the test lets it go.
 */
function costRoutes(
  state: { unpriced: number; priced: number; ranged: number; unranged: number; posts: number },
  held: Promise<unknown> = Promise.resolve(),
): FixtureRoute[] {
  return [
    {
      method: 'GET',
      pattern: 'api/stats',
      handler: (_params, url) => {
        if (url.searchParams.get('startedAfter') === null) {
          state.unranged += 1;
        } else {
          state.ranged += 1;
        }

        return { ...statistics('priced-agent', 'Timeout', 0), runsWithUnknownPricing: state.unpriced };
      },
    },
    {
      method: 'POST',
      pattern: 'api/stats/recalculate-costs',
      handler: async () => {
        state.posts += 1;
        await held;
        state.unpriced -= state.priced;

        return { runsConsidered: 4, runsUpdated: state.priced, runsStillUnknown: state.unpriced, runsSkipped: 7 };
      },
    },
    ...otherRoutes,
  ];
}

describe('DashboardScreen missing costs', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('fills the missing costs once on a double click, shows the four counts and reads both statistics again', async () => {
    const state = { unpriced: 4, priced: 3, ranged: 0, unranged: 0, posts: 0 };
    let answer: (value: unknown) => void = () => {};
    const held = new Promise((resolve) => {
      answer = resolve;
    });
    restoreFetch = installApiMock(costRoutes(state, held));
    const user = userEvent.setup();
    renderScreen(<DashboardScreen meta={testMeta} />);

    const button = await screen.findByRole('button', { name: 'Fill in missing costs' });
    // The hint says which unpriced run the button cannot help with.
    expect(screen.getByText(/spent on another model cannot be priced here/)).toBeTruthy();
    await waitFor(() => expect(state.ranged).toBe(1));
    const before = { ranged: state.ranged, unranged: state.unranged };
    // Both clicks land while the first request is still unanswered.
    await user.dblClick(button);
    answer(undefined);

    const result = await screen.findByTestId('cost-recalculation-result');
    expect(result.textContent).toBe('Checked 4 · priced 3 · still unknown 1 · left unchanged 7');
    expect(state.posts).toBe(1);
    await waitFor(() => {
      expect(state.unranged).toBeGreaterThan(before.unranged);
      expect(state.ranged).toBeGreaterThan(before.ranged);
    });
    // One run is still without a price: the strip says so and keeps the way to configure it.
    expect(await screen.findByText('1 run with an unpriced model')).toBeTruthy();
    expect(screen.getByRole('link', { name: /Configure pricing/ })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Fill in missing costs' })).toBeTruthy();
  });

  it('keeps the result on screen when no run is left without a price', async () => {
    const state = { unpriced: 2, priced: 2, ranged: 0, unranged: 0, posts: 0 };
    restoreFetch = installApiMock(costRoutes(state));
    const user = userEvent.setup();
    renderScreen(<DashboardScreen meta={testMeta} />);

    await user.click(await screen.findByRole('button', { name: 'Fill in missing costs' }));

    expect(await screen.findByText('Nothing needs attention.')).toBeTruthy();
    expect(screen.getByTestId('cost-recalculation-result').textContent).toBe(
      'Checked 4 · priced 2 · still unknown 0 · left unchanged 7',
    );
    expect(screen.queryByRole('button', { name: 'Fill in missing costs' })).toBeNull();
  });

  it('shows the four counts without waiting for the statistics to be read again', async () => {
    const state = { unpriced: 2, priced: 2, ranged: 0, unranged: 0, posts: 0 };
    let filled = false;
    restoreFetch = installApiMock([
      {
        method: 'POST',
        pattern: 'api/stats/recalculate-costs',
        handler: () => {
          filled = true;

          return { runsConsidered: 2, runsUpdated: 2, runsStillUnknown: 0, runsSkipped: 0 };
        },
      },
      {
        method: 'GET',
        pattern: 'api/stats',
        // The reads after the fill never answer.
        handler: () =>
          filled ? new Promise(() => {}) : { ...statistics('priced-agent', 'Timeout', 0), runsWithUnknownPricing: 2 },
      },
      ...costRoutes(state),
    ]);
    const user = userEvent.setup();
    renderScreen(<DashboardScreen meta={testMeta} />);

    await user.click(await screen.findByRole('button', { name: 'Fill in missing costs' }));

    expect(await screen.findByTestId('cost-recalculation-result')).toBeTruthy();
  });

  it('offers the button to an administrator only', async () => {
    const state = { unpriced: 2, priced: 2, ranged: 0, unranged: 0, posts: 0 };
    restoreFetch = installApiMock(costRoutes(state));
    renderScreen(
      <DashboardScreen meta={{ ...testMeta, roles: { canRead: true, canOperate: true, canAdminister: false, canAdministerPlatform: false } }} />,
    );

    expect(await screen.findByText('2 runs with unpriced models')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Fill in missing costs' })).toBeNull();
  });

  it('shows why the costs could not be filled in', async () => {
    const state = { unpriced: 2, priced: 2, ranged: 0, unranged: 0, posts: 0 };
    restoreFetch = installApiMock([
      {
        method: 'POST',
        pattern: 'api/stats/recalculate-costs',
        status: 500,
        handler: () => ({ title: 'Recalculation failed' }),
      },
      ...costRoutes(state),
    ]);
    const user = userEvent.setup();
    renderScreen(<DashboardScreen meta={testMeta} />);

    await user.click(await screen.findByRole('button', { name: 'Fill in missing costs' }));

    expect(await screen.findByText(/Recalculation failed/)).toBeTruthy();
    expect(screen.queryByTestId('cost-recalculation-result')).toBeNull();
  });
});
