import { afterEach, describe, expect, it } from 'vitest';
import type { TraconMetaResponse } from '@tracon/client';
import { installApiMock, testMeta } from '../test/api-fixtures';
import { renderScreen, screen } from '../test/render';
import { SettingsScreen } from './settings';

describe('SettingsScreen', () => {
  let restoreFetch: () => void = () => {};

  afterEach(() => {
    restoreFetch();
  });

  it('shows the version and the stores the server reported', async () => {
    restoreFetch = installApiMock([]);

    renderScreen(<SettingsScreen meta={{ ...testMeta, version: '1.2.3' }} />);

    expect(await screen.findByText('1.2.3')).toBeTruthy();
    expect(screen.getAllByText('Test').length).toBeGreaterThan(0);
  });

  it('says what the server did not report instead of failing', async () => {
    restoreFetch = installApiMock([]);

    const narrow: TraconMetaResponse = { ...testMeta, version: null, storage: null };

    renderScreen(<SettingsScreen meta={narrow} />);

    expect(await screen.findByText('not reported')).toBeTruthy();
    expect(screen.getByText('The server reports its stores only to a signed-in caller.')).toBeTruthy();
  });
});
