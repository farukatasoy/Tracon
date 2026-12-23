import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fixture, installApiMock, sseFixture, sseFrame, sseResponse } from '../../test/api-fixtures';
import { act, fireEvent, renderScreen, screen, waitFor } from '../../test/render';
import { PlaygroundScreen } from '../playground';

const agents = [{ name: 'support', displayName: 'Support' }];
const agentDetail = { descriptor: { name: 'support', origin: 'Code', sourceName: 'code' }, definition: null };
const newConversation = { id: 'session-1', object: 'conversation', created_at: 0, metadata: null };

function baseOverrides() {
  return [
    fixture('GET', 'api/agents', agents),
    fixture('GET', 'api/agents/:name', agentDetail),
    fixture('POST', 'v1/conversations', newConversation),
  ];
}

describe('PlaygroundScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('streams a reply and links it to the recorded run', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      sseFixture(
        'POST',
        'api/agents/:name/run',
        sseFrame('run', { runId: 'run-1' }) +
          sseFrame('update', { contents: [{ $type: 'text', text: 'Hello there' }] }) +
          sseFrame('done', {}),
      ),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    const input = await screen.findByTestId('playground-input');

    await user.type(input, 'Hi');
    await user.click(screen.getByTestId('playground-send'));

    expect(await screen.findByText('Hello there')).toBeTruthy();
    expect(await screen.findByText(/run run-1/)).toBeTruthy();
  });

  it('puts a divider between the iterations of a looping agent', async () => {
    const iteration = (payload: Record<string, unknown>) =>
      sseFrame('loop.iteration-completed', {
        runId: 'run-1',
        sequence: 5,
        type: 'LoopIterationCompleted',
        timestamp: '2026-10-25T10:00:00Z',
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

    restoreFetch = installApiMock([
      ...baseOverrides(),
      sseFixture(
        'POST',
        'api/agents/:name/run',
        sseFrame('run', { runId: 'run-1' }) +
          sseFrame('update', { contents: [{ $type: 'text', text: 'first draft' }] }) +
          iteration({ continued: true, continuedBy: 'completionMarker', hasFeedback: true }) +
          sseFrame('update', { contents: [{ $type: 'text', text: 'final answer' }] }) +
          iteration({ iteration: 2 }) +
          sseFrame('done', {}),
      ),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    await user.type(await screen.findByTestId('playground-input'), 'Hi');
    await user.click(screen.getByTestId('playground-send'));

    expect(await screen.findByText('final answer')).toBeTruthy();

    const dividers = screen.getAllByTestId('transcript-iteration');

    expect(dividers.map((divider) => divider.textContent)).toEqual([
      'Iteration 1 · completionMarker asked for another iteration',
      'Iteration 2 · the loop stopped',
    ]);
    expect(dividers.map((divider) => divider.getAttribute('data-outcome'))).toEqual(['continued', 'stopped']);

    // The divider sits between the two texts, in the order the frames arrived.
    expect(screen.getAllByText(/^(first draft|final answer|Iteration \d.*)$/).map((element) => element.textContent)).toEqual([
      'first draft',
      'Iteration 1 · completionMarker asked for another iteration',
      'final answer',
      'Iteration 2 · the loop stopped',
    ]);
  });

  it('shows the feedback the loop gives the model as a muted note under the divider, apart from the next answer', async () => {
    // Between two iterations the stream carries the feedback as an `update` with the role `user`. The role is
    // what tells it from the answer: without it the text opened the paragraph of the next iteration.
    const iteration = (payload: Record<string, unknown>) =>
      sseFrame('loop.iteration-completed', {
        runId: 'run-1',
        sequence: 5,
        type: 'LoopIterationCompleted',
        timestamp: '2026-11-13T10:00:00Z',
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

    restoreFetch = installApiMock([
      ...baseOverrides(),
      sseFixture(
        'POST',
        'api/agents/:name/run',
        sseFrame('run', { runId: 'run-1' }) +
          sseFrame('update', { role: 'assistant', contents: [{ $type: 'text', text: 'first draft' }] }) +
          iteration({ continued: true, continuedBy: 'completionMarker', hasFeedback: true }) +
          sseFrame('update', {
            role: 'user',
            messageId: 'feedback-1',
            contents: [{ $type: 'text', text: 'Reviewer findings (round 1): add a heading' }],
          }) +
          sseFrame('update', { role: 'assistant', contents: [{ $type: 'text', text: 'final answer' }] }) +
          iteration({ iteration: 2 }) +
          sseFrame('done', {}),
      ),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    await user.type(await screen.findByTestId('playground-input'), 'Hi');
    await user.click(screen.getByTestId('playground-send'));

    // Exact: the answer is a paragraph of its own, with none of the feedback in front of it.
    expect(await screen.findByText('final answer')).toBeTruthy();

    const note = screen.getByTestId('transcript-feedback');

    expect(note.textContent).toContain('Feedback to the model');
    expect(note.textContent).toContain('Reviewer findings (round 1): add a heading');

    // First draft, the divider that ends it, the note, then the answer.
    expect(
      screen
        .getAllByText(/^(first draft|Reviewer findings.*|final answer|Iteration \d.*)$/)
        .map((element) => element.textContent),
    ).toEqual([
      'first draft',
      'Iteration 1 · completionMarker asked for another iteration',
      'Reviewer findings (round 1): add a heading',
      'final answer',
      'Iteration 2 · the loop stopped',
    ]);

    // The note is muted: the secondary text token, not the colour of an answer.
    expect(note.querySelector('p')?.className).toContain('text-muted');
  });

  it('draws the run signals from the custom frames as cards, and links only a safe address', async () => {
    const custom = (customType: string, sequence: number, extra: Record<string, unknown>) =>
      sseFrame('custom', { runId: 'run-1', sequence, type: 'Custom', customType, timestamp: '2026-12-22T10:00:00Z', ...extra });
    const citation = (sequence: number, url: string, title: string) =>
      custom('tracon.citation', sequence, { text: 'citation', payload: JSON.stringify({ type: 'citation', title, url }) });

    restoreFetch = installApiMock([
      ...baseOverrides(),
      sseFixture(
        'POST',
        'api/agents/:name/run',
        sseFrame('run', { runId: 'run-1' }) +
          custom('tracon.context', 1, {
            text: 'context: 1 messages',
            payload: JSON.stringify({ type: 'context', sources: [{ type: 'External', count: 1 }] }),
          }) +
          citation(2, 'https://docs.example.com/notes', 'Release notes') +
          citation(3, 'javascript:alert(1)', 'Not a link') +
          custom('tracon.content', 4, {
            text: 'web_search call',
            toolCallId: 'ws-1',
            payload: JSON.stringify({ type: 'hosted_tool_call', tool: 'web_search', callId: 'ws-1' }),
          }) +
          sseFrame('update', { contents: [{ $type: 'webSearchToolCall', callId: 'ws-1', queries: ['release date'] }] }) +
          sseFrame('update', { contents: [{ $type: 'functionCall', callId: 'c1', name: 'docs_index' }] }) +
          custom('tracon.tool.progress', 5, {
            toolName: 'docs_index',
            toolCallId: 'c1',
            payload: JSON.stringify({ type: 'tool_progress', progress: 4, total: 8, message: 'indexing' }),
          }) +
          custom('tracon.output.truncated', 6, { payload: JSON.stringify({ cause: 'output_limit' }) }) +
          sseFrame('done', {}),
      ),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    await user.type(await screen.findByTestId('playground-input'), 'Hi');
    await user.click(screen.getByTestId('playground-send'));

    const link = await screen.findByRole('link', { name: 'Release notes' });
    expect(link.getAttribute('href')).toBe('https://docs.example.com/notes');
    expect(link.getAttribute('target')).toBe('_blank');
    expect(link.getAttribute('rel')).toBe('noopener noreferrer');
    expect(link.getAttribute('referrerpolicy')).toBe('no-referrer');
    expect(screen.getByTestId('citation-host').textContent).toBe('docs.example.com');

    expect(screen.getByText('Not a link').closest('a')).toBeNull();
    expect(document.querySelectorAll('a[href^="javascript:"]')).toHaveLength(0);

    expect(screen.getAllByTestId('hosted-card')).toHaveLength(1);
    expect(screen.getByTestId('hosted-card').textContent).toContain('release date');
    expect(screen.getByTestId('context-note').textContent).toBe('The model saw 1 message · from this request: 1');
    expect(screen.getByRole('progressbar').getAttribute('aria-valuenow')).toBe('4');
    expect(screen.getByTestId('tool-progress').textContent).toContain('indexing');
    expect(screen.getByTestId('transcript-notice').textContent).toContain('Cut off at the output limit');
  });

  it('shows the failure a stream error frame carries', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      sseFixture(
        'POST',
        'api/agents/:name/run',
        sseFrame('run', { runId: 'run-1' }) + sseFrame('error', { type: 'ProviderError', message: 'model unavailable' }),
      ),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    await user.type(await screen.findByTestId('playground-input'), 'Hi');
    await user.click(screen.getByTestId('playground-send'));

    expect(await screen.findByText(/ProviderError: model unavailable/)).toBeTruthy();
  });

  it('answers a pending approval', async () => {
    // The first run asks for approval; the decision that follows it (a
    // SEPARATE run, same session — MAF ends a run at an approval request and
    // expects the answer as the next call) gets a plain reply. A fixture
    // that replayed the same script for both would show a second, fresh
    // approval card forever — a fixture bug, not the finding this covers.
    let calls = 0;
    const run: ReturnType<typeof fixture> = {
      method: 'POST',
      pattern: 'api/agents/:name/run',
      handler: () => {
        calls += 1;

        return sseResponse(
          calls === 1
            ? sseFrame('run', { runId: 'run-1' }) +
                sseFrame('update', { contents: [{ requestId: 'req-1', toolCall: { name: 'deleteOrder', arguments: {} } }] }) +
                sseFrame('done', {})
            : sseFrame('run', { runId: 'run-2' }) +
                sseFrame('update', { contents: [{ $type: 'text', text: 'Deleted.' }] }) +
                sseFrame('done', {}),
        );
      },
    };

    restoreFetch = installApiMock([...baseOverrides(), run]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    await user.type(await screen.findByTestId('playground-input'), 'Delete order 9');
    await user.click(screen.getByTestId('playground-send'));

    const approve = await screen.findByTestId('approval-approve');

    await user.click(approve);

    // The card marks itself decided immediately (`decide()`), before the
    // follow-up run's own frames arrive — that immediate feedback is what
    // stops a double-click from sending the same decision twice.
    await waitFor(() => {
      expect(screen.queryByTestId('approval-approve')).toBeNull();
    });

    expect(await screen.findByText('Deleted.')).toBeTruthy();
  });

  it('shows the resolved entity name once the approvals frame arrives', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      sseFixture(
        'POST',
        'api/agents/:name/run',
        sseFrame('run', { runId: 'run-1' }) +
          sseFrame('update', { contents: [{ requestId: 'req-1', toolCall: { name: 'delete_skill', arguments: {} } }] }) +
          sseFrame('approvals', [
            {
              requestId: 'req-1',
              toolName: 'delete_skill',
              entityType: 'skill',
              entityId: '8f14e45f-ceea-467e-adc9-15476f4f0f47',
              entityName: 'Refund Policy',
              message: null,
            },
          ]) +
          sseFrame('done', {}),
      ),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    await user.type(await screen.findByTestId('playground-input'), 'Delete the refund policy skill');
    await user.click(screen.getByTestId('playground-send'));

    expect(await screen.findByText('Refund Policy')).toBeTruthy();
    // Raw arguments stay reachable, just folded — the tool name is the
    // collapsed caption under the resolved entity name.
    expect(screen.getByText('delete_skill')).toBeTruthy();
  });

  it('offers no rule for a read of a remote skill', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      sseFixture(
        'POST',
        'api/agents/:name/run',
        sseFrame('run', { runId: 'run-1' }) +
          sseFrame('update', { contents: [{ requestId: 'req-1', toolCall: { name: 'load_skill', arguments: { skillName: 'refunds' } } }] }) +
          sseFrame('approvals', [
            {
              requestId: 'req-1',
              toolName: 'load_skill',
              entityType: 'mcp-skill',
              entityId: 'company-skills/refunds',
              entityName: 'refunds',
              message: "A skill of the remote MCP server 'company-skills', not pinned.",
            },
          ]) +
          sseFrame('done', {}),
      ),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);

    await user.type(await screen.findByTestId('playground-input'), 'What is the refund window?');
    await user.click(screen.getByTestId('playground-send'));

    expect(await screen.findByText('A remote skill always asks.')).toBeTruthy();
    const card = screen.getByTestId('approval-card');
    expect(card.querySelector('input[type="checkbox"]')).toBeNull();
  });

  describe('a tool asks for input', () => {
    const inputs = sseFrame('inputs', [
      {
        requestId: 'req-9',
        toolName: 'srv_ask_name',
        serverName: 'srv',
        message: 'What is your name?',
        requestedSchema: {
          type: 'object',
          properties: {
            name: { type: 'string', title: 'Name', minLength: 1 },
            age: { type: 'integer', title: 'Age' },
            agree: { type: 'boolean', title: 'Agree' },
            color: { type: 'string', title: 'Color', enum: ['red', 'green'], enumNames: ['Red', 'Green'] },
          },
          required: ['name'],
        },
      },
    ]);

    /** First run suspends at the request; the next one (the answer) replies. Records the body of each. */
    function inputRun(bodies: unknown[]): ReturnType<typeof fixture> {
      return {
        method: 'POST',
        pattern: 'api/agents/:name/run',
        handler: (_params, _url, body) => {
          bodies.push(body);

          return sseResponse(
            bodies.length === 1
              ? sseFrame('run', { runId: 'run-1' }) +
                  sseFrame('update', { contents: [{ $type: 'text', text: 'One moment' }] }) +
                  inputs +
                  sseFrame('done', {})
              : sseFrame('run', { runId: 'run-2' }) +
                  sseFrame('update', { contents: [{ $type: 'text', text: 'hello Ada' }] }) +
                  sseFrame('done', {}),
          );
        },
      };
    }

    it('shows a form made from the requested fields and says where the answer goes', async () => {
      restoreFetch = installApiMock([...baseOverrides(), inputRun([])]);

      const user = userEvent.setup();

      renderScreen(<PlaygroundScreen />);

      await user.type(await screen.findByTestId('playground-input'), 'greet me');
      await user.click(screen.getByTestId('playground-send'));

      const card = await screen.findByTestId('input-card');

      expect(card.textContent).toContain('What is your name?');
      expect(card.textContent).toContain('This information goes to the “srv” server.');
      expect(screen.getByTestId('input-field-name')).toBeTruthy();
      expect(screen.getByTestId('input-field-age')).toBeTruthy();
      expect(screen.getByTestId('input-field-agree')).toBeTruthy();
      expect(screen.getByTestId('input-field-color').querySelectorAll('option')).toHaveLength(3);

      // A required field with no value blocks the send, so a refusal never starts a round trip.
      expect((screen.getByTestId('input-submit') as HTMLButtonElement).disabled).toBe(true);
    });

    it('sends the values as the next turn of the same session and shows the reply', async () => {
      const bodies: unknown[] = [];

      restoreFetch = installApiMock([...baseOverrides(), inputRun(bodies)]);

      const user = userEvent.setup();

      renderScreen(<PlaygroundScreen />);

      await user.type(await screen.findByTestId('playground-input'), 'greet me');
      await user.click(screen.getByTestId('playground-send'));

      await user.type(await screen.findByTestId('input-field-name'), 'Ada');
      await user.type(screen.getByTestId('input-field-age'), '36');
      await user.click(screen.getByTestId('input-field-agree'));
      await user.selectOptions(screen.getByTestId('input-field-color'), 'green');

      expect((screen.getByTestId('input-submit') as HTMLButtonElement).disabled).toBe(false);

      await user.click(screen.getByTestId('input-submit'));

      expect(await screen.findByText('hello Ada')).toBeTruthy();

      // The card marks itself answered at once, so it cannot be answered twice.
      expect(screen.queryByTestId('input-submit')).toBeNull();

      const answer = bodies[1] as { sessionId: string; message: unknown; inputResponses: unknown[] };

      expect(answer.sessionId).toBe('session-1');
      expect(answer.message).toBeNull();
      expect(answer.inputResponses).toEqual([
        { requestId: 'req-9', action: 'Accept', content: { name: 'Ada', age: 36, agree: true, color: 'green' } },
      ]);
    });

    it('leaves an optional field out instead of sending it empty', async () => {
      const bodies: unknown[] = [];

      restoreFetch = installApiMock([...baseOverrides(), inputRun(bodies)]);

      const user = userEvent.setup();

      renderScreen(<PlaygroundScreen />);

      await user.type(await screen.findByTestId('playground-input'), 'greet me');
      await user.click(screen.getByTestId('playground-send'));
      await user.type(await screen.findByTestId('input-field-name'), 'Ada');
      await user.click(screen.getByTestId('input-submit'));

      await screen.findByText('hello Ada');

      const answer = bodies[1] as { inputResponses: { content: Record<string, unknown> }[] };

      // The unchecked box is a value (false); the empty number and the unset choice are not.
      expect(answer.inputResponses[0]?.content).toEqual({ name: 'Ada', agree: false });
    });

    it.each([
      ['input-decline', 'Decline'],
      ['input-cancel', 'Cancel'],
    ])('sends %s as a refusal with no fields', async (testId, action) => {
      const bodies: unknown[] = [];

      restoreFetch = installApiMock([...baseOverrides(), inputRun(bodies)]);

      const user = userEvent.setup();

      renderScreen(<PlaygroundScreen />);

      await user.type(await screen.findByTestId('playground-input'), 'greet me');
      await user.click(screen.getByTestId('playground-send'));
      await user.click(await screen.findByTestId(testId));

      await screen.findByText('hello Ada');

      const answer = bodies[1] as { inputResponses: unknown[] };

      expect(answer.inputResponses).toEqual([{ requestId: 'req-9', action }]);
    });
  });

  it('adds and then clears a pending attachment', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      fixture('POST', 'api/attachments', {
        id: 'att-1',
        fileName: 'note.txt',
        mediaType: 'text/plain',
        byteSize: 4,
      }),
    ]);

    const user = userEvent.setup();

    renderScreen(<PlaygroundScreen />);
    await screen.findByTestId('playground-input');

    const file = new File(['note'], 'note.txt', { type: 'text/plain' });

    await user.upload(screen.getByTestId('attachment-input'), file);

    const chip = await screen.findByTestId('attachment-chip');

    expect(chip.textContent).toContain('note.txt');

    await user.click(screen.getByRole('button', { name: /remove note\.txt/i }));

    await waitFor(() => {
      expect(screen.queryByTestId('attachment-chip')).toBeNull();
    });
  });

  it('renders prior messages for a session resumed from the URL', async () => {
    window.history.pushState(null, '', '/?sessionId=session-9');

    restoreFetch = installApiMock([
      ...baseOverrides(),
      fixture('GET', 'api/sessions/:sessionId', {
        id: 'session-9',
        agentName: 'support',
        createdAt: new Date().toISOString(),
        updatedAt: new Date().toISOString(),
        messages: [{ messageId: 'm1', role: 'user', authorName: null, contents: [{ $type: 'text', text: 'Earlier question' }] }],
        state: null,
      }),
    ]);

    renderScreen(<PlaygroundScreen />);

    expect(await screen.findByText('Prior messages')).toBeTruthy();
    expect(await screen.findByText('Earlier question')).toBeTruthy();

    window.history.pushState(null, '', '/');
  });
});

describe('PlaygroundScreen token estimate', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    vi.useRealTimers();
    restoreFetch();
  });

  /** A text of `length` characters that begins with `head`. */
  function textOf(length: number, head = 'a'): string {
    return head + 'x'.repeat(length - head.length);
  }

  function estimate(promptTokens: number, wouldBeRejected = false) {
    return { promptTokens, contextWindowTokens: 128_000, allowedPromptTokens: 100_000, wouldBeRejected };
  }

  /**
   * Opens the composer with real time, then holds time: the pause before an estimate is stepped, never waited for.
   */
  async function openComposer(answer: (message: string, signal: AbortSignal | undefined) => unknown) {
    const asked: string[] = [];
    let detailRead = false;
    restoreFetch = installApiMock([
      fixture('GET', 'api/agents', agents),
      {
        method: 'GET',
        pattern: 'api/agents/:name',
        handler: () => {
          detailRead = true;

          return agentDetail;
        },
      },
      {
        method: 'POST',
        pattern: 'api/agents/:name/estimate',
        handler: (_params, _url, body, _headers, signal) => {
          const message = (body as { message: string }).message;
          asked.push(message);

          return answer(message, signal);
        },
      },
    ]);

    renderScreen(<PlaygroundScreen name="support" />);
    const input = await screen.findByTestId('playground-input');
    await waitFor(() => expect(detailRead).toBe(true));
    await screen.findByRole('option', { name: 'Support' });
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });

    const type = (value: string) => fireEvent.change(input, { target: { value } });
    const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));

    return { asked, type, pass };
  }

  it('asks nothing for a text of up to 2000 characters', async () => {
    const { asked, type, pass } = await openComposer(() => estimate(1));

    type(textOf(2000));
    await pass(10_000);

    expect(asked).toEqual([]);
    expect(screen.queryByTestId('token-estimate')).toBeNull();
  });

  it('asks once, a second after the last keystroke, and says the count is an estimate', async () => {
    const { asked, type, pass } = await openComposer(() => estimate(734));

    type(textOf(2001, 'first'));
    await pass(999);
    type(textOf(2002, 'second'));
    await pass(999);
    expect(asked).toEqual([]);

    await pass(1);
    await pass(100);

    expect(asked).toEqual([textOf(2002, 'second')]);
    expect(screen.getByTestId('token-estimate').textContent).toBe(
      'This message: about 734 tokens (estimate) of 100,000 allowed.',
    );
    await pass(10_000);
    expect(asked).toHaveLength(1);
  });

  it('never shows the answer for a text that has changed since', async () => {
    let release: (value: unknown) => void = () => {};
    const { asked, type, pass } = await openComposer((message) =>
      message.startsWith('old') ? new Promise((resolve) => (release = resolve)) : estimate(200),
    );

    type(textOf(2001, 'old'));
    await pass(1000);
    expect(asked).toHaveLength(1);

    type(textOf(2001, 'new'));
    release(estimate(999));
    await pass(100);
    expect(screen.queryByTestId('token-estimate')).toBeNull();

    await pass(1000);
    await pass(100);
    expect(screen.getByTestId('token-estimate').textContent).toContain('about 200 tokens');
  });

  it('drops the request in flight as soon as the text changes', async () => {
    const signals: (AbortSignal | undefined)[] = [];
    const { asked, type, pass } = await openComposer((_message, signal) => {
      signals.push(signal);

      return new Promise(() => {});
    });

    type(textOf(2001, 'old'));
    await pass(1000);
    expect(asked).toHaveLength(1);
    expect(signals[0]?.aborted).toBe(false);

    type(textOf(2001, 'new'));
    await pass(0);

    // Before the next request: the old one is not kept until a new one takes its place.
    expect(asked).toHaveLength(1);
    expect(signals[0]?.aborted).toBe(true);
  });

  it('warns when the estimate is over what the model allows', async () => {
    const { type, pass } = await openComposer(() => estimate(150_000, true));

    type(textOf(2001));
    await pass(1000);
    await pass(100);

    expect(screen.getByTestId('token-estimate').textContent).toBe(
      'This message: about 150,000 tokens (estimate), over the 100,000 the model allows.',
    );
  });

  it('says why when no estimate can be made', async () => {
    const { type, pass } = await openComposer(
      () => new Response(JSON.stringify({ title: 'Agent has no model binding' }), { status: 400 }),
    );

    type(textOf(2001));
    await pass(1000);
    await pass(100);

    expect(screen.getByTestId('token-estimate').textContent).toContain('Agent has no model binding');
  });
});

describe('PlaygroundScreen attachments before the first message', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  /**
   * A server that counts the conversations it reserves, the sessions uploads are filed under and the runs sent.
   * `upload` and `reservation` answer a request, by its number, when the test lets them.
   */
  function server(
    held: { upload?: (number: number) => Promise<unknown> | undefined; reservation?: (number: number) => Promise<unknown> | undefined } = {},
  ) {
    const state = { reserved: 0, uploads: [] as (string | null)[], runs: [] as { sessionId?: string; attachmentIds?: string[] }[] };
    restoreFetch = installApiMock([
      fixture('GET', 'api/agents', [...agents, { name: 'other', displayName: 'Other' }]),
      fixture('GET', 'api/agents/:name', agentDetail),
      {
        method: 'POST',
        pattern: 'v1/conversations',
        handler: async () => {
          state.reserved += 1;
          const number = state.reserved;
          const answer = await held.reservation?.(number);

          return answer ?? { id: `session-${number}`, object: 'conversation', created_at: 0, metadata: null };
        },
      },
      {
        method: 'POST',
        pattern: 'api/attachments',
        status: 201,
        handler: async (_params, url) => {
          state.uploads.push(url.searchParams.get('sessionId'));
          const number = state.uploads.length;
          await held.upload?.(number);

          return {
            id: `attachment-${number}`,
            tenantId: 'default',
            sessionId: url.searchParams.get('sessionId'),
            fileName: 'note.txt',
            mediaType: 'text/plain',
            byteSize: 4,
            sha256: 'x',
            createdAt: '2026-12-23T10:00:00Z',
          };
        },
      },
      {
        method: 'POST',
        pattern: 'api/agents/:name/run',
        handler: (_params, _url, body) => {
          state.runs.push(body as { sessionId?: string; attachmentIds?: string[] });

          return sseResponse(
            sseFrame('run', { runId: `run-${state.runs.length}` }) +
              sseFrame('update', { contents: [{ $type: 'text', text: `Read ${state.runs.length}` }] }) +
              sseFrame('done', {}),
          );
        },
      },
    ]);

    return state;
  }

  async function attach(user: ReturnType<typeof userEvent.setup>) {
    await user.upload(screen.getByTestId('attachment-input'), new File(['note'], 'note.txt', { type: 'text/plain' }));
    await screen.findByTestId('attachment-chip');
  }

  async function send(user: ReturnType<typeof userEvent.setup>, text: string) {
    await user.type(screen.getByTestId('playground-input'), text);
    await user.click(screen.getByTestId('playground-send'));
  }

  it('files the upload under the conversation the first message is then sent in', async () => {
    const state = server();
    const user = userEvent.setup();
    renderScreen(<PlaygroundScreen name="support" />);
    await screen.findByTestId('playground-input');

    await attach(user);
    // Nothing was sent: no session is shown, and none exists on the server.
    expect(screen.queryByRole('link', { name: /session-1/ })).toBeNull();
    await send(user, 'read it');

    await screen.findByText('Read 1');
    expect(state.reserved).toBe(1);
    expect(state.uploads).toEqual(['session-1']);
    expect(state.runs[0]?.sessionId).toBe('session-1');
    expect(state.runs[0]?.attachmentIds).toEqual(['attachment-1']);
  });

  it('keeps the picked files while the conversation is reserved: clearing the picker empties its list', async () => {
    const state = server();
    renderScreen(<PlaygroundScreen name="support" />);
    const input = (await screen.findByTestId('attachment-input')) as HTMLInputElement;

    // A browser's file list is live: the composer clears the picker right after the change event, which empties it.
    const picked = [new File(['note'], 'note.txt', { type: 'text/plain' })];
    Object.defineProperty(input, 'files', { configurable: true, get: () => picked });
    Object.defineProperty(input, 'value', { configurable: true, get: () => '', set: () => (picked.length = 0) });
    fireEvent.change(input);

    expect(await screen.findByTestId('attachment-chip')).toBeTruthy();
    expect(state.uploads).toEqual(['session-1']);
  });

  /** A promise the test settles when it wants the server to answer. */
  function hold() {
    let release: (value?: unknown) => void = () => {};
    const promise = new Promise((resolve) => {
      release = resolve;
    });

    return { promise, release };
  }

  /** Selects a file and does not wait for its chip: the upload stays unanswered. */
  async function pick(user: ReturnType<typeof userEvent.setup>) {
    await user.upload(screen.getByTestId('attachment-input'), new File(['note'], 'note.txt', { type: 'text/plain' }));
  }

  it('drops an upload that answers after the agent changed: the new composer does not get the old file', async () => {
    const slow = hold();
    const state = server({ upload: (number) => (number === 1 ? slow.promise : undefined) });
    const user = userEvent.setup();
    renderScreen(<PlaygroundScreen name="support" />);
    await screen.findByTestId('playground-input');

    await pick(user);
    await waitFor(() => expect(state.uploads).toHaveLength(1));
    await user.selectOptions(screen.getByRole('combobox', { name: 'Agent' }), 'other');
    slow.release();
    await send(user, 'new agent');

    await screen.findByText('Read 1');
    expect(screen.queryByTestId('attachment-chip')).toBeNull();
    expect(state.runs[0]?.attachmentIds).toEqual([]);
  });

  it('drops an upload that answers after New chat', async () => {
    const slow = hold();
    const state = server({ upload: (number) => (number === 1 ? slow.promise : undefined) });
    const user = userEvent.setup();
    renderScreen(<PlaygroundScreen name="support" />);
    await screen.findByTestId('playground-input');
    await send(user, 'first chat');
    await screen.findByText('Read 1');

    await pick(user);
    await waitFor(() => expect(state.uploads).toHaveLength(1));
    await user.click(screen.getByRole('button', { name: 'New chat' }));
    slow.release();
    await send(user, 'second chat');

    await screen.findByText('Read 2');
    expect(screen.queryByTestId('attachment-chip')).toBeNull();
    expect(state.runs[1]?.attachmentIds).toEqual([]);
    expect(state.runs[1]?.sessionId).toBe('session-2');
    // The new composer is not left waiting for the abandoned upload.
    expect((screen.getByRole('button', { name: 'Attach a file' }) as HTMLButtonElement).disabled).toBe(false);
  });

  it('asks for a conversation again after a reservation that failed', async () => {
    const state = server({
      reservation: (number) =>
        number === 1 ? Promise.resolve(new Response(JSON.stringify({ title: 'No conversation' }), { status: 503 })) : undefined,
    });
    const user = userEvent.setup();
    renderScreen(<PlaygroundScreen name="support" />);
    await screen.findByTestId('playground-input');

    await pick(user);
    expect(await screen.findByText(/No conversation/)).toBeTruthy();
    expect(screen.queryByTestId('attachment-chip')).toBeNull();
    await attach(user);

    expect(state.reserved).toBe(2);
    expect(state.uploads).toEqual(['session-2']);
  });

  it('keeps the new chat reservation when an abandoned one fails later', async () => {
    const slow = hold();
    const state = server({ reservation: (number) => (number === 1 ? slow.promise : undefined) });
    const user = userEvent.setup();
    renderScreen(<PlaygroundScreen name="support" />);
    await screen.findByTestId('playground-input');

    await pick(user);
    await waitFor(() => expect(state.reserved).toBe(1));
    await user.selectOptions(screen.getByRole('combobox', { name: 'Agent' }), 'other');
    await attach(user);
    slow.release(new Response(JSON.stringify({ title: 'Too late' }), { status: 503 }));
    await send(user, 'new agent');

    await screen.findByText('Read 1');
    expect(state.reserved).toBe(2);
    expect(state.uploads).toEqual(['session-2']);
    expect(state.runs[0]?.sessionId).toBe('session-2');
  });

  it('reserves a new conversation for a new chat', async () => {
    const state = server();
    const user = userEvent.setup();
    renderScreen(<PlaygroundScreen name="support" />);
    await screen.findByTestId('playground-input');

    await send(user, 'first chat');
    await screen.findByText('Read 1');
    await user.click(screen.getByRole('button', { name: 'New chat' }));
    await attach(user);
    await send(user, 'second chat');

    await screen.findByText('Read 2');
    expect(state.uploads).toEqual(['session-2']);
    expect(state.runs.map((run) => run.sessionId)).toEqual(['session-1', 'session-2']);
  });
});
