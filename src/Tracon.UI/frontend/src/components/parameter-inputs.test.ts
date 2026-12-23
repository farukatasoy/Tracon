import { describe, expect, it } from 'vitest';
import { hasMissingRequiredParameter } from './parameter-inputs';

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
