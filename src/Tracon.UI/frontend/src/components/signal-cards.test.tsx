import { describe, expect, it } from 'vitest';
import { renderScreen, screen } from '../test/render';
import { ContextNote, Notice } from './signal-cards';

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

describe('Notice', () => {
  it.each([
    [`cut_writer_${'a'.repeat(32)}`, 'Cut off at the output limitWorkflow step cut_writer'],
    ['cut-writer', 'Cut off at the output limitWorkflow step cut-writer'],
  ])('names the workflow step that was cut off: %s', (executorId, expected) => {
    renderScreen(
      <Notice item={{ kind: 'notice', id: 'n', notice: 'truncated', summary: '', payload: { executorId, reason: 'output_limit' } }} />,
    );

    expect(screen.getByTestId('transcript-notice').textContent).toBe(expected);
  });

  it('names no step for the run’s own cut answer', () => {
    renderScreen(<Notice item={{ kind: 'notice', id: 'n', notice: 'truncated', summary: '', payload: { cause: 'output_limit' } }} />);

    expect(screen.getByTestId('transcript-notice').textContent).toBe('Cut off at the output limit');
  });
});
