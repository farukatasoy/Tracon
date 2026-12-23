import { afterEach, describe, expect, it, vi } from 'vitest';
import { fixture, installApiMock } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
import { RetentionPanel } from './retention-panel';

describe('RetentionPanel linked from another screen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('comes into view when the address names the section', async () => {
    window.history.replaceState(null, '', '/settings?section=retention');
    const scroll = vi.spyOn(Element.prototype, 'scrollIntoView').mockImplementation(() => {});
    restoreFetch = installApiMock([fixture('GET', 'api/retention/preview', [])]);

    renderScreen(<RetentionPanel canAdminister />);

    await screen.findByRole('button', { name: /Run all/ });
    await waitFor(() => expect(scroll).toHaveBeenCalledTimes(1));
    expect((scroll.mock.contexts[0] as Element).textContent).toContain('Run all');
    scroll.mockRestore();
  });

  it('stays where it is otherwise', async () => {
    const scroll = vi.spyOn(Element.prototype, 'scrollIntoView').mockImplementation(() => {});
    restoreFetch = installApiMock([fixture('GET', 'api/retention/preview', [])]);

    renderScreen(<RetentionPanel canAdminister />);

    await screen.findByRole('button', { name: /Run all/ });
    expect(scroll).not.toHaveBeenCalled();
    scroll.mockRestore();
  });
});
