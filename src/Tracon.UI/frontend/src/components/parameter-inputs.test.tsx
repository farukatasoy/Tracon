import { useState, type ReactNode } from 'react';
import type { AgentParameter } from '@tracon/client';
import { describe, expect, it } from 'vitest';
import { fireEvent, renderScreen, screen } from '../test/render';
import { hasMissingRequiredParameter, ParameterInputs } from './parameter-inputs';

describe('hasMissingRequiredParameter', () => {
  const required = { name: 'who', kind: 'Text', required: true } as const;

  it('blocks a required value that has no default until the person types one', () => {
    expect(hasMissingRequiredParameter([required], {})).toBe(true);
    expect(hasMissingRequiredParameter([{ ...required, defaultValue: null }], { who: '  ' })).toBe(true);
    expect(hasMissingRequiredParameter([required], { who: 'Ada' })).toBe(false);
  });

  // An empty string is a default: the server sends empty text, so the run can start without a typed value.
  it('does not block a required parameter whose default is empty or set', () => {
    expect(hasMissingRequiredParameter([{ ...required, defaultValue: '' }], {})).toBe(false);
    expect(hasMissingRequiredParameter([{ ...required, defaultValue: 'x' }], {})).toBe(false);
    expect(hasMissingRequiredParameter([{ ...required, required: false }], {})).toBe(false);
  });
});

describe('a Boolean parameter', () => {
  let values: Record<string, string> = {};

  function Host({ parameter }: { parameter: AgentParameter }): ReactNode {
    const [current, setCurrent] = useState<Record<string, string>>({});
    values = current;

    return <ParameterInputs schema={[parameter]} values={current} onChange={setCurrent} title="Values" testId="values" />;
  }

  const boolean = (rest: Partial<AgentParameter>): AgentParameter => ({ name: 'urgent', kind: 'Boolean', ...rest });
  const control = (): HTMLInputElement | HTMLSelectElement => screen.getByLabelText(/^urgent/);
  const shown = (): string | undefined => {
    const select = control() as HTMLSelectElement;

    return select.options[select.selectedIndex]?.text;
  };

  // An unticked box says `false`, and the run would be blocked because nothing was sent.
  it('that is required and has no default shows that nothing is chosen, and takes `false` as a value', () => {
    const parameter = boolean({ required: true, defaultValue: null });
    renderScreen(<Host parameter={parameter} />);

    expect(control().tagName).toBe('SELECT');
    expect(shown()).toBe('Choose true or false');
    expect(hasMissingRequiredParameter([parameter], values)).toBe(true);

    fireEvent.change(control(), { target: { value: 'false' } });
    expect(values).toEqual({ urgent: 'false' });
    expect(shown()).toBe('false');
    expect(hasMissingRequiredParameter([parameter], values)).toBe(false);

    // Back to no choice sends no value, not an empty one.
    fireEvent.change(control(), { target: { value: '' } });
    expect(values).toEqual({});
    expect(hasMissingRequiredParameter([parameter], values)).toBe(true);
  });

  it('that is optional and has no default says it is not set', () => {
    renderScreen(<Host parameter={boolean({ required: false, defaultValue: null })} />);

    expect(control().tagName).toBe('SELECT');
    expect(shown()).toBe('Not set');
  });

  // The default goes to the model as it is written, so a box that is not ticked would hide it.
  it('whose default is another word shows that word', () => {
    renderScreen(<Host parameter={boolean({ defaultValue: 'True' })} />);

    expect(shown()).toBe('True');

    fireEvent.change(control(), { target: { value: 'false' } });
    expect(values).toEqual({ urgent: 'false' });
  });

  it.each([
    ['true', true],
    ['false', false],
  ])('with the default %s stays a box that shows it', (defaultValue, checked) => {
    renderScreen(<Host parameter={boolean({ required: true, defaultValue })} />);

    const box = control() as HTMLInputElement;
    expect(box.type).toBe('checkbox');
    expect(box.checked).toBe(checked);

    fireEvent.click(box);
    expect(values).toEqual({ urgent: String(!checked) });
  });
});
