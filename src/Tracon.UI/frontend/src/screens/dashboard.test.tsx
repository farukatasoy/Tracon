import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
import { DashboardScreen } from './dashboard';

const HOUR = 3_600_000;

/** A statistics answer; `byAgent` and `byErrorClass` say which window it was counted over. */
function statistics(agentName: string, errorClass: string, awaitingInputRuns: number) {
  return {
    totalRuns: 3,
    completedRuns: 2,
    failedRuns: 1,
    canceledRuns: 0,
    runningRuns: 0,
    awaitingInputRuns,
    inputTokens: 10,
    outputTokens: 5,
    totalTokens: 15,
    cachedInputTokens: 0,
    cacheWriteInputTokens: 0,
    cacheWriteLongInputTokens: 0,
    reasoningTokens: 0,
    audioInputTokens: 0,
    audioOutputTokens: 0,
    currencyCount: 0,
    runsWithUnknownPricing: 0,
    scoredRuns: 0,
    byAgent: [{ agentName, totalRuns: 3, failedRuns: 1, totalTokens: 15 }],
    byModel: [{ modelId: `${agentName}-model`, totalRuns: 3, inputTokens: 10, outputTokens: 5, totalTokens: 15 }],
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

/** Unranged answers count an approval older than every range; ranged ones differ by how far back the window goes. */
const statsRoute: FixtureRoute = {
  method: 'GET',
  pattern: 'api/stats',
  handler: (_params, url) => {
    const startedAfter = url.searchParams.get('startedAfter');

    if (startedAfter === null) {
      return statistics('every-agent', 'Timeout', 1);
    }

    startedAfters.push(startedAfter);
    const age = Date.now() - new Date(startedAfter).getTime();

    return age < 2 * HOUR ? statistics('hour-agent', 'RateLimited', 0) : statistics('week-agent', 'ProviderError', 0);
  },
};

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

    await userEvent.click(screen.getByRole('button', { name: '1h' }));
    expect(await screen.findByText('hour-agent')).toBeTruthy();
    expect(screen.queryByText('week-agent')).toBeNull();
    expect(await screen.findByRole('link', { name: 'Rate limited' })).toBeTruthy();

    // The approval counted by the unranged query stays in the alerts, although no ranged window holds it.
    expect(await screen.findByText('1 run awaits input')).toBeTruthy();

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
    expect(startedAfters).toContain(href.searchParams.get('startedAfter'));

    expect(screen.getByRole('link', { name: '1× · boom happened' }).getAttribute('href')).toBe('/runs/run-sample');
  });

  it('shows the failure in the agent, error and feedback panels when the statistics cannot be read', async () => {
    restoreFetch = installApiMock([
      { method: 'GET', pattern: 'api/stats', handler: () => ({ title: 'Statistics unavailable' }), status: 500 },
      ...otherRoutes,
    ]);
    renderScreen(<DashboardScreen meta={testMeta} />);

    // Model, token, agent, error and feedback panels each say so; none of them claims an empty window.
    await waitFor(() => expect(screen.getAllByText(/Statistics unavailable/).length).toBe(5));
    expect(screen.queryByText('No failed run in this window.')).toBeNull();
    expect(screen.queryByText('No agent has run in this window yet.')).toBeNull();
  });
});
