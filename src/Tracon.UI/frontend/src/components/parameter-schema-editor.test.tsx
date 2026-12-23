import userEvent from '@testing-library/user-event';
import type { AgentParameter } from '@tracon/client';
import { useState, type ReactElement } from 'react';
import { describe, expect, it } from 'vitest';
import { fireEvent, renderScreen, screen } from '../test/render';
import { ParameterSchemaEditor } from './parameter-schema-editor';

/** Holds the list the way a form does and keeps the last one the editor handed back. */
function open(initial: AgentParameter[]): { last: () => AgentParameter[] } {
  let current = initial;

  function Host(): ReactElement {
    const [parameters, setParameters] = useState(initial);

    return (
      <ParameterSchemaEditor
        parameters={parameters}
        onChange={(next) => {
          current = next;
          setParameters(next);
        }}
      />
    );
  }

  renderScreen(<Host />);

  return { last: () => current };
}

const hasDefault = (index: number): HTMLInputElement => screen.getByTestId(`parameter-has-default-${index}`) as HTMLInputElement;

describe('ParameterSchemaEditor', () => {
  // An empty string is a default: a run that does not supply the value gets empty text. No default is
  // another thing: a required parameter then stops the run. The row tells the two apart with a box.
  it('shows an empty default as a default and no default as none', () => {
    open([
      { name: 'empty', kind: 'Text', required: false, defaultValue: '' },
      { name: 'absent', kind: 'Text', required: false, defaultValue: null },
      { name: 'omitted', kind: 'Text', required: false },
    ]);

    expect(hasDefault(0).checked).toBe(true);
    expect((screen.getByTestId('parameter-default-0') as HTMLInputElement).value).toBe('');
    expect(hasDefault(1).checked).toBe(false);
    expect(screen.queryByTestId('parameter-default-1')).toBeNull();
    expect(hasDefault(2).checked).toBe(false);
  });

  it('sends an empty default when the box is ticked and none when it is cleared', async () => {
    const editor = open([{ name: 'tone', kind: 'Text', required: true, defaultValue: null }]);
    const user = userEvent.setup();

    await user.click(hasDefault(0));
    expect(editor.last()[0]!.defaultValue).toBe('');

    await user.type(screen.getByTestId('parameter-default-0'), 'warm');
    expect(editor.last()[0]!.defaultValue).toBe('warm');

    await user.clear(screen.getByTestId('parameter-default-0'));
    expect(editor.last()[0]!.defaultValue).toBe('');

    await user.click(hasDefault(0));
    expect(editor.last()[0]!.defaultValue).toBeNull();
  });

  it('offers true and false as the default of a boolean, starting at false, and keeps a stored word', async () => {
    const editor = open([
      { name: 'urgent', kind: 'Boolean', required: false, defaultValue: null },
      { name: 'odd', kind: 'Boolean', required: false, defaultValue: 'yes' },
    ]);
    const user = userEvent.setup();

    expect((screen.getByTestId('parameter-default-1') as HTMLSelectElement).value).toBe('yes');

    await user.click(hasDefault(0));
    expect(editor.last()[0]!.defaultValue).toBe('false');

    await user.selectOptions(screen.getByTestId('parameter-default-0'), 'true');
    expect(editor.last()[0]!.defaultValue).toBe('true');
    expect(editor.last()[1]!.defaultValue).toBe('yes');
  });

  it('adds a text parameter with no default and removes a row', async () => {
    const editor = open([]);
    const user = userEvent.setup();

    await user.click(screen.getByTestId('add-parameter'));
    expect(editor.last()).toEqual([{ name: '', kind: 'Text', required: false, defaultValue: null, description: null }]);

    await user.type(screen.getByTestId('parameter-name-0'), 'customer');
    await user.selectOptions(screen.getByTestId('parameter-kind-0'), 'Number');
    await user.click(screen.getByTestId('parameter-required-0'));
    await user.type(screen.getByTestId('parameter-description-0'), 'Who');
    expect(editor.last()).toEqual([
      { name: 'customer', kind: 'Number', required: true, defaultValue: null, description: 'Who' },
    ]);

    await user.click(screen.getByTestId('remove-parameter-0'));
    expect(editor.last()).toEqual([]);
  });

  it('keeps a description that is cleared as none', async () => {
    const editor = open([{ name: 'tone', kind: 'Text', required: false, description: 'Voice' }]);

    fireEvent.change(screen.getByTestId('parameter-description-0'), { target: { value: '' } });

    expect(editor.last()[0]!.description).toBeNull();
  });

  it('marks an empty name and a name used twice on the row', async () => {
    open([
      { name: 'tone', kind: 'Text', required: false },
      { name: 'tone', kind: 'Text', required: false },
      { name: '  ', kind: 'Text', required: false },
      { name: 'Tone', kind: 'Text', required: false },
    ]);

    expect(screen.getByTestId('parameter-name-0').getAttribute('aria-invalid')).toBe('true');
    expect(screen.getByTestId('parameter-name-1').getAttribute('aria-invalid')).toBe('true');
    expect(screen.getByTestId('parameter-name-2').getAttribute('aria-invalid')).toBe('true');
    // Names are case sensitive on the server, so these two are not the same.
    expect(screen.getByTestId('parameter-name-3').getAttribute('aria-invalid')).toBeNull();
    expect(screen.getAllByText('Another parameter has this name.')).toHaveLength(2);
    expect(screen.getByText('A parameter needs a name.')).toBeTruthy();
  });
});
