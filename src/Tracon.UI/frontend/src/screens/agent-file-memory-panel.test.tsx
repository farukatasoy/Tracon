import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../test/render';
import { AgentDetailScreen } from './agent-detail';

function detail(enableFileMemory: boolean): unknown {
  return {
    descriptor: {
      name: 'noter',
      origin: 'Database',
      sourceName: 'database',
      version: 1,
      model: { provider: 'echo', model: 'echo-1' },
      toolNames: [],
    },
    definition: {
      name: 'noter',
      instructions: 'Keep notes.',
      instructionsByCulture: {},
      model: { provider: 'echo', model: 'echo-1' },
      toolNames: [],
      skillNames: [],
      extensionNames: [],
      callableAgents: [],
      memory: { enableFileMemory },
      version: 1,
    },
    factoryInstructions: null,
    isEditable: false,
  };
}

/** The listing answers with the files until the erasure ran, then with nothing. */
function memoryRoutes(erasures: string[]): FixtureRoute[] {
  return [
    {
      method: 'DELETE',
      pattern: 'api/agents/:name/file-memory',
      handler: (params) => {
        erasures.push(params.name ?? '');
        return { deletedFiles: 2 };
      },
    },
    {
      method: 'GET',
      pattern: 'api/agents/:name/file-memory',
      handler: () =>
        erasures.length > 0
          ? { agentName: 'noter', files: [], totalFiles: 0, totalBytes: 0 }
          : {
              agentName: 'noter',
              files: [
                { path: 'colour.md', bytes: 28, updatedAt: '2026-12-22T09:00:00Z' },
                { path: 'memories.md', bytes: 24, updatedAt: null },
              ],
              totalFiles: 2,
              totalBytes: 52,
            },
    },
  ];
}

describe('AgentDetailScreen file memory', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('lists the files and erases all of them only after the confirmation', async () => {
    const erasures: string[] = [];
    restoreFetch = installApiMock([fixture('GET', 'api/agents/:name', detail(true)), ...memoryRoutes(erasures)]);
    const user = userEvent.setup();

    renderScreen(<AgentDetailScreen name="noter" meta={testMeta} />);

    await waitFor(() => expect(screen.getAllByTestId('file-memory-file')).toHaveLength(2));
    expect(screen.getByText('colour.md')).toBeTruthy();

    await user.click(screen.getByTestId('file-memory-erase'));
    // The dialog says how many files go, and nothing is sent before it is accepted.
    expect((await screen.findByTestId('confirm-erase-file-memory')).textContent).toContain('2 file(s)');
    expect(erasures).toEqual([]);

    await user.click(screen.getByTestId('confirm-accept'));

    await waitFor(() => expect(screen.queryAllByTestId('file-memory-file')).toHaveLength(0));
    expect(erasures).toEqual(['noter']);
    expect(screen.queryByTestId('file-memory-erase')).toBeNull();
  });

  it('shows no panel for an agent without file memory, and asks for nothing', async () => {
    let listed = 0;
    restoreFetch = installApiMock([
      fixture('GET', 'api/agents/:name', detail(false)),
      { method: 'GET', pattern: 'api/agents/:name/file-memory', handler: () => (listed += 1) && {} },
    ]);

    renderScreen(<AgentDetailScreen name="noter" meta={testMeta} />);

    await screen.findByText('Keep notes.');
    expect(screen.queryByText('File memory')).toBeNull();
    expect(listed).toBe(0);
  });

  it('shows no panel to a caller who cannot administer', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/agents/:name', detail(true))]);

    renderScreen(
      <AgentDetailScreen name="noter" meta={{ ...testMeta, roles: { canRead: true, canOperate: true, canAdminister: false, canAdministerPlatform: false } }} />,
    );

    await screen.findByText('Keep notes.');
    expect(screen.queryByText('File memory')).toBeNull();
  });
});
