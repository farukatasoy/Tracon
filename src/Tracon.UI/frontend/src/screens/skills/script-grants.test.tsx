import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, testMeta } from '../../test/api-fixtures';
import { fireEvent, renderScreen, screen, waitFor } from '../../test/render';
import { fromLocalInput, toLocalInput } from '../../lib/run-filters';
import { absoluteTime } from '../../lib/format';
import { ScriptGrantsPanel } from './script-grants';

const skill = {
  id: '00000000-0000-0000-0000-000000000001',
  tenantId: 'default',
  name: 'invoices',
  description: 'A stored skill.',
  instructions: 'Answer.',
  metadata: {},
  enabled: true,
  version: 1,
  resources: [],
  scripts: [{ name: 'total', extension: 'py', content: 'print(1)', parametersSchema: null, contentHash: 'A'.repeat(64) }],
  scriptSetHash: 'B'.repeat(64),
  origin: 'Database',
  createdAt: '2026-12-01T00:00:00Z',
  updatedAt: '2026-12-01T00:00:00Z',
};

const DAY = 86_400_000;

/** A `datetime-local` value `days` away from now, in the zone the test runs in. */
function localIn(days: number): string {
  return toLocalInput(new Date(Date.now() + days * DAY).toISOString());
}

async function reviewSkill() {
  const user = userEvent.setup();

  renderScreen(<ScriptGrantsPanel meta={testMeta} />);
  await user.type(await screen.findByPlaceholderText('invoice-analysis'), 'invoices');
  await user.click(screen.getByRole('button', { name: 'Review content' }));
  await screen.findByRole('button', { name: 'Grant' });

  return user;
}

describe('ScriptGrantsPanel expiry', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  function mock(grants: unknown[] = []): { sent: unknown[] } {
    const state = { sent: [] as unknown[] };
    restoreFetch = installApiMock([
      fixture('GET', 'api/skill-script-grants', grants),
      fixture('GET', 'api/skills/:name', skill),
      {
        method: 'POST',
        pattern: 'api/skill-script-grants',
        status: 201,
        handler: (_params, _url, body) => {
          state.sent.push(body);

          return { id: 'g', tenantId: 'default', skillName: 'invoices', contentHash: 'B', grantedAt: '2026-12-01T00:00:00Z', revokedAt: null };
        },
      },
    ]);

    return state;
  }

  it('grants without an expiry when the field stays empty', async () => {
    const state = mock();
    const user = await reviewSkill();

    await user.click(screen.getByRole('button', { name: 'Grant' }));

    await waitFor(() => expect(state.sent).toHaveLength(1));
    expect((state.sent[0] as { expiresAt?: string | null }).expiresAt ?? null).toBeNull();
  });

  it('sends no expiry that is not in the future', async () => {
    const state = mock();
    const user = await reviewSkill();
    const field = screen.getByLabelText(/^Expires/);

    fireEvent.change(field, { target: { value: localIn(-1) } });

    expect(await screen.findByText('The expiry must be in the future.')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Grant' }) as HTMLButtonElement).disabled).toBe(true);
    await user.click(screen.getByRole('button', { name: 'Grant' }));
    expect(state.sent).toEqual([]);
  });

  it('sends a future expiry as the instant the field names', async () => {
    const state = mock();
    const user = await reviewSkill();
    const value = localIn(2);

    fireEvent.change(screen.getByLabelText(/^Expires/), { target: { value } });
    await user.click(screen.getByRole('button', { name: 'Grant' }));

    await waitFor(() => expect(state.sent).toHaveLength(1));
    expect((state.sent[0] as { expiresAt?: string }).expiresAt).toBe(fromLocalInput(value));
  });

  it('lists a grant with its expiry and marks one that has passed', async () => {
    const future = new Date(Date.now() + 3 * DAY).toISOString();
    const past = new Date(Date.now() - DAY).toISOString();
    const grant = (id: string, skillName: string, expiresAt: string | null) => ({
      id,
      tenantId: 'default',
      skillName,
      scriptName: null,
      contentHash: 'B'.repeat(64),
      grantedAt: '2026-12-01T00:00:00Z',
      expiresAt,
      revokedAt: null,
    });
    mock([grant('g-1', 'invoices', future), grant('g-2', 'old', past), grant('g-3', 'forever', null)]);

    renderScreen(<ScriptGrantsPanel meta={testMeta} />);

    const rowOf = (name: string) => screen.getByRole('cell', { name }).closest('tr') as HTMLElement;
    await screen.findByRole('cell', { name: 'old' });

    expect(rowOf('invoices').textContent).toContain(absoluteTime(future));
    expect(rowOf('old').textContent).toContain('expired');
    expect(rowOf('forever').textContent).toContain('never');
  });
});
