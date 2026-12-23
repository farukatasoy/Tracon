import { afterEach, describe, expect, it } from 'vitest';
import userEvent from '@testing-library/user-event';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { renderScreen, screen, within } from '../test/render';
import { EvalSuiteDetailScreen } from './eval-detail';

function pendingJsonResponse(): Response {
  return new Response(new ReadableStream(), {
    headers: { 'Content-Type': 'application/json' },
  });
}

/**
 * The cases answer once the screen is on display, which is the order a slow cases query gives: the screen (its save and add
 * buttons) comes first and the cases come after. A test written for the other order passes on a fast machine and fails on
 * a slow one, so every test here is made to run in this one.
 */
function casesOnceTheScreenIsUp(cases: unknown[]): FixtureRoute {
  return {
    method: 'GET',
    pattern: 'api/evals/:name/cases',
    handler: async () => {
      await screen.findByRole('button', { name: 'Save cases' });

      return cases;
    },
  };
}

/**
 * The save button is on the screen before the cases are (it stays disabled until they have loaded), so finding it says nothing
 * about them. The first case's query field is on the screen with the cases and not before: wait for that.
 */
async function saveButtonOnceTheCasesAreShown(): Promise<HTMLElement> {
  await screen.findByRole('textbox', { name: /^Query/ });

  return screen.getByRole('button', { name: 'Save cases' });
}

describe('EvalSuiteDetailScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('does not allow a new case while the initial cases load', async () => {
    restoreFetch = installApiMock([
      fixture('GET', 'api/evals/:name', {
        name: 'support-eval',
        description: null,
        agentName: 'support',
        checks: [],
      }),
      {
        method: 'GET',
        pattern: 'api/evals/:name/cases',
        handler: () => pendingJsonResponse(),
      },
      fixture('GET', 'api/evals/:name/runs', []),
    ]);

    renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

    const addCase = await screen.findByRole('button', { name: 'Add case' });

    expect(addCase).toHaveProperty('disabled', true);
  });

  it('sends each kept case back with its id and its parameter values', async () => {
    // A case holds its id for life and the run-to-run diff behind --baseline
    // is matched on it. This screen loaded the cases and sent them back
    // WITHOUT the id and without their parameter values, so one save re-created
    // every case: an unchanged case then read as one removed and another
    // added, and a parameterized agent's cases lost the values they need to
    // run at all.
    let sent: unknown;

    restoreFetch = installApiMock([
      fixture('GET', 'api/evals/:name', {
        name: 'support-eval',
        description: null,
        agentName: 'support',
        checks: [],
      }),
      casesOnceTheScreenIsUp([
        {
          id: '11111111-1111-1111-1111-111111111111',
          suiteId: '22222222-2222-2222-2222-222222222222',
          seq: 0,
          query: 'Where is my order?',
          expectedOutput: 'shipped',
          expectedToolCalls: [],
          context: null,
          parameters: { customer: 'Acme' },
        },
      ]),
      fixture('GET', 'api/evals/:name/runs', []),
      {
        method: 'PUT',
        pattern: 'api/evals/:name/cases',
        handler: (_params, _url, body) => {
          sent = body;
          return [];
        },
      },
    ]);

    renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

    await userEvent.click(await saveButtonOnceTheCasesAreShown());

    await expect.poll(() => sent).toBeDefined();

    expect(sent).toEqual([
      {
        id: '11111111-1111-1111-1111-111111111111',
        query: 'Where is my order?',
        expectedOutput: 'shipped',
        expectedToolCalls: [],
        context: null,
        parameters: { customer: 'Acme' },
      },
    ]);
  });

  it('keeps the line breaks of a promoted context the operator edits', async () => {
    // A promoted case stores the run's documents in `context` as document
    // blocks, one per document, and each block goes back to the agent as its
    // own document. A single-line input drops line breaks the moment the
    // operator edits it, which flattened the blocks into one document.
    const promoted =
      '-----BEGIN TRACON DOCUMENT-----\nName: policy.md\n\nRefunds within 30 days.\n-----END TRACON DOCUMENT-----';
    let sent: unknown;

    restoreFetch = installApiMock([
      fixture('GET', 'api/evals/:name', {
        name: 'support-eval',
        description: null,
        agentName: 'support',
        checks: [],
      }),
      casesOnceTheScreenIsUp([
        {
          id: '11111111-1111-1111-1111-111111111111',
          suiteId: '22222222-2222-2222-2222-222222222222',
          seq: 0,
          query: 'Summarize the attached policy.',
          expectedOutput: null,
          expectedToolCalls: [],
          context: promoted,
          parameters: null,
        },
      ]),
      fixture('GET', 'api/evals/:name/runs', []),
      {
        method: 'PUT',
        pattern: 'api/evals/:name/cases',
        handler: (_params, _url, body) => {
          sent = body;
          return [];
        },
      },
    ]);

    renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

    const context = await screen.findByRole('textbox', { name: /^Context/ });
    await userEvent.type(context, ' ');
    await userEvent.click(screen.getByRole('button', { name: 'Save cases' }));

    await expect.poll(() => sent).toBeDefined();

    expect(sent).toEqual([expect.objectContaining({ context: `${promoted} ` })]);
  });

  describe('expected tool calls', () => {
    const arrange = (expectedToolCalls: unknown[]): { sent: () => unknown } => {
      let sent: unknown;

      restoreFetch = installApiMock([
        fixture('GET', 'api/evals/:name', {
          name: 'support-eval',
          description: null,
          agentName: 'support',
          checks: [{ kind: 'toolCallArgsMatch' }],
        }),
        casesOnceTheScreenIsUp([
          {
            id: '11111111-1111-1111-1111-111111111111',
            suiteId: '22222222-2222-2222-2222-222222222222',
            seq: 0,
            query: 'Where is order ORD-1001?',
            expectedOutput: null,
            expectedToolCalls,
            context: null,
            parameters: null,
          },
        ]),
        fixture('GET', 'api/evals/:name/runs', []),
        {
          method: 'PUT',
          pattern: 'api/evals/:name/cases',
          handler: (_params, _url, body) => {
            sent = body;
            return [];
          },
        },
      ]);

      return { sent: () => sent };
    };

    it('sends the stored calls back as they were, with and without arguments', async () => {
      const { sent } = arrange([
        { name: 'get_order_status', arguments: { orderId: 'ORD-1001', verbose: true } },
        { name: 'get_shipping_status', arguments: null },
      ]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      await userEvent.click(await saveButtonOnceTheCasesAreShown());
      await expect.poll(sent).toBeDefined();

      expect(sent()).toEqual([
        expect.objectContaining({
          expectedToolCalls: [
            { name: 'get_order_status', arguments: { orderId: 'ORD-1001', verbose: true } },
            { name: 'get_shipping_status' },
          ],
        }),
      ]);
    });

    it('adds a call with a name and a JSON object of arguments', async () => {
      const { sent } = arrange([]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      await userEvent.click(await screen.findByRole('button', { name: 'Add tool call' }));
      await userEvent.type(screen.getByRole('textbox', { name: /^Tool name/ }), 'get_order_status');
      await userEvent.click(screen.getByRole('textbox', { name: /^Arguments/ }));
      await userEvent.paste('{"orderId": "ORD-1001", "quantity": 2.0, "address": {"city": "Izmir"}}');
      await userEvent.click(screen.getByRole('button', { name: 'Save cases' }));
      await expect.poll(sent).toBeDefined();

      expect(sent()).toEqual([
        expect.objectContaining({
          expectedToolCalls: [
            {
              name: 'get_order_status',
              arguments: { orderId: 'ORD-1001', quantity: 2, address: { city: 'Izmir' } },
            },
          ],
        }),
      ]);
    });

    it('refuses to save arguments that are not a JSON object, and says why', async () => {
      const { sent } = arrange([{ name: 'get_order_status', arguments: null }]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      const save = await saveButtonOnceTheCasesAreShown();
      const argumentsBox = screen.getByRole('textbox', { name: /^Arguments/ });

      expect(save).toHaveProperty('disabled', false);

      // Half typed: not JSON yet.
      await userEvent.click(argumentsBox);
      await userEvent.paste('{"orderId": ');

      expect(await screen.findByRole('alert')).toHaveProperty('textContent', 'Arguments must be a JSON object.');
      expect(save).toHaveProperty('disabled', true);

      // Valid JSON, but not an object.
      await userEvent.clear(argumentsBox);
      await userEvent.paste('["ORD-1001"]');

      expect(screen.getByRole('alert')).toBeDefined();
      expect(save).toHaveProperty('disabled', true);

      // Back to an object: saves again.
      await userEvent.clear(argumentsBox);
      await userEvent.paste('{"orderId": "ORD-1001"}');

      expect(screen.queryByRole('alert')).toBeNull();
      expect(save).toHaveProperty('disabled', false);

      await userEvent.click(save);
      await expect.poll(sent).toBeDefined();
    });

    it('refuses to save a stored number the console cannot keep exact, and a save is possible again once the call is gone', async () => {
      // `fetch().json()` reads 1234567890123456789 as 1234567890123456800, and a save would
      // write the rounded value: the case would then expect an id the model never sends, and
      // fail with a reason that names no argument.
      const { sent } = arrange([
        { name: 'get_tweet', arguments: { id: 1234567890123456789 } },
        { name: 'refund', arguments: { amount: 12.5, count: 9007199254740991 } },
      ]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      const save = await saveButtonOnceTheCasesAreShown();
      const alerts = screen.getAllByRole('alert');

      // Only the first call holds an unsafe number: a safe integer and a fraction pass.
      expect(alerts).toHaveLength(1);
      expect(alerts[0]!.textContent).toContain('cannot be kept exact');
      expect(save).toHaveProperty('disabled', true);

      await userEvent.click(screen.getAllByRole('button', { name: 'Remove tool call' })[0]!);

      expect(screen.queryByRole('alert')).toBeNull();
      expect(save).toHaveProperty('disabled', false);

      await userEvent.click(save);
      await expect.poll(sent).toBeDefined();

      expect(sent()).toEqual([
        expect.objectContaining({
          expectedToolCalls: [{ name: 'refund', arguments: { amount: 12.5, count: 9007199254740991 } }],
        }),
      ]);
    });

    it('refuses an unsafe number the operator types', async () => {
      arrange([{ name: 'get_tweet', arguments: null }]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      const save = await saveButtonOnceTheCasesAreShown();

      await userEvent.click(screen.getByRole('textbox', { name: /^Arguments/ }));
      await userEvent.paste('{"id": 1e999}');

      expect(await screen.findByRole('alert')).toBeDefined();
      expect(save).toHaveProperty('disabled', true);
    });

    it('does not save a call that has no name', async () => {
      arrange([]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      await userEvent.click(await screen.findByRole('button', { name: 'Add tool call' }));

      expect(screen.getByRole('button', { name: 'Save cases' })).toHaveProperty('disabled', true);

      await userEvent.type(screen.getByRole('textbox', { name: /^Tool name/ }), 'get_order_status');

      expect(screen.getByRole('button', { name: 'Save cases' })).toHaveProperty('disabled', false);
    });

    it('removes a call', async () => {
      const { sent } = arrange([
        { name: 'get_order_status', arguments: null },
        { name: 'refund', arguments: null },
      ]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      const remove = await screen.findAllByRole('button', { name: 'Remove tool call' });

      await userEvent.click(remove[0]!);
      await userEvent.click(screen.getByRole('button', { name: 'Save cases' }));
      await expect.poll(sent).toBeDefined();

      expect(sent()).toEqual([expect.objectContaining({ expectedToolCalls: [{ name: 'refund' }] })]);
    });
  });

  describe('follow-up turns', () => {
    const arrange = (followUpTurns: unknown[]): { sent: () => unknown } => {
      let sent: unknown;

      restoreFetch = installApiMock([
        fixture('GET', 'api/evals/:name', { name: 'support-eval', description: null, agentName: 'support', checks: [] }),
        casesOnceTheScreenIsUp([
          {
            id: '11111111-1111-1111-1111-111111111111',
            suiteId: '22222222-2222-2222-2222-222222222222',
            seq: 0,
            query: 'Where is my order?',
            expectedOutput: null,
            expectedToolCalls: [],
            context: null,
            parameters: null,
            followUpTurns,
          },
        ]),
        fixture('GET', 'api/evals/:name/runs', []),
        {
          method: 'PUT',
          pattern: 'api/evals/:name/cases',
          handler: (_params, _url, body) => {
            sent = body;
            return [];
          },
        },
      ]);

      return { sent: () => sent };
    };

    const turn = (query: string): unknown => ({ query, expectedOutput: null, expectedToolCalls: [] });

    it('leaves followUpTurns out of the body of a single-turn case', async () => {
      const { sent } = arrange([]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      await userEvent.click(await saveButtonOnceTheCasesAreShown());
      await expect.poll(sent).toBeDefined();

      expect(Object.keys((sent() as Record<string, unknown>[])[0]!)).not.toContain('followUpTurns');
    });

    it('adds a turn, and does not save it until it has a query', async () => {
      const { sent } = arrange([]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      await userEvent.click(await screen.findByRole('button', { name: 'Add turn' }));

      const save = screen.getByRole('button', { name: 'Save cases' });
      expect(save).toHaveProperty('disabled', true);

      const second = screen.getByRole('group', { name: 'Turn 2' });
      await userEvent.type(within(second).getByRole('textbox', { name: /^Query/ }), 'Ship it to Ankara');
      await userEvent.click(save);
      await expect.poll(sent).toBeDefined();

      expect(sent()).toEqual([
        expect.objectContaining({
          followUpTurns: [{ query: 'Ship it to Ankara', expectedOutput: null, expectedToolCalls: [] }],
        }),
      ]);
    });

    it('reorders and removes turns', async () => {
      const { sent } = arrange([turn('second'), turn('third'), turn('fourth')]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      const second = await screen.findByRole('group', { name: 'Turn 2' });
      expect(within(second).getByRole('button', { name: 'Move turn up' })).toHaveProperty('disabled', true);
      await userEvent.click(within(second).getByRole('button', { name: 'Move turn down' }));
      await userEvent.click(within(screen.getByRole('group', { name: 'Turn 4' })).getByRole('button', { name: 'Remove turn' }));
      await userEvent.click(screen.getByRole('button', { name: 'Save cases' }));
      await expect.poll(sent).toBeDefined();

      expect((sent() as { followUpTurns: { query: string }[] }[])[0]!.followUpTurns.map((item) => item.query)).toEqual([
        'third',
        'second',
      ]);
    });

    it('stops adding turns at twenty turns in all', async () => {
      arrange(Array.from({ length: 19 }, (_, index) => turn(`turn ${index + 2}`)));

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      await screen.findByRole('group', { name: 'Turn 20' });

      expect(screen.getByRole('button', { name: 'Add turn' })).toHaveProperty('disabled', true);
    });
  });

  describe('run options', () => {
    const storedCase = (query: string, followUpTurns: unknown[] = []): unknown => ({
      id: crypto.randomUUID(),
      suiteId: '22222222-2222-2222-2222-222222222222',
      seq: 0,
      query,
      expectedOutput: null,
      expectedToolCalls: [],
      context: null,
      parameters: null,
      followUpTurns,
    });

    const run = (id: string, status: string, startedAt: string): unknown => ({
      id,
      tenantId: 'default',
      suiteId: '22222222-2222-2222-2222-222222222222',
      status,
      agentVersion: null,
      modelId: 'gpt-a',
      total: 1,
      passed: 1,
      failed: 0,
      startedAt,
    });

    const arrange = ({
      origin = 'Code',
      definition = { model: { provider: 'openai', model: 'gpt-a' } } as unknown,
      descriptorModel = null as unknown,
      cases = [storedCase('one'), storedCase('two')] as unknown,
      runs = [] as unknown[],
      versions = [{ version: 2 }, { version: 1 }] as unknown[],
      providers = [{ name: 'openai', models: [{ name: 'gpt-a' }, { name: 'gpt-b' }] }] as unknown[],
      refusal = null as string | null,
    } = {}): { sent: () => unknown[] } => {
      const sent: unknown[] = [];

      restoreFetch = installApiMock([
        fixture('GET', 'api/evals/:name', { name: 'support-eval', description: null, agentName: 'support', checks: [] }),
        { method: 'GET', pattern: 'api/evals/:name/cases', handler: () => cases },
        fixture('GET', 'api/evals/:name/runs', runs),
        fixture('GET', 'api/agents/:name', { descriptor: { name: 'support', origin, model: descriptorModel }, definition, isEditable: false }),
        fixture('GET', 'api/agents/:name/versions', versions),
        fixture('GET', 'api/models', providers),
        refusal === null
          ? {
              method: 'POST',
              pattern: 'api/evals/:name/run',
              handler: (_params, _url, body) => {
                sent.push(body);
                return run('33333333-3333-3333-3333-333333333333', 'Pending', '2026-01-01T00:00:00Z');
              },
            }
          : fixture('POST', 'api/evals/:name/run', { title: 'Model cannot be changed', detail: refusal }, 400),
      ]);

      return { sent: () => sent };
    };

    const openOptions = async (): Promise<void> => {
      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      await userEvent.click(await screen.findByRole('button', { name: 'Run options' }));
      // The button stays disabled until the cases arrive, which can be after the form is there.
      const submit = await screen.findByRole('button', { name: 'Run with options' });
      await expect.poll(() => submit.hasAttribute('disabled')).toBe(false);
    };

    it('leaves an empty field out of the body', async () => {
      const { sent } = arrange();

      await openOptions();
      await userEvent.click(screen.getByRole('button', { name: 'Run with options' }));
      await expect.poll(() => sent().length).toBe(1);

      expect(sent()[0]).toEqual({});

      await userEvent.type(screen.getByTestId('eval-options-model'), ' gpt-b ');
      await userEvent.type(screen.getByTestId('eval-options-repetitions'), '3');
      await userEvent.click(screen.getByRole('button', { name: 'Run with options' }));
      await expect.poll(() => sent().length).toBe(2);

      expect(sent()[1]).toEqual({ modelId: 'gpt-b', numRepetitions: 3 });
    });

    it.each(['0', '101', '1.5'])('does not send %s repetitions', async (repetitions) => {
      const { sent } = arrange();

      await openOptions();
      await userEvent.type(screen.getByTestId('eval-options-repetitions'), repetitions);

      expect(screen.getByRole('alert').textContent).toContain('from 1 to 100');
      expect(screen.getByRole('button', { name: 'Run with options' })).toHaveProperty('disabled', true);

      await userEvent.type(screen.getByTestId('eval-options-repetitions'), '{enter}');

      expect(sent()).toEqual([]);
    });

    it('states how many times the agent is called, one call for each turn', async () => {
      arrange({ cases: [storedCase('one'), storedCase('two', [{ query: 'and then?' }])] });

      await openOptions();
      await userEvent.type(screen.getByTestId('eval-options-repetitions'), '100');

      // The panel is drawn before the cases answer; it counts them when they arrive.
      await expect
        .poll(() => screen.getByTestId('eval-options-calls').textContent)
        .toContain('Agent calls: 300 (cases: 2, repetitions: 100)');
    });

    it('states no number of calls until the cases are read', async () => {
      let answer: (value: unknown) => void = () => {};
      const held = new Promise((resolve) => {
        answer = resolve;
      });

      arrange({ cases: held });
      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);
      await userEvent.click(await screen.findByRole('button', { name: 'Run options' }));

      const submit = await screen.findByRole('button', { name: 'Run with options' });

      expect(screen.queryByTestId('eval-options-calls')).toBeNull();
      expect(submit).toHaveProperty('disabled', true);
      // The button beside it states the number of cases too.
      expect(screen.queryByText(/Runs all 0 cases/)).toBeNull();

      answer([storedCase('one'), storedCase('two')]);

      expect((await screen.findByTestId('eval-options-calls')).textContent).toContain('Agent calls: 2 ');
      expect(screen.getByText(/Runs all 2 cases/)).toBeTruthy();
    });

    it('offers no version for a code agent', async () => {
      arrange();

      await openOptions();

      expect(screen.queryByTestId('eval-options-version')).toBeNull();
    });

    it('sends the chosen version of a stored agent', async () => {
      const { sent } = arrange({ origin: 'Database' });

      await openOptions();
      await screen.findByRole('option', { name: 'v1' });
      await userEvent.selectOptions(screen.getByTestId('eval-options-version'), '1');
      await userEvent.click(screen.getByRole('button', { name: 'Run with options' }));
      await expect.poll(() => sent().length).toBe(1);

      expect(sent()[0]).toEqual({ agentVersion: 1 });
    });

    it('offers a model for a definition source agent, whose definition the detail does not return', async () => {
      const { sent } = arrange({ origin: 'Custom', definition: null, descriptorModel: { provider: 'openai', model: 'gpt-a' } });

      await openOptions();
      await userEvent.type(screen.getByTestId('eval-options-model'), 'gpt-b');

      expect(screen.getByTestId('eval-options-model').getAttribute('placeholder')).toBe('gpt-a');

      await userEvent.click(screen.getByRole('button', { name: 'Run with options' }));
      await expect.poll(() => sent().length).toBe(1);

      expect(sent()[0]).toEqual({ modelId: 'gpt-b' });
    });

    it('shows what the server says when an agent source built the agent itself', async () => {
      arrange({
        origin: 'Custom',
        definition: null,
        refusal: "'support' has no definition Tracon compiles, so its model cannot be changed.",
      });

      await openOptions();
      await userEvent.type(screen.getByTestId('eval-options-model'), 'gpt-b');
      await userEvent.click(screen.getByRole('button', { name: 'Run with options' }));

      expect(await screen.findByText(/has no definition Tracon compiles, so its model cannot be changed/)).toBeDefined();
    });

    it('offers the model and suggestions of the chosen version, not of the current one', async () => {
      arrange({
        origin: 'Database',
        versions: [
          { version: 2, model: { provider: 'openai', model: 'gpt-a' } },
          { version: 1, model: { provider: 'anthropic', model: 'claude-x' } },
        ],
        providers: [
          { name: 'openai', models: [{ name: 'gpt-a' }, { name: 'gpt-b' }] },
          { name: 'anthropic', models: [{ name: 'claude-x' }, { name: 'claude-y' }] },
        ],
      });

      await openOptions();
      await screen.findByRole('option', { name: 'v1' });
      await userEvent.selectOptions(screen.getByTestId('eval-options-version'), '1');

      const input = screen.getByTestId('eval-options-model');
      await expect.poll(() => input.getAttribute('placeholder')).toBe('claude-x');

      expect(screen.getByText(/A model of the provider anthropic/)).toBeDefined();
      expect([...document.querySelectorAll('#eval-options-models option')].map((option) => option.getAttribute('value'))).toEqual([
        'claude-x',
        'claude-y',
      ]);
    });

    it('offers no model for a factory agent', async () => {
      arrange({ definition: null });

      await openOptions();

      expect(screen.queryByTestId('eval-options-model')).toBeNull();
      expect(screen.getByText(/has no definition Tracon compiles/)).toBeDefined();
    });

    it('keeps Run now sending an empty body', async () => {
      const { sent } = arrange();

      await openOptions();
      await userEvent.type(screen.getByTestId('eval-options-model'), 'gpt-b');
      await userEvent.click(screen.getByRole('button', { name: 'Run now' }));
      await expect.poll(() => sent().length).toBe(1);

      expect(sent()[0]).toEqual({});
    });

    it('stops counting a picked run that a newer run pushed off the list', async () => {
      const older = run('aaaaaaaa-0000-0000-0000-000000000000', 'Completed', '2026-01-01T00:00:00Z');
      const newer = run('bbbbbbbb-0000-0000-0000-000000000000', 'Completed', '2026-01-02T00:00:00Z');
      const newest = run('dddddddd-0000-0000-0000-000000000000', 'Completed', '2026-01-04T00:00:00Z');
      let listed = [newer, older];

      restoreFetch = installApiMock([
        fixture('GET', 'api/evals/:name', { name: 'support-eval', description: null, agentName: 'support', checks: [] }),
        fixture('GET', 'api/evals/:name/cases', [storedCase('one')]),
        { method: 'GET', pattern: 'api/evals/:name/runs', handler: () => listed },
        {
          method: 'POST',
          pattern: 'api/evals/:name/run',
          handler: () => {
            listed = [newest, newer];
            return newest;
          },
        },
      ]);

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      const boxes = await screen.findAllByRole('checkbox', { name: /to compare$/ });

      await userEvent.click(boxes[0]!);
      await userEvent.click(boxes[1]!);
      // Running again reads the list anew: the older of the two picked runs is no longer on it.
      await userEvent.click(screen.getByRole('button', { name: 'Run now' }));
      await expect.poll(() => screen.queryByRole('link', { name: 'Compare the two runs' })).toBeNull();

      const fresh = screen.getAllByRole('checkbox', { name: /to compare$/ });

      expect(fresh[0]).toHaveProperty('disabled', false);
      await userEvent.click(fresh[0]!);

      expect(screen.getByRole('link', { name: 'Compare the two runs' }).getAttribute('href')).toBe(
        '/evals/runs/dddddddd-0000-0000-0000-000000000000?baseline=bbbbbbbb-0000-0000-0000-000000000000',
      );
    });

    it('opens the newer of two picked runs with the older one as its baseline', async () => {
      arrange({
        runs: [
          run('cccccccc-0000-0000-0000-000000000000', 'Failed', '2026-01-03T00:00:00Z'),
          run('bbbbbbbb-0000-0000-0000-000000000000', 'Completed', '2026-01-02T00:00:00Z'),
          run('aaaaaaaa-0000-0000-0000-000000000000', 'Completed', '2026-01-01T00:00:00Z'),
        ],
      });

      renderScreen(<EvalSuiteDetailScreen name="support-eval" meta={testMeta} />);

      const boxes = await screen.findAllByRole('checkbox', { name: /to compare$/ });

      expect(boxes[0]).toHaveProperty('disabled', true);
      expect(screen.queryByRole('link', { name: 'Compare the two runs' })).toBeNull();

      await userEvent.click(boxes[1]!);
      await userEvent.click(boxes[2]!);

      expect(screen.getByRole('link', { name: 'Compare the two runs' }).getAttribute('href')).toBe(
        '/evals/runs/bbbbbbbb-0000-0000-0000-000000000000?baseline=aaaaaaaa-0000-0000-0000-000000000000',
      );
    });
  });
});
