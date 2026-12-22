import userEvent from '@testing-library/user-event';
import { useState, type ReactNode } from 'react';
import { describe, expect, it } from 'vitest';
import { renderScreen, screen } from '../test/render';
import {
  HeaderEditor,
  headerDraft,
  headerDraftProblem,
  headerFields,
  keptHeaderNames,
  type StoredHeaders,
} from './header-editor';

/** A record the way a read returns it: plain values masked, configuration key names as stored. */
const stored: StoredHeaders = {
  headers: { 'X-Team': '***', 'X-Trace': '***' },
  headerConfigurationKeys: { 'X-Api-Key': 'Tracon:McpSecrets:SearchKey' },
};

const nothing: StoredHeaders = { headers: {}, headerConfigurationKeys: {} };

/** The editor plus what a form would send for it, so a test drives the controls and reads the request. */
function Harness({ record, oauth = false }: { record: StoredHeaders; oauth?: boolean }): ReactNode {
  const [draft, setDraft] = useState(() => headerDraft(record));

  return (
    <>
      <HeaderEditor draft={draft} onChange={setDraft} stored={record} oauth={oauth} />
      <output data-testid="fields">{JSON.stringify(headerFields(draft, record, oauth))}</output>
      <output data-testid="problem">{headerDraftProblem(draft, oauth) ?? 'none'}</output>
    </>
  );
}

function fields(): unknown {
  return JSON.parse(screen.getByTestId('fields').textContent ?? '');
}

function problem(): string | null {
  return screen.getByTestId('problem').textContent;
}

function inputValues(label: string): string[] {
  return screen.queryAllByRole('textbox', { name: label }).map((input) => (input as HTMLInputElement).value);
}

describe('the stored plain headers', () => {
  // A read masks every plain value and the server refuses the mask back. The editor shows names only, and an
  // untouched map is not sent, which the server reads as "keep it".
  it('shows their names, never a value, and sends neither map when nothing was touched', () => {
    renderScreen(<Harness record={stored} />);

    expect(screen.getByText('X-Team')).toBeDefined();
    expect(screen.getByText('X-Trace')).toBeDefined();
    expect(document.body.innerHTML).not.toContain('***');
    expect(fields()).toStrictEqual({});
    expect(problem()).toBe('none');
  });

  it('are re-entered as a whole: the rows carry the names and no value', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={stored} />);

    await user.click(screen.getByTestId('header-plain-rewrite'));

    expect(inputValues('Header value')).toStrictEqual(['', '']);
    expect(document.body.innerHTML).not.toContain('***');
    // Saving now would replace two stored values with nothing, so the forms keep Save off.
    expect(problem()).toBe('incomplete');

    const values = screen.getAllByRole('textbox', { name: 'Header value' });

    await user.type(values[0]!, 'orders');
    await user.type(values[1]!, 'on');

    expect(problem()).toBe('none');
    expect(fields()).toStrictEqual({ headers: { 'X-Team': 'orders', 'X-Trace': 'on' } });
  });

  it('stay untouched when the rewrite is given up', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={stored} />);

    await user.click(screen.getByTestId('header-plain-rewrite'));
    await user.type(screen.getAllByRole('textbox', { name: 'Header value' })[0]!, 'orders');
    await user.click(screen.getByTestId('header-plain-keep'));

    expect(fields()).toStrictEqual({});
    expect(problem()).toBe('none');
  });

  it('are removed by rewriting them with no row', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={stored} />);

    await user.click(screen.getByTestId('header-plain-rewrite'));
    await user.click(screen.getByRole('button', { name: 'Remove header X-Team' }));
    await user.click(screen.getByRole('button', { name: 'Remove header X-Trace' }));

    expect(fields()).toStrictEqual({ headers: {} });
  });

  it('refuses the mask typed as a value', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={nothing} />);

    await user.click(screen.getByTestId('header-plain-add'));
    await user.type(screen.getByRole('textbox', { name: 'Header name' }), 'X-Team');
    await user.type(screen.getByRole('textbox', { name: 'Header value' }), '***');

    expect(problem()).toBe('mask');
  });

  it('are not sent for a record that has none until a row is filled', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={nothing} />);

    await user.click(screen.getByTestId('header-plain-add'));
    expect(fields()).toStrictEqual({});

    await user.type(screen.getByRole('textbox', { name: 'Header name' }), 'X-Team');
    await user.type(screen.getByRole('textbox', { name: 'Header value' }), 'orders');

    expect(fields()).toStrictEqual({ headers: { 'X-Team': 'orders' } });
  });
});

describe('the headers read from configuration', () => {
  it('are edited row by row and sent as a whole map once changed', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={stored} />);

    await user.click(screen.getByTestId('header-key-add'));

    const names = screen.getAllByRole('textbox', { name: 'Header name' });
    const keys = screen.getAllByRole('textbox', { name: 'Configuration key name' });

    await user.type(names[1]!, 'Authorization');
    await user.type(keys[1]!, 'Tracon:McpSecrets:Token');

    expect(fields()).toStrictEqual({
      headerConfigurationKeys: {
        'X-Api-Key': 'Tracon:McpSecrets:SearchKey',
        Authorization: 'Tracon:McpSecrets:Token',
      },
    });
  });

  it('are not sent when a change is undone', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={stored} />);

    const key = screen.getByRole('textbox', { name: 'Configuration key name' });

    await user.type(key, 'x');
    await user.type(key, '{Backspace}');

    expect(fields()).toStrictEqual({});
  });

  it('are removed by removing every row', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={stored} />);

    await user.click(screen.getByRole('button', { name: 'Remove header X-Api-Key' }));

    expect(fields()).toStrictEqual({ headerConfigurationKeys: {} });
  });

  it('refuse a half-filled row and a name written twice', async () => {
    const user = userEvent.setup();

    renderScreen(<Harness record={stored} />);

    await user.click(screen.getByTestId('header-key-add'));
    await user.type(screen.getAllByRole('textbox', { name: 'Header name' })[1]!, 'x-api-key');
    expect(problem()).toBe('incomplete');

    await user.type(screen.getAllByRole('textbox', { name: 'Configuration key name' })[1]!, 'Tracon:McpSecrets:B');
    expect(problem()).toBe('duplicate');
  });

  // OAuth writes the Authorization header itself and the server refuses both. The row is left in the draft, so
  // switching OAuth off again before saving does not lose it.
  it('leave Authorization out while OAuth is on', () => {
    const record: StoredHeaders = {
      headers: {},
      headerConfigurationKeys: {
        authorization: 'Tracon:McpSecrets:Token',
        'X-Api-Key': 'Tracon:McpSecrets:SearchKey',
      },
    };

    renderScreen(<Harness record={record} oauth />);

    expect(fields()).toStrictEqual({ headerConfigurationKeys: { 'X-Api-Key': 'Tracon:McpSecrets:SearchKey' } });
    expect(screen.getByRole('textbox', { name: 'Configuration key name', description: /OAuth/ })).toBeDefined();
  });
});

describe('the headers that follow a record to another host', () => {
  it('are the untouched plain headers and the unchanged configuration key entries', () => {
    const draft = headerDraft(stored);

    expect(keptHeaderNames(draft, stored)).toStrictEqual(['X-Team', 'X-Trace', 'X-Api-Key']);
  });

  it('are not the ones entered again or removed', () => {
    const draft = {
      keys: [{ name: 'X-Api-Key', value: 'Tracon:McpSecrets:Other' }],
      plain: [{ name: 'X-Team', value: 'orders' }],
    };

    expect(keptHeaderNames(draft, stored)).toStrictEqual([]);
  });
});
