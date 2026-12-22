import { describe, expect, it } from 'vitest';
import { renderScreen, screen } from '../test/render';
import { ContextNote } from './signal-cards';

describe('ContextNote', () => {
  it.each([
    [1, 'The model saw 1 message · from the conversation history: 1'],
    [3, 'The model saw 3 messages · from the conversation history: 3'],
  ])('counts %i with the right form', (count, expected) => {
    renderScreen(
      <ContextNote item={{ kind: 'context', id: 'c', sources: [{ type: 'ChatHistory', id: null, count }], summary: '' }} />,
    );

    expect(screen.getByTestId('context-note').textContent).toBe(expected);
  });
});
