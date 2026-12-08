import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta } from '../../test/api-fixtures';
import { renderScreen, screen, waitFor, within } from '../../test/render';
import { SkillsScreen } from '../skills';
import { SkillEditorScreen } from './skill-editor';
import { ScriptGrantsPanel } from './script-grants';
import type { AgentSkillDefinition } from '../../lib/server-types';

// The list resolves every name the way a run does, so it carries skills the console
// cannot edit: one registered in code and one read from a skill root on disk.
const NEVER = '0001-01-01T00:00:00+00:00';

function skill(overrides: Partial<AgentSkillDefinition>): AgentSkillDefinition {
  return {
    id: '00000000-0000-0000-0000-000000000001',
    tenantId: 'default',
    name: 'stored-skill',
    description: 'A stored skill.',
    instructions: 'Answer.',
    metadata: {},
    enabled: true,
    version: 2,
    resources: [],
    scripts: [],
    scriptSetHash: 'B'.repeat(64),
    origin: 'Database',
    createdAt: '2026-09-24T00:00:00Z',
    updatedAt: '2026-09-24T00:00:00Z',
    ...overrides,
  };
}

const diskSkill = skill({
  id: '00000000-0000-0000-0000-000000000000',
  tenantId: '',
  name: 'disk-skill',
  description: 'A skill read from disk.',
  version: 1,
  origin: 'Disk',
  scripts: [
    {
      name: 'scripts/hello.sh',
      extension: 'sh',
      content: 'echo DISK-SCRIPT-4b1c',
      parametersSchema: null,
      contentHash: 'D'.repeat(64),
    },
  ],
  scriptSetHash: 'E'.repeat(64),
  createdAt: NEVER,
  updatedAt: NEVER,
});

const codeSkill = skill({ name: 'code-skill', description: 'A skill registered in code.', origin: 'Code', createdAt: NEVER, updatedAt: NEVER });
const storedSkill = skill({});

describe('SkillsScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  function rowOf(name: string): HTMLElement {
    return screen.getByText(name, { selector: 'a' }).closest('tr') as HTMLElement;
  }

  it('shows the source of each skill, a date only for a stored one, and edits only a stored one', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/skills', [diskSkill, codeSkill, storedSkill])]);

    renderScreen(<SkillsScreen meta={testMeta} />);

    await screen.findByText('disk-skill', { selector: 'a' });

    const disk = within(rowOf('disk-skill'));
    expect(disk.getByText('disk')).toBeTruthy();
    expect(disk.getByText('—')).toBeTruthy();
    expect(disk.getByRole('link', { name: 'View' })).toBeTruthy();
    expect(disk.queryByRole('link', { name: 'Edit' })).toBeNull();

    const code = within(rowOf('code-skill'));
    expect(code.getByText('code')).toBeTruthy();
    expect(code.getByText('—')).toBeTruthy();
    expect(code.getByRole('link', { name: 'View' })).toBeTruthy();

    const stored = within(rowOf('stored-skill'));
    expect(stored.getByText('stored')).toBeTruthy();
    expect(stored.queryByText('—')).toBeNull();
    expect(stored.getByRole('link', { name: 'Edit' })).toBeTruthy();
  });

  it('filters the list by source', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/skills', [diskSkill, codeSkill, storedSkill])]);

    const user = userEvent.setup();

    renderScreen(<SkillsScreen meta={testMeta} />);

    await screen.findByText('disk-skill', { selector: 'a' });
    await user.selectOptions(screen.getByLabelText('Source'), 'Disk');

    await waitFor(() => expect(screen.queryByText('stored-skill', { selector: 'a' })).toBeNull());
    expect(screen.getByText('disk-skill', { selector: 'a' })).toBeTruthy();
    expect(screen.queryByText('code-skill', { selector: 'a' })).toBeNull();
  });
});

describe('SkillEditorScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('opens a disk skill read only, says where it comes from and offers no delete', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/skills/:name', diskSkill)]);

    renderScreen(<SkillEditorScreen name="disk-skill" />);

    expect(await screen.findByTestId('skill-disk-notice')).toBeTruthy();
    expect(screen.queryByTestId('skill-code-notice')).toBeNull();
    expect(screen.queryByTestId('skill-delete')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    expect((screen.getByLabelText('Instructions').closest('fieldset') as HTMLFieldSetElement).disabled).toBe(true);
  });

  it('keeps the stored copy delete for a code skill', async () => {
    restoreFetch = installApiMock([fixture('GET', 'api/skills/:name', codeSkill)]);

    renderScreen(<SkillEditorScreen name="code-skill" />);

    expect(await screen.findByTestId('skill-code-notice')).toBeTruthy();
    expect(screen.getByTestId('skill-delete').textContent).toContain('Delete stored copy');
  });
});

describe('ScriptGrantsPanel', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('shows a disk skill’s scripts at review and grants it without a hash', async () => {
    let sent: { expectedContentHash?: string | null } | undefined;

    restoreFetch = installApiMock([
      fixture('GET', 'api/skill-script-grants', []),
      fixture('GET', 'api/skills/:name', diskSkill),
      {
        method: 'POST',
        pattern: 'api/skill-script-grants',
        status: 201,
        handler: (_params, _url, body) => {
          sent = body as { expectedContentHash?: string | null };

          return { id: 'g', tenantId: 'default', skillName: 'disk-skill', contentHash: null, grantedAt: '2026-12-01T00:00:00Z', revokedAt: null };
        },
      },
    ]);

    const user = userEvent.setup();

    renderScreen(<ScriptGrantsPanel meta={testMeta} />);

    await user.type(await screen.findByPlaceholderText('invoice-analysis'), 'disk-skill');
    await user.click(screen.getByRole('button', { name: 'Review content' }));

    expect(await screen.findByText(/read from a skill root on disk/)).toBeTruthy();
    expect(screen.getByText('scripts/hello.sh')).toBeTruthy();
    expect(screen.getByText(/DISK-SCRIPT-4b1c/)).toBeTruthy();
    expect(screen.queryByText(/Read from the database/)).toBeNull();
    expect(screen.queryByText('Content hash:')).toBeNull();

    await user.click(screen.getByRole('button', { name: 'Grant' }));

    await waitFor(() => expect(sent).toBeDefined());
    expect(sent?.expectedContentHash).toBeNull();
  });

  it('reads an active grant for a disk skill as disk only, not stale', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/skill-script-grants', [
        { id: 'g', tenantId: 'default', skillName: 'disk-skill', scriptName: null, contentHash: null, grantedAt: '2026-12-01T00:00:00Z', revokedAt: null },
      ]),
      fixture('GET', 'api/skills/:name', diskSkill),
    ]);

    renderScreen(<ScriptGrantsPanel meta={testMeta} />);

    expect(await screen.findByText('disk only')).toBeTruthy();
    expect(screen.queryByText('stale')).toBeNull();
  });
});
