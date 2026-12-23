import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { installApiMock, type FixtureRoute } from '../test/api-fixtures';
import { fireEvent, renderScreen, screen, waitFor } from '../test/render';
import { RunsScreen } from './runs';

const listQueries: URLSearchParams[] = [];

const runsRoute: FixtureRoute = {
  method: 'GET',
  pattern: 'api/runs',
  handler: (_params, url) => {
    listQueries.push(url.searchParams);

    return [
      { id: 'run-eval', agentName: 'judge', status: 'Failed', kind: 'Eval', depth: 0, childRunCount: 0, eventCount: 1, startedAt: '2026-12-22T10:00:00Z' },
    ];
  },
};

function lastListQuery(): URLSearchParams {
  return listQueries.at(-1) as URLSearchParams;
}

describe('RunsScreen filters', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
    listQueries.length = 0;
    vi.unstubAllEnvs();
  });

  it('reads the filters of the address and sends them to the list', async () => {
    window.history.replaceState(
      null,
      '',
      '/runs?status=Failed&errorClass=ProviderError&startedAfter=2026-12-20T10%3A00%3A00.000Z' +
        '&startedBefore=2026-12-23T10%3A00%3A00.000Z&kind=Agent&includeChildren=true',
    );
    restoreFetch = installApiMock([runsRoute]);
    renderScreen(<RunsScreen />);

    await screen.findByText('judge');
    const sent = lastListQuery();
    expect(sent.get('status')).toBe('Failed');
    expect(sent.get('errorClass')).toBe('ProviderError');
    expect(sent.get('startedAfter')).toBe('2026-12-20T10:00:00.000Z');
    expect(sent.get('startedBefore')).toBe('2026-12-23T10:00:00.000Z');
    expect(sent.get('kind')).toBe('Agent');
    expect(sent.get('includeChildren')).toBe('true');

    expect((screen.getByLabelText('Error class') as HTMLSelectElement).value).toBe('ProviderError');
    expect((screen.getByLabelText('Kind') as HTMLSelectElement).value).toBe('Agent');

    // An eval run is in the list but not in the dashboard's count, so its row says what it is.
    expect(screen.getByRole('cell', { name: /Eval/ })).toBeTruthy();
  });

  it('writes a changed filter into the address without adding a history entry, and reset keeps the session', async () => {
    window.history.replaceState(null, '', '/runs?sessionId=conv_1');
    restoreFetch = installApiMock([runsRoute]);
    renderScreen(<RunsScreen />);
    await screen.findByText('judge');
    const entries = window.history.length;

    await userEvent.selectOptions(screen.getByLabelText('Error class'), 'RateLimited');
    await waitFor(() => expect(lastListQuery().get('errorClass')).toBe('RateLimited'));
    expect(new URLSearchParams(window.location.search).get('errorClass')).toBe('RateLimited');
    expect(new URLSearchParams(window.location.search).get('sessionId')).toBe('conv_1');
    expect(window.history.length).toBe(entries);

    await userEvent.click(screen.getByRole('button', { name: 'Clear filters' }));
    await waitFor(() => expect(window.location.search).toBe('?sessionId=conv_1'));
    expect(lastListQuery().get('errorClass')).toBeNull();
    expect(lastListQuery().get('sessionId')).toBe('conv_1');
  });

  it('writes the local time of a date filter into the address as the UTC instant it names', async () => {
    // A fixed zone ahead of UTC, so the conversion shows on a machine that runs on UTC too.
    vi.stubEnv('TZ', 'Asia/Kolkata');
    expect(new Date('2026-12-20T10:00:00Z').getTimezoneOffset()).toBe(-330);
    window.history.replaceState(null, '', '/runs');
    restoreFetch = installApiMock([runsRoute]);
    renderScreen(<RunsScreen />);
    await screen.findByText('judge');

    fireEvent.change(screen.getByLabelText('Started after'), { target: { value: '2026-12-20T15:30' } });
    fireEvent.change(screen.getByLabelText('Started before'), { target: { value: '2026-12-21T02:00' } });

    await waitFor(() => expect(lastListQuery().get('startedBefore')).toBe('2026-12-20T20:30:00.000Z'));
    expect(lastListQuery().get('startedAfter')).toBe('2026-12-20T10:00:00.000Z');
    const address = new URLSearchParams(window.location.search);
    expect(address.get('startedAfter')).toBe('2026-12-20T10:00:00.000Z');
    expect(address.get('startedBefore')).toBe('2026-12-20T20:30:00.000Z');
    // The control shows the local time again, not the UTC one it wrote.
    expect((screen.getByLabelText('Started after') as HTMLInputElement).value).toBe('2026-12-20T15:30');
    expect((screen.getByLabelText('Started before') as HTMLInputElement).value).toBe('2026-12-21T02:00');
  });

  it('shows the filter of the address it moves back to', async () => {
    window.history.replaceState(null, '', '/runs');
    restoreFetch = installApiMock([runsRoute]);
    renderScreen(<RunsScreen />);
    await screen.findByText('judge');

    window.history.pushState(null, '', '/runs?errorClass=Timeout');
    window.dispatchEvent(new PopStateEvent('popstate'));
    await waitFor(() => expect(lastListQuery().get('errorClass')).toBe('Timeout'));
    expect((screen.getByLabelText('Error class') as HTMLSelectElement).value).toBe('Timeout');
  });
});
