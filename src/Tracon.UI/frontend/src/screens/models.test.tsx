import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock } from '../test/api-fixtures';
import { act, createTestQueryClient, renderScreen, screen, waitFor } from '../test/render';
import { ModelsScreen } from './models';

const health = {
  providerName: 'elevenlabs',
  isHealthy: true,
  latency: '00:00:00.0350000',
  checkedAt: '2026-12-23T10:00:00Z',
  voiceCount: 12,
};

describe('ModelsScreen voice provider', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('says in one line whether the voice provider answers', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/voice/health', health)]);

    renderScreen(<ModelsScreen />);

    const line = await screen.findByTestId('voice-health');
    expect(line.textContent).toContain('elevenlabs');
    expect(line.textContent).toContain('healthy');
    expect(line.textContent).toContain('12 voices');
    expect(line.textContent).toContain('35ms');
  });

  it('counts one voice in the singular', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/voice/health', { ...health, voiceCount: 1 })]);

    renderScreen(<ModelsScreen />);

    const line = await screen.findByTestId('voice-health');
    expect(line.textContent).toContain('1 voice');
    expect(line.textContent).not.toContain('1 voices');
  });

  it('shows why the voice provider is unreachable', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/voice/health', { ...health, isHealthy: false, voiceCount: null, detail: 'The provider rejected the key.' }),
    ]);

    renderScreen(<ModelsScreen />);

    const line = await screen.findByTestId('voice-health');
    expect(line.textContent).toContain('unhealthy');
    expect(line.textContent).toContain('The provider rejected the key.');
  });

  it('draws nothing when no voice provider is configured', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/models', []),
      fixture('GET', 'api/voice/health', { title: 'Voice is not configured' }, 501),
    ]);
    const queryClient = createTestQueryClient();

    renderScreen(<ModelsScreen />, { queryClient });

    await screen.findByText('No provider is registered');
    // The 501 is read and drawn (that is, not drawn) before anything is asserted about it.
    await waitFor(() => expect(queryClient.getQueryState(['voice-health'])?.status).toBe('error'));
    await act(() => new Promise<void>((done) => setTimeout(done, 0)));
    expect(screen.queryByTestId('voice-health')).toBeNull();
    expect(screen.queryByText(/Voice is not configured/)).toBeNull();
  });

  it('shows a health check that failed, with a retry', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/voice/health', { title: 'Voice check failed' }, 500)]);

    renderScreen(<ModelsScreen />);

    expect(await screen.findByText(/Voice check failed/)).toBeTruthy();
    expect(screen.getByTestId('error-retry')).toBeTruthy();
  });
});

describe('ModelsScreen provider health', () => {
  it('shows why the health of the providers cannot be read', async () => {
    const restoreFetch = installApiMock([
      fixture('GET', 'api/models', [{ name: 'openai', displayName: 'OpenAI', models: [] }]),
      fixture('GET', 'api/models/health', { title: 'Provider health unavailable' }, 500),
      fixture('GET', 'api/voice/health', { title: 'Voice is not configured' }, 501),
    ]);

    renderScreen(<ModelsScreen />);

    expect(await screen.findByText(/Provider health unavailable/)).toBeTruthy();
    expect(screen.getByTestId('error-retry')).toBeTruthy();
    restoreFetch();
  });
});
