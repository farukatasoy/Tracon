import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock } from '../test/api-fixtures';
import { createTestQueryClient, renderScreen, screen, waitFor } from '../test/render';
import { ReplayPanel } from './replay-panel';

const recorded = fixture('GET', 'api/runs/:runId/input', { messages: [] });

describe('ReplayPanel', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('gives up on an input the server cannot read, and says why', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/runs/:runId/input', { title: 'Input store unavailable' }, 500)]);

    renderScreen(<ReplayPanel runId="run-1" agentName="support" />);

    expect(await screen.findByText(/Input store unavailable/)).toBeTruthy();
    expect(screen.getByTestId('error-retry')).toBeTruthy();
    expect(screen.queryByTestId('replay-run')).toBeNull();
  });

  it.each([404, 403])('draws nothing for an input the server answers %d for', async (status) => {
    restoreFetch = installApiMock([fixture('GET', 'api/runs/:runId/input', { title: 'No input' }, status)]);
    const queryClient = createTestQueryClient();

    renderScreen(<ReplayPanel runId="run-1" agentName="support" />, { queryClient });

    await waitFor(() => expect(screen.queryByTestId('replay-run')).toBeNull());
    expect(queryClient.getQueryState(['run-input', 'run-1'])?.status).toBe('error');
    expect(screen.queryByText(/No input/)).toBeNull();
  });

  it('gives up on a version list the server cannot read, says why, and still replays', async () => {
    restoreFetch = installApiMock([
      recorded,
      fixture('GET', 'api/agents/:name/versions', { title: 'Version store unavailable' }, 500),
    ]);

    renderScreen(<ReplayPanel runId="run-1" agentName="support" />);

    expect(await screen.findByText(/Version store unavailable/)).toBeTruthy();
    expect(screen.getByTestId('replay-run')).toHaveProperty('disabled', false);
  });

  it('takes a missing version list as an answer: a code agent keeps none', async () => {
    restoreFetch = installApiMock([recorded, fixture('GET', 'api/agents/:name/versions', { title: 'No versions' }, 404)]);
    const queryClient = createTestQueryClient();

    renderScreen(<ReplayPanel runId="run-1" agentName="support" />, { queryClient });

    await waitFor(() => expect(queryClient.getQueryState(['agent-versions', 'support'])?.status).toBe('error'));
    expect(screen.queryByText(/No versions/)).toBeNull();
    expect(screen.getByTestId('replay-run')).toBeTruthy();
  });
});
