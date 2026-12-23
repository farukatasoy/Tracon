import { describe, expect, it } from 'vitest';
import {
  applyApprovalPresentations,
  applyLoopIteration,
  applySignal,
  applyToolInputs,
  emptyTranscript,
  foldMessages,
  foldRunEvents,
  foldUpdate,
  inputFields,
} from './transcript';
import type { ChatMessage } from '@tracon/client';
import type { RunEvent } from './run-event';

/**
 * `foldMessages` deliberately reads `ChatMessage.contents` through a
 * shape-sniffing fallback, not the generated `AiContent` discriminated union
 * (see the `ChatContent` comment in transcript.ts) — these fixtures build the
 * loose wire shape that fallback is FOR, then cross the boundary with the
 * same cast `foldMessages` itself uses internally.
 */
interface LooseChatMessage {
  role: string;
  contents: Array<Record<string, unknown>>;
}

const event = (partial: Partial<RunEvent> & Pick<RunEvent, 'type' | 'sequence'>): RunEvent => ({
  runId: 'run-1',
  timestamp: '2026-08-02T10:00:00Z',
  ...partial,
});

describe('foldUpdate', () => {
  it('appends streamed text into one block', () => {
    let state = emptyTranscript;

    state = foldUpdate(state, { contents: [{ $type: 'text', text: 'Hel' }] });
    state = foldUpdate(state, { contents: [{ $type: 'text', text: 'lo' }] });

    expect(state.items).toEqual([{ kind: 'text', id: 'text-0', text: 'Hello' }]);
  });

  it('returns a new state object so React re-renders', () => {
    const before = emptyTranscript;
    const after = foldUpdate(before, { contents: [{ $type: 'text', text: 'x' }] });

    expect(after).not.toBe(before);
    expect(before.items).toHaveLength(0);
  });

  it('opens a tool card on a call and completes it on the result', () => {
    let state = emptyTranscript;

    state = foldUpdate(state, {
      contents: [{ $type: 'functionCall', callId: 'c1', name: 'get_order_status', arguments: { orderId: 'ORD-7' } }],
    });

    expect(state.items[0]).toMatchObject({ kind: 'tool', name: 'get_order_status', state: 'running' });

    state = foldUpdate(state, {
      contents: [{ $type: 'functionResult', callId: 'c1', result: 'shipped' }],
    });

    expect(state.items[0]).toMatchObject({ kind: 'tool', state: 'ok', result: 'shipped' });
  });

  it('marks a tool card as failed when the result carries an exception', () => {
    let state = emptyTranscript;

    state = foldUpdate(state, { contents: [{ $type: 'functionCall', callId: 'c1', name: 't' }] });
    state = foldUpdate(state, { contents: [{ $type: 'functionResult', callId: 'c1', exception: 'boom' }] });

    expect(state.items[0]).toMatchObject({ kind: 'tool', state: 'failed', error: 'boom' });
  });

  it('classifies by shape when the discriminator is unknown', () => {
    // MAF has renamed discriminators between releases. Falling back to the
    // shape keeps a rename from silently blanking the transcript.
    let state = emptyTranscript;

    state = foldUpdate(state, { contents: [{ $type: 'somethingNew', callId: 'c9', name: 'tool_x' }] });

    expect(state.items[0]).toMatchObject({ kind: 'tool', name: 'tool_x', callId: 'c9' });
  });

  it('collects usage details', () => {
    const state = foldUpdate(emptyTranscript, {
      contents: [{ $type: 'usage', details: { inputTokenCount: 12, outputTokenCount: 5, totalTokenCount: 17 } }],
    });

    expect(state.usage).toEqual({ inputTokens: 12, outputTokens: 5, totalTokens: 17 });
  });

  it('keeps text blocks separate across a tool call', () => {
    let state = emptyTranscript;

    state = foldUpdate(state, { contents: [{ $type: 'text', text: 'before' }] });
    state = foldUpdate(state, { contents: [{ $type: 'functionCall', callId: 'c1', name: 't' }] });
    state = foldUpdate(state, { contents: [{ $type: 'text', text: 'after' }] });

    expect(state.items.map((item) => item.kind)).toEqual(['text', 'tool', 'text']);
  });
});

describe('foldRunEvents', () => {
  it('joins deltas and ignores the duplicate completion', () => {
    const state = foldRunEvents([
      event({ type: 'RunStarted', sequence: 0 }),
      event({ type: 'MessageDelta', sequence: 1, text: 'Ank' }),
      event({ type: 'MessageDelta', sequence: 2, text: 'ara' }),
      event({ type: 'MessageCompleted', sequence: 3, text: 'Ankara' }),
      event({ type: 'RunCompleted', sequence: 4 }),
    ]);

    expect(state.items).toEqual([{ kind: 'text', id: 'text-0', text: 'Ankara' }]);
  });

  it('uses the completion when no deltas arrived', () => {
    // A non-streaming run produces the completion event alone.
    const state = foldRunEvents([
      event({ type: 'RunStarted', sequence: 0 }),
      event({ type: 'MessageCompleted', sequence: 1, text: 'whole answer' }),
    ]);

    expect(state.items).toEqual([{ kind: 'text', id: 'text-0', text: 'whole answer' }]);
  });

  it('pairs tool events by call id', () => {
    const state = foldRunEvents([
      event({ type: 'ToolInvoking', sequence: 1, toolCallId: 'a', toolName: 'first', payload: 'x=1' }),
      event({ type: 'ToolInvoking', sequence: 2, toolCallId: 'b', toolName: 'second', payload: 'y=2' }),
      event({ type: 'ToolInvoked', sequence: 3, toolCallId: 'a', payload: 'done a' }),
    ]);

    expect(state.items[0]).toMatchObject({ name: 'first', state: 'ok', result: 'done a' });
    expect(state.items[1]).toMatchObject({ name: 'second', state: 'running' });
  });

  it('records a failed tool call', () => {
    const state = foldRunEvents([
      event({ type: 'ToolInvoking', sequence: 1, toolCallId: 'a', toolName: 'first' }),
      event({ type: 'ToolFailed', sequence: 2, toolCallId: 'a', text: 'timed out' }),
    ]);

    expect(state.items[0]).toMatchObject({ state: 'failed', error: 'timed out' });
  });

  it('surfaces a failed run as an error block', () => {
    const state = foldRunEvents([
      event({ type: 'RunStarted', sequence: 0 }),
      event({ type: 'RunFailed', sequence: 1, text: 'model unavailable' }),
    ]);

    expect(state.items).toEqual([{ kind: 'error', id: 'error-1', message: 'model unavailable' }]);
  });
});

describe('foldMessages', () => {
  it('folds a plain user/assistant exchange one item per message', () => {
    const messages: LooseChatMessage[] = [
      { role: 'user', contents: [{ $type: 'text', text: 'Hello' }] },
      { role: 'assistant', contents: [{ $type: 'text', text: 'Hi there' }] },
    ];

    const folds = foldMessages(messages as unknown as ChatMessage[]);

    expect(folds).toHaveLength(2);
    expect(folds[0]?.items).toEqual([{ kind: 'text', id: 'text-0', text: 'Hello' }]);
    // A fresh item, not merged into the previous message's — `id` counts from
    // the shared accumulator, so the second message's own item is "text-1".
    expect(folds[1]?.items).toEqual([{ kind: 'text', id: 'text-1', text: 'Hi there' }]);
  });

  it('completes a tool call whose result arrives in the NEXT message', () => {
    // MAF splits a call and its result across two separate ChatMessages
    // (assistant/functionCall, then tool/functionResult) — folding each
    // message on its own (the pre-fix `foldMessage`) left the call stuck
    // 'running' forever, since the result had nowhere to apply.
    const messages: LooseChatMessage[] = [
      { role: 'user', contents: [{ $type: 'text', text: 'Where is my order?' }] },
      {
        role: 'assistant',
        contents: [{ $type: 'functionCall', callId: 'c1', name: 'get_order_status', arguments: { orderId: 'ORD-1001' } }],
      },
      { role: 'tool', contents: [{ $type: 'functionResult', callId: 'c1', result: 'shipped' }] },
      { role: 'assistant', contents: [{ $type: 'text', text: 'Your order shipped.' }] },
    ];

    const folds = foldMessages(messages as unknown as ChatMessage[]);

    expect(folds).toHaveLength(4);
    // The call's own message now shows the completed card, result included.
    expect(folds[1]?.items).toEqual([
      {
        kind: 'tool',
        id: 'tool-c1',
        callId: 'c1',
        name: 'get_order_status',
        args: JSON.stringify({ orderId: 'ORD-1001' }, null, 2),
        result: 'shipped',
        error: null,
        state: 'ok',
      },
    ]);
    // The result message mutated that same item in place; it adds nothing of
    // its own (the screen falls back to "no content" for this row, same as
    // it always has — the result text is no longer invisible, just attached
    // to the call instead).
    expect(folds[2]?.items).toEqual([]);
  });

  it('leaves an unmatched result inert rather than crashing', () => {
    const messages: LooseChatMessage[] = [
      { role: 'tool', contents: [{ $type: 'functionResult', callId: 'no-such-call', result: 'x' }] },
    ];

    expect(foldMessages(messages as unknown as ChatMessage[])[0]?.items).toEqual([]);
  });

  it('returns one state per message even for an empty message list', () => {
    expect(foldMessages([])).toEqual([]);
  });

  describe('approvals in a recorded history', () => {
    const request = {
      $type: 'toolApprovalRequest',
      requestId: 'req-1',
      toolCall: { $type: 'functionCall', callId: 'c1', name: 'cancel_order', arguments: { orderId: 'ORD-7' } },
    };
    const answer = (approved: boolean) => ({
      $type: 'toolApprovalResponse',
      requestId: 'req-1',
      approved,
      toolCall: { $type: 'functionCall', callId: 'c1', name: 'cancel_order', arguments: { orderId: 'ORD-7' } },
    });

    const approvalItems = (folds: ReturnType<typeof foldMessages>) =>
      folds.flatMap((fold) => fold.items).filter((item) => item.kind === 'approval');

    it('shows a request and its answer as one card that carries the decision', () => {
      // The answer carries the same requestId and toolCall as the request, so a reader that goes by shape
      // alone sees a second request.
      const messages: LooseChatMessage[] = [
        { role: 'assistant', contents: [request] },
        { role: 'user', contents: [answer(true)] },
      ];

      const items = approvalItems(foldMessages(messages as unknown as ChatMessage[]));

      expect(items).toHaveLength(1);
      expect(items[0]).toMatchObject({ requestId: 'req-1', decided: 'approved' });
    });

    it('shows a rejection as rejected', () => {
      const messages: LooseChatMessage[] = [
        { role: 'assistant', contents: [request] },
        { role: 'user', contents: [answer(false)] },
      ];

      expect(approvalItems(foldMessages(messages as unknown as ChatMessage[]))[0]).toMatchObject({ decided: 'rejected' });
    });

    it('marks a request answered when the session says it no longer waits, though the history holds no answer', () => {
      // The answer was applied and the run ended before the session kept it, so the stored history holds the
      // request alone; the session reports which requests still wait.
      const messages: LooseChatMessage[] = [{ role: 'assistant', contents: [request] }];

      const folds = foldMessages(messages as unknown as ChatMessage[], []);

      expect(approvalItems(folds)[0]).toMatchObject({ requestId: 'req-1', decided: 'answered' });
    });

    it('keeps a request that still waits as waiting', () => {
      const messages: LooseChatMessage[] = [{ role: 'assistant', contents: [request] }];

      expect(approvalItems(foldMessages(messages as unknown as ChatMessage[], ['req-1']))[0]).toMatchObject({ decided: null });
    });

    it('leaves a request as it was when the session reports nothing', () => {
      const messages: LooseChatMessage[] = [{ role: 'assistant', contents: [request] }];

      expect(approvalItems(foldMessages(messages as unknown as ChatMessage[]))[0]).toMatchObject({ decided: null });
      expect(approvalItems(foldMessages(messages as unknown as ChatMessage[], null))[0]).toMatchObject({ decided: null });
    });
  });
});

describe('approval presentation', () => {
  it('starts every approval card with no presentation, filled in only once the frame arrives', () => {
    const state = foldUpdate(emptyTranscript, {
      contents: [{ requestId: 'req-1', toolCall: { name: 'delete_skill', arguments: { skillId: 'x' } } }],
    });

    expect(state.items).toEqual([
      {
        kind: 'approval',
        id: 'approval-req-1',
        requestId: 'req-1',
        name: 'delete_skill',
        args: JSON.stringify({ skillId: 'x' }, null, 2),
        decided: null,
        entityType: null,
        entityId: null,
        entityName: null,
        message: null,
      },
    ]);
  });

  it('fills in the matching approval card by requestId', () => {
    const before = foldUpdate(emptyTranscript, {
      contents: [{ requestId: 'req-1', toolCall: { name: 'delete_skill' } }],
    });

    const after = applyApprovalPresentations(before, [
      {
        requestId: 'req-1',
        toolName: 'delete_skill',
        entityType: 'skill',
        entityId: '8f14e45f-ceea-467e-adc9-15476f4f0f47',
        entityName: 'Refund Policy',
        message: null,
      },
    ]);

    expect(after.items[0]).toMatchObject({
      entityType: 'skill',
      entityId: '8f14e45f-ceea-467e-adc9-15476f4f0f47',
      entityName: 'Refund Policy',
    });
  });

  it('leaves every other item, and an unmatched request, untouched', () => {
    const before = foldUpdate(emptyTranscript, {
      contents: [
        { $type: 'text', text: 'hello' },
        { requestId: 'req-1', toolCall: { name: 'delete_skill' } },
      ],
    });

    const after = applyApprovalPresentations(before, [
      { requestId: 'req-does-not-exist', toolName: 'other_tool', entityType: null, entityId: null, entityName: 'Should not apply', message: null },
    ]);

    expect(after).toEqual(before);
  });

  it('is a no-op for an empty announcement list, returning the SAME state reference', () => {
    const before = foldUpdate(emptyTranscript, { contents: [{ requestId: 'req-1', toolCall: { name: 'delete_skill' } }] });

    expect(applyApprovalPresentations(before, [])).toBe(before);
  });
});

describe('inputFields', () => {
  const schema = {
    type: 'object',
    properties: {
      name: { type: 'string', title: 'Full name', description: 'As on the card', minLength: 2, maxLength: 40 },
      age: { type: 'integer', minimum: 0, maximum: 150 },
      score: { type: 'number' },
      agree: { type: 'boolean' },
      color: { type: 'string', enum: ['red', 'green'], enumNames: ['Red', 'Green'] },
      size: { type: 'string', oneOf: [{ const: 's', title: 'Small' }, { const: 'l', title: 'Large' }] },
      tags: { type: 'array', items: { type: 'string', enum: ['a', 'b'] } },
      extras: { type: 'array', items: { anyOf: [{ const: 'x' }, { const: 'y', title: 'Why' }] } },
    },
    required: ['name', 'agree'],
  };

  it('reads each declared kind', () => {
    const byName = Object.fromEntries(inputFields(schema).map((field) => [field.name, field]));

    expect(byName['name']).toMatchObject({ kind: 'string', label: 'Full name', description: 'As on the card', required: true, minLength: 2, maxLength: 40 });
    expect(byName['age']).toMatchObject({ kind: 'integer', label: 'age', required: false, minimum: 0, maximum: 150 });
    expect(byName['score']).toMatchObject({ kind: 'number' });
    expect(byName['agree']).toMatchObject({ kind: 'boolean', required: true });
    expect(byName['color']).toMatchObject({ kind: 'choice', options: [{ value: 'red', label: 'Red' }, { value: 'green', label: 'Green' }] });
    expect(byName['size']).toMatchObject({ kind: 'choice', options: [{ value: 's', label: 'Small' }, { value: 'l', label: 'Large' }] });
    expect(byName['tags']).toMatchObject({ kind: 'choices', options: [{ value: 'a', label: 'a' }, { value: 'b', label: 'b' }] });
    expect(byName['extras']).toMatchObject({ kind: 'choices', options: [{ value: 'x', label: 'x' }, { value: 'y', label: 'Why' }] });
  });

  it('keeps the order the server declared', () => {
    expect(inputFields(schema).map((field) => field.name)).toEqual(['name', 'age', 'score', 'agree', 'color', 'size', 'tags', 'extras']);
  });

  it('reads nothing it does not understand as a field', () => {
    expect(inputFields(null)).toEqual([]);
    expect(inputFields('x')).toEqual([]);
    expect(inputFields({ type: 'object' })).toEqual([]);
    expect(inputFields({ properties: [] })).toEqual([]);
  });

  it('shows a property it cannot classify as a text field instead of dropping it', () => {
    expect(inputFields({ properties: { odd: {}, other: { type: 'object' } } }).map((field) => field.kind)).toEqual(['string', 'string']);
  });
});

describe('applyToolInputs', () => {
  const announcement = {
    requestId: 'req-1',
    toolName: 'srv_ask',
    serverName: 'srv',
    message: 'What is your name?',
    requestedSchema: { properties: { name: { type: 'string' } }, required: ['name'] },
  };

  it('adds a card for the request with the fields read from its schema', () => {
    const state = applyToolInputs(emptyTranscript, [announcement]);

    expect(state.items).toHaveLength(1);
    expect(state.items[0]).toMatchObject({
      kind: 'input',
      requestId: 'req-1',
      serverName: 'srv',
      toolName: 'srv_ask',
      message: 'What is your name?',
      answered: null,
    });
    expect(state.items[0]).toMatchObject({ fields: [{ name: 'name', required: true }] });
  });

  it('does not add the same request twice', () => {
    const once = applyToolInputs(emptyTranscript, [announcement]);

    expect(applyToolInputs(once, [announcement])).toBe(once);
  });

  it('adds nothing for an empty frame and returns the same state', () => {
    expect(applyToolInputs(emptyTranscript, [])).toBe(emptyTranscript);
  });

  it('puts the card after what the turn already said', () => {
    let state = foldUpdate(emptyTranscript, { contents: [{ $type: 'text', text: 'One moment' }] });

    state = applyToolInputs(state, [announcement]);

    expect(state.items.map((item) => item.kind)).toEqual(['text', 'input']);
  });
});

describe('applyLoopIteration', () => {
  const frame = (payload: Record<string, unknown>): Pick<RunEvent, 'payload'> => ({
    payload: JSON.stringify({
      iteration: 1,
      continued: false,
      continuedBy: null,
      hasFeedback: false,
      failedCriterion: null,
      ceilingReached: false,
      failsRun: false,
      ...payload,
    }),
  });

  const divider = (state: ReturnType<typeof applyLoopIteration>) => state.items.at(-1);

  it('puts a divider after the draft and keeps the next iteration out of it', () => {
    let state = foldUpdate(emptyTranscript, { contents: [{ $type: 'text', text: 'draft' }] });

    state = applyLoopIteration(state, frame({ continued: true, continuedBy: 'completionMarker' }));
    state = foldUpdate(state, { contents: [{ $type: 'text', text: 'answer' }] });

    expect(state.items.map((item) => item.kind)).toEqual(['text', 'iteration', 'text']);
    expect(state.items[0]).toMatchObject({ text: 'draft' });
    expect(state.items[2]).toMatchObject({ text: 'answer' });
  });

  it.each([
    [{ continued: true, continuedBy: 'completionMarker' }, 'continued', 'completionMarker'],
    [{ continued: true, continuedBy: 'aiJudge', ceilingReached: true }, 'ceiling', 'aiJudge'],
    [{ failedCriterion: 'aiJudge' }, 'failed', 'aiJudge'],
    [{ continued: false }, 'stopped', null],
  ])('reads %j as %s', (payload, outcome, criterion) => {
    expect(divider(applyLoopIteration(emptyTranscript, frame(payload)))).toMatchObject({
      kind: 'iteration',
      iteration: 1,
      outcome,
      criterion,
    });
  });

  it('names a criterion that failed to evaluate before the ceiling it also reached', () => {
    const state = applyLoopIteration(
      emptyTranscript,
      frame({ continued: true, continuedBy: 'completionMarker', failedCriterion: 'aiJudge', ceilingReached: true }),
    );

    expect(divider(state)).toMatchObject({ outcome: 'failed', criterion: 'aiJudge' });
  });

  it.each([[null], [''], ['not json'], ['{}'], ['{"iteration":"1"}'], ['null']])(
    'leaves the transcript alone for the payload %j',
    (payload) => {
      expect(applyLoopIteration(emptyTranscript, { payload })).toBe(emptyTranscript);
    },
  );
});

describe('the feedback a loop gives the model', () => {
  // On the wire the loop hands the model its feedback as a message of its own: an `update` with the role
  // `user` between the frame that ends one iteration and the first update of the next.
  const feedbackUpdate = (text: string) => ({ role: 'user', contents: [{ $type: 'text', text }] });
  const answerUpdate = (text: string) => ({ role: 'assistant', contents: [{ $type: 'text', text }] });

  const iterationFrame = (payload: Record<string, unknown> = {}): Pick<RunEvent, 'payload'> => ({
    payload: JSON.stringify({
      iteration: 1,
      continued: true,
      continuedBy: 'completionMarker',
      hasFeedback: true,
      failedCriterion: null,
      ceilingReached: false,
      failsRun: false,
      ...payload,
    }),
  });

  describe('in a live stream', () => {
    it('keeps it out of the paragraph of the next iteration and puts it under the divider', () => {
      let state = foldUpdate(emptyTranscript, answerUpdate('first draft'));

      state = applyLoopIteration(state, iterationFrame());
      state = foldUpdate(state, feedbackUpdate('Reviewer findings (round 1): add a heading'));
      state = foldUpdate(state, answerUpdate('second '));
      state = foldUpdate(state, answerUpdate('draft'));

      expect(state.items.map((item) => item.kind)).toEqual(['text', 'iteration', 'feedback', 'text']);
      expect(state.items[2]).toMatchObject({ text: 'Reviewer findings (round 1): add a heading' });
      expect(state.items[3]).toMatchObject({ text: 'second draft' });
    });

    it('gives every feedback message a note of its own', () => {
      let state = foldUpdate(emptyTranscript, feedbackUpdate('first finding'));

      state = foldUpdate(state, feedbackUpdate('second finding'));

      expect(state.items.map((item) => [item.kind, 'text' in item ? item.text : null])).toEqual([
        ['feedback', 'first finding'],
        ['feedback', 'second finding'],
      ]);
      expect(new Set(state.items.map((item) => item.id)).size).toBe(2);
    });

    it('reads the role whatever its letter case', () => {
      const state = foldUpdate(emptyTranscript, { role: 'User', contents: [{ $type: 'text', text: 'fix the title' }] });

      expect(state.items.map((item) => item.kind)).toEqual(['feedback']);
    });

    it.each([[undefined], [null], ['assistant'], ['tool']])('folds an update with the role %s as before', (role) => {
      const state = foldUpdate(emptyTranscript, { role, contents: [{ $type: 'text', text: 'plain answer' }] });

      expect(state.items).toEqual([{ kind: 'text', id: 'text-0', text: 'plain answer' }]);
    });

    it('leaves what is not text in a user update to the usual folding', () => {
      const state = foldUpdate(emptyTranscript, {
        role: 'user',
        contents: [{ $type: 'functionCall', callId: 'c1', name: 'lookup', arguments: {} }],
      });

      expect(state.items.map((item) => item.kind)).toEqual(['tool']);
    });

    it('skips an empty user update', () => {
      expect(foldUpdate(emptyTranscript, feedbackUpdate('')).items).toEqual([]);
    });
  });

  describe('in a recorded run', () => {
    // A recorded event carries no role: the feedback is a `MessageDelta` like the answer. The event that ends the
    // iteration says whether feedback follows (`hasFeedback`), and it is the first delta after that event.
    const recorded = (...partials: Array<Partial<RunEvent> & Pick<RunEvent, 'type'>>): RunEvent[] =>
      partials.map((partial, index) => event({ sequence: index + 1, ...partial }));

    it('shows the first delta after an iteration that gave feedback as a note of its own', () => {
      const state = foldRunEvents(
        recorded(
          { type: 'MessageDelta', text: 'first draft' },
          { type: 'LoopIterationCompleted', payload: iterationFrame().payload },
          { type: 'MessageDelta', text: 'Reviewer findings (round 1): add a heading' },
          { type: 'MessageDelta', text: 'second ' },
          { type: 'MessageDelta', text: 'draft' },
        ),
      );

      expect(state.items.map((item) => item.kind)).toEqual(['text', 'feedback', 'text']);
      expect(state.items[0]).toMatchObject({ text: 'first draft' });
      expect(state.items[1]).toMatchObject({ text: 'Reviewer findings (round 1): add a heading' });
      expect(state.items[2]).toMatchObject({ text: 'second draft' });
    });

    it('treats the next delta as an answer when the iteration gave no feedback', () => {
      const state = foldRunEvents(
        recorded(
          { type: 'MessageDelta', text: 'first draft' },
          { type: 'LoopIterationCompleted', payload: iterationFrame({ hasFeedback: false }).payload },
          { type: 'MessageDelta', text: ' and more' },
        ),
      );

      expect(state.items.map((item) => item.kind)).toEqual(['text']);
    });

    it('treats the next delta as an answer when the loop did not continue', () => {
      const state = foldRunEvents(
        recorded(
          { type: 'LoopIterationCompleted', payload: iterationFrame({ continued: false }).payload },
          { type: 'MessageDelta', text: 'closing words' },
        ),
      );

      expect(state.items.map((item) => item.kind)).toEqual(['text']);
    });

    it.each([[null], [undefined], [''], ['not json'], ['null'], ['{}']])(
      'leaves the deltas alone when the iteration event carries the payload %j',
      (payload) => {
        const state = foldRunEvents(
          recorded({ type: 'LoopIterationCompleted', payload }, { type: 'MessageDelta', text: 'next draft' }),
        );

        expect(state.items.map((item) => item.kind)).toEqual(['text']);
      },
    );

    it('marks one delta per iteration, not the rest of the run', () => {
      const state = foldRunEvents(
        recorded(
          { type: 'MessageDelta', text: 'first draft' },
          { type: 'LoopIterationCompleted', payload: iterationFrame().payload },
          { type: 'MessageDelta', text: 'findings one' },
          { type: 'MessageDelta', text: 'second draft' },
          { type: 'LoopIterationCompleted', payload: iterationFrame({ iteration: 2 }).payload },
          { type: 'MessageDelta', text: 'findings two' },
          { type: 'MessageDelta', text: 'third draft' },
        ),
      );

      expect(state.items.map((item) => [item.kind, 'text' in item ? item.text : null])).toEqual([
        ['text', 'first draft'],
        ['feedback', 'findings one'],
        ['text', 'second draft'],
        ['feedback', 'findings two'],
        ['text', 'third draft'],
      ]);
    });

    it('still takes the completion event only when no delta arrived', () => {
      const state = foldRunEvents(
        recorded(
          { type: 'LoopIterationCompleted', payload: iterationFrame().payload },
          { type: 'MessageDelta', text: 'findings' },
          { type: 'MessageCompleted', text: 'the whole answer, once more' },
        ),
      );

      expect(state.items.map((item) => item.kind)).toEqual(['feedback']);
    });
  });

  describe('in a recorded session', () => {
    // The history keeps the feedback as a message of its own with the role `user`, so the per-message folding
    // already holds it apart from the answer; the screens show it under its own message.
    it('folds the feedback message and the answers around it into separate states', () => {
      const messages = [
        { role: 'user', contents: [{ $type: 'text', text: 'write the episode' }] },
        { role: 'assistant', contents: [{ $type: 'text', text: 'first draft' }] },
        { role: 'user', contents: [{ $type: 'text', text: 'Reviewer findings (round 1): add a heading' }] },
        { role: 'assistant', contents: [{ $type: 'text', text: 'second draft' }] },
      ] as unknown as ChatMessage[];

      const folded = foldMessages(messages);

      expect(folded.map((state) => state.items.map((item) => ('text' in item ? item.text : null)))).toEqual([
        ['write the episode'],
        ['first draft'],
        ['Reviewer findings (round 1): add a heading'],
        ['second draft'],
      ]);
    });
  });

  describe('workflow executor attribution', () => {
    it('splits consecutive MessageDelta blocks when toolName (executorId) changes and preserves speaker', () => {
      const state = foldRunEvents([
        { runId: 'r1', sequence: 1, type: 'MessageDelta', text: 'Draft ', toolName: 'writer', timestamp: '2026-12-21T00:00:00Z' },
        { runId: 'r1', sequence: 2, type: 'MessageDelta', text: 'ready.', toolName: 'writer', timestamp: '2026-12-21T00:00:01Z' },
        { runId: 'r1', sequence: 3, type: 'MessageDelta', text: 'Looks good.', toolName: 'reviewer', timestamp: '2026-12-21T00:00:02Z' },
      ]);

      expect(state.items).toEqual([
        { kind: 'text', id: 'text-0', text: 'Draft ready.', speaker: 'writer' },
        { kind: 'text', id: 'text-1', text: 'Looks good.', speaker: 'reviewer' },
      ]);
    });
  });
});

describe('run signals', () => {
  const signal = (customType: string, sequence: number, extra: Partial<RunEvent> = {}): RunEvent =>
    event({ type: 'Custom', customType, sequence, ...extra });

  it('draws a citation from the record and keeps the text growing above it', () => {
    const state = foldRunEvents([
      event({ type: 'MessageDelta', sequence: 1, text: 'The release ' }),
      signal('tracon.citation', 2, {
        text: 'citation: web_search',
        payload: JSON.stringify({ type: 'citation', title: 'Notes', url: 'https://docs.example.com', toolName: 'web_search' }),
      }),
      event({ type: 'MessageDelta', sequence: 3, text: 'is out.' }),
    ]);

    expect(state.items.map((item) => item.kind)).toEqual(['text', 'citation']);
    expect(state.items[0]).toMatchObject({ text: 'The release is out.' });
    expect(state.items[1]).toMatchObject({ title: 'Notes', url: 'https://docs.example.com', toolName: 'web_search', payloadOff: false });
  });

  it('draws a skeleton when the run recorded no payload', () => {
    const state = foldRunEvents([
      signal('tracon.citation', 1, { text: 'citation', payload: null }),
      signal('tracon.content', 2, { text: 'web_search call', toolCallId: 'ws-1', payload: null }),
      signal('tracon.content', 3, { text: 'web_search result', toolCallId: 'ws-1', payload: null }),
    ]);

    expect(state.items).toMatchObject([
      { kind: 'citation', title: null, url: null, payloadOff: true, summary: 'citation' },
      { kind: 'hosted', tool: 'web_search', callId: 'ws-1', done: true, payloadOff: true },
    ]);
    expect(state.items).toHaveLength(2);
  });

  it('makes one hosted card of the recorded event and the live content of one call', () => {
    // Live, the recorded event of a call arrives before the update that carries the call.
    let state = applySignal(
      emptyTranscript,
      signal('tracon.content', 1, {
        text: 'web_search call',
        toolCallId: 'ws-1',
        payload: JSON.stringify({ type: 'hosted_tool_call', tool: 'web_search', callId: 'ws-1' }),
      }),
    );
    state = foldUpdate(state, { contents: [{ $type: 'webSearchToolCall', callId: 'ws-1' }] });
    state = foldUpdate(state, { contents: [{ $type: 'webSearchToolCall', callId: 'ws-1', queries: ['release date'] }] });
    state = foldUpdate(state, { contents: [{ $type: 'webSearchToolResult', callId: 'ws-1' }] });

    expect(state.items).toHaveLength(1);
    expect(state.items[0]).toMatchObject({ kind: 'hosted', tool: 'web_search', queries: ['release date'], done: true });
  });

  it('joins the code deltas of a hosted code interpreter call', () => {
    const delta = (code: string) => ({
      $type: 'codeInterpreterToolCall',
      callId: 'ci-1',
      inputs: [{ $type: 'data', uri: `data:text/x-python;base64,${btoa(code)}`, mediaType: 'text/x-python' }],
    });

    let state = foldUpdate(emptyTranscript, { contents: [delta('print(')] });
    state = foldUpdate(state, { contents: [delta('1)')] });

    expect(state.items).toMatchObject([{ kind: 'hosted', tool: 'code_interpreter', code: 'print(1)' }]);
  });

  it('shows a hosted MCP call as a hosted card, not as a tool Tracon runs', () => {
    const state = foldUpdate(emptyTranscript, {
      contents: [{ $type: 'mcpServerToolCall', callId: 'm-1', name: 'lookup', arguments: { id: 7 } }],
    });

    expect(state.items).toMatchObject([{ kind: 'hosted', tool: 'mcp_server', name: 'lookup' }]);
    expect(state.items[0]).toHaveProperty('args', JSON.stringify({ id: 7 }, null, 2));
  });

  it('puts the progress of a call on its tool card, also when it arrives first', () => {
    const progress = (sequence: number, value: number, callId: string) =>
      signal('tracon.tool.progress', sequence, {
        toolCallId: callId,
        payload: JSON.stringify({ type: 'tool_progress', progress: value, total: 10, message: `step ${value}` }),
      });

    // A run that does not stream records the call after it ends, so its progress comes first.
    const state = foldRunEvents([
      progress(1, 1, 'a'),
      progress(2, 3, 'a'),
      event({ type: 'ToolInvoking', sequence: 3, toolCallId: 'a', toolName: 'work' }),
      event({ type: 'ToolInvoking', sequence: 4, toolCallId: 'b', toolName: 'work' }),
      progress(5, 2, 'b'),
    ]);

    expect(state.items).toMatchObject([
      { kind: 'tool', callId: 'a', progress: { progress: 3, total: 10, message: 'step 3' } },
      { kind: 'tool', callId: 'b', progress: { progress: 2 } },
    ]);
  });

  it('breaks the context down by source', () => {
    const state = foldRunEvents([
      signal('tracon.context', 1, {
        text: 'context: 3 messages',
        payload: JSON.stringify({ type: 'context', sources: [{ type: 'ChatHistory', count: 2 }, { type: 'External', count: 1 }] }),
      }),
    ]);

    expect(state.items).toEqual([
      {
        kind: 'context',
        id: 'signal-1',
        sources: [
          { type: 'ChatHistory', id: null, count: 2 },
          { type: 'External', id: null, count: 1 },
        ],
        summary: 'context: 3 messages',
      },
    ]);
  });

  it('turns the answer notices and uncovered content into notices', () => {
    const state = foldRunEvents([
      signal('tracon.output.truncated', 1, { payload: JSON.stringify({ cause: 'output_limit' }) }),
      signal('tracon.output.truncated', 2, { payload: JSON.stringify({ cause: 'context_window' }) }),
      signal('tracon.output.filtered', 3, { payload: JSON.stringify({ provider: 'openai' }) }),
      signal('tracon.quota.threshold', 4, { payload: JSON.stringify({ metric: 'Runs', thresholdPercent: 80 }) }),
      signal('tracon.content', 5, { text: 'error: rate_limited', payload: JSON.stringify({ type: 'error', message: 'slow down' }) }),
      signal('contoso.preview', 6, { payload: '{}' }),
    ]);

    expect(state.items.map((item) => (item.kind === 'notice' ? item.notice : item.kind))).toEqual([
      'truncated',
      'contextWindow',
      'filtered',
      'quota',
      'content',
    ]);
  });

  it('turns a cut workflow step into the notice of its reason', () => {
    const state = foldRunEvents(
      ['output_limit', 'context_window', 'content_filter'].map((reason, index) =>
        signal('tracon.workflow.step-incomplete', index + 1, {
          payload: JSON.stringify({ executorId: `writer_${'a'.repeat(32)}`, reason }),
        }),
      ),
    );

    expect(state.items.map((item) => (item.kind === 'notice' ? item.notice : item.kind))).toEqual([
      'truncated',
      'contextWindow',
      'filtered',
    ]);
  });
});
