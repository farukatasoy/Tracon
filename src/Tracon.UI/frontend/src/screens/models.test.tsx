import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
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
    let asked = 0;
    restoreFetch = installApiMock([
      fixture('GET', 'api/models', []),
      {
        method: 'GET',
        pattern: 'api/voice/health',
        status: 501,
        handler: () => {
          asked += 1;

          return { title: 'Voice is not configured' };
        },
      },
    ]);

    renderScreen(<ModelsScreen />);

    await screen.findByText('No provider is registered');
    await waitFor(() => expect(asked).toBe(1));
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
