import { describe, expect, it } from 'vitest';

/**
 * A browser compiles the `pattern` attribute with the `v` flag, and a pattern it cannot compile is ignored without a
 * word: the field accepts anything and only the server refuses it. A `-` at the end of a character class is such a
 * syntax error under `v` unless it is escaped.
 *
 * Every screen is read as text through Vite (the console has no Node types for `node:fs`), so a new `pattern` is
 * checked without being listed here.
 */
const sources = import.meta.glob<string>(['../**/*.tsx', '!../**/*.test.tsx'], {
  query: '?raw',
  import: 'default',
  eager: true,
});

const PATTERN_ATTRIBUTE = /\bpattern=(?:"([^"]*)"|(\{[^}]*\}))/g;

const patterns = Object.entries(sources).flatMap(([file, text]) =>
  [...text.matchAll(PATTERN_ATTRIBUTE)].map((match) => ({ file, literal: match[1], expression: match[2] })),
);

describe('form patterns', () => {
  it('finds the fields that carry one', () => {
    // A glob or an expression that stops matching would leave the next test with nothing to check.
    expect(patterns.length).toBeGreaterThanOrEqual(5);
  });

  it.each(patterns)('compiles with the v flag: the field in $file ($literal)', ({ literal }) => {
    // An attribute given as an expression cannot be checked from the source: write it as a string.
    expect(literal).toBeDefined();
    expect(() => new RegExp(literal ?? '', 'v')).not.toThrow();
  });
});
