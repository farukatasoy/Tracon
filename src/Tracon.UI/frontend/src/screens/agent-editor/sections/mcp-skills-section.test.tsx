import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { baseOverrides, fullDefinition } from '../../../test/agent-editor-helpers';
import { fixture, installApiMock, type FixtureRoute } from '../../../test/api-fixtures';
import { renderScreen, screen, waitFor } from '../../../test/render';
import { AgentEditorScreen } from '../../agent-editor';

let restoreFetch: () => void = () => undefined;
let sent: { mcpSkills?: unknown } | undefined;

afterEach(() => {
  restoreFetch();
});

const current = 'a'.repeat(64);
const older = 'b'.repeat(64);

function open(mcpSkills: unknown[], extra: FixtureRoute[]): void {
  sent = undefined;
  restoreFetch = installApiMock([
    ...extra,
    fixture('GET', 'api/mcp-servers', [{ name: 'wiki' }]),
    fixture('GET', 'api/agents/support', {
      descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
      definition: { ...fullDefinition, mcpSkills },
    }),
    { method: 'PUT', pattern: 'api/agents/:name', handler: (_params, _url, body) => ((sent = body as typeof sent), {}) },
    ...baseOverrides(),
  ]);

  renderScreen(<AgentEditorScreen name="support" />);
}

const listed = [
  fixture('GET', 'api/mcp-servers/wiki/skills', [
    { name: 'refund-policy', description: 'Refunds.', uri: 'skill://refund-policy/SKILL.md', contentSha256: current },
    { name: 'unpinnable', description: 'No digest.', uri: 'skill://unpinnable/SKILL.md', contentSha256: null },
  ]),
];

const nameControl = (): HTMLElement => screen.getByTestId('mcp-skill-name-0');
const pin = (): HTMLInputElement => screen.getByTestId('mcp-skill-pin-0') as HTMLInputElement;

async function save(user: ReturnType<typeof userEvent.setup>): Promise<void> {
  await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
  await user.click(screen.getByTestId('agent-save'));
  await waitFor(() => expect(sent).toBeDefined());
}

describe('the MCP skills section', () => {
  it('picks a published skill and pins its current content', async () => {
    open([{ server: 'wiki', name: '', contentSha256: null }], listed);
    const user = userEvent.setup();

    await screen.findByTestId('mcp-skill-server-0');
    await waitFor(() => expect(nameControl().tagName).toBe('SELECT'));
    await user.selectOptions(nameControl(), 'refund-policy');

    expect(pin().value).toBe(current);
    await save(user);
    expect(sent?.mcpSkills).toStrictEqual([{ server: 'wiki', name: 'refund-policy', contentSha256: current }]);
  });

  it('keeps a stored pin that is older than what the server publishes until the person pins the new one', async () => {
    open([{ server: 'wiki', name: 'refund-policy', contentSha256: older }], listed);
    const user = userEvent.setup();

    await screen.findByTestId('pin-mcp-skill-0');
    expect(pin().value).toBe(older);

    await user.click(screen.getByTestId('pin-mcp-skill-0'));

    expect(pin().value).toBe(current);
    expect(screen.queryByTestId('pin-mcp-skill-0')).toBeNull();
  });

  it('says a skill with no digest is never loaded and pins nothing for it', async () => {
    open([{ server: 'wiki', name: '', contentSha256: null }], listed);
    const user = userEvent.setup();

    await screen.findByTestId('mcp-skill-server-0');
    await waitFor(() => expect(nameControl().tagName).toBe('SELECT'));
    await user.selectOptions(nameControl(), 'unpinnable');

    expect(pin().value).toBe('');
    expect(screen.getByTestId('mcp-skill-no-digest-0')).toBeTruthy();
  });

  // A server that is down must not keep anyone from editing the agent: the name stays a text box.
  it('takes the name as text when the list does not come', async () => {
    open([{ server: 'wiki', name: 'typed', contentSha256: null }], [
      fixture('GET', 'api/mcp-servers/wiki/skills', { title: 'unreachable' }, 502),
    ]);

    await screen.findByTestId('mcp-skills-unlisted');

    expect(nameControl().tagName).toBe('INPUT');
    expect((nameControl() as HTMLInputElement).value).toBe('typed');
  });
});
