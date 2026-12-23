import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, type FixtureRoute } from '../../test/api-fixtures';
import { fireEvent, renderScreen, screen, waitFor } from '../../test/render';
import { AgentEditorScreen } from '../agent-editor';
import { baseOverrides, chooseCriterionKind, chooseProvider, fullDefinition } from '../../test/agent-editor-helpers';

describe('AgentEditorScreen loop and retry', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  describe('loop section', () => {
    const catalog = {
      kinds: [
        { kind: 'completionMarker', builtIn: true, description: 'x' },
        { kind: 'todoCompletion', builtIn: true, description: 'x' },
        { kind: 'aiJudge', builtIn: true, description: 'x' },
        { kind: 'backgroundTaskCompletion', builtIn: true, description: 'x' },
        { kind: 'agentReview', builtIn: true, description: 'x' },
        { kind: 'reviewed', builtIn: false, description: 'The reviewer agent approves the draft.' },
      ],
      judgeModel: null,
    };

    function withLoop(loop: unknown) {
      return fixture('GET', 'api/agents/:name', {
        descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
        definition: { ...fullDefinition, harness: { loop } },
      });
    }

    function captureValidate(): { route: FixtureRoute; sent: () => unknown } {
      let body: unknown;

      return {
        route: {
          method: 'POST',
          pattern: 'api/agents/validate',
          handler: (_params, _url, sent) => {
            body = sent;

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
        sent: () => body,
      };
    }

    it('keeps a kind nobody lists, also when the kind list fails to load', async () => {
      const validate = captureValidate();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', { title: 'Boom', status: 500 }, 500),
        withLoop({ criteria: [{ kind: 'hasCitations', marker: null, judgeCriteria: [], judgeInstructions: null, modes: [] }] }),
        validate.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      const kind = (await screen.findByTestId('loop-criterion-kind-0')) as HTMLSelectElement;

      expect(kind.value).toBe('hasCitations');
      expect(await screen.findByText(/could not be loaded/)).toBeTruthy();

      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(validate.sent()).toMatchObject({ harness: { loop: { criteria: [{ kind: 'hasCitations' }] } } });
      });
    });

    it('marks a kind the host does not list as not registered and describes a code kind', async () => {
      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        withLoop({
          criteria: [
            { kind: 'reviewed', marker: null, judgeCriteria: [], judgeInstructions: null, modes: [] },
            { kind: 'gone', marker: null, judgeCriteria: [], judgeInstructions: null, modes: [] },
          ],
        }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      expect((await screen.findByTestId('loop-criterion-description-0')).textContent).toContain(
        'The reviewer agent approves the draft.',
      );
      expect(await screen.findByText('Not registered')).toBeTruthy();
      expect((screen.getByTestId('loop-criterion-kind-1') as HTMLSelectElement).value).toBe('gone');
    });

    it('a kind change clears what the new kind does not read; a move carries the fields with the criterion', async () => {
      const validate = captureValidate();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        withLoop({
          criteria: [
            { kind: 'completionMarker', marker: 'DONE', judgeCriteria: [], judgeInstructions: null, modes: [] },
            { kind: 'aiJudge', marker: null, judgeCriteria: ['Complete?'], judgeInstructions: 'Be strict.', modes: [] },
          ],
          maxIterations: 4,
          onExhausted: 'FailRun',
        }),
        validate.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.click(await screen.findByTestId('loop-criterion-down-0'));
      await chooseCriterionKind(user, 0, 'reviewed');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(validate.sent()).toMatchObject({
          harness: {
            loop: {
              criteria: [
                { kind: 'reviewed', marker: null, judgeCriteria: [], judgeInstructions: null, modes: [] },
                { kind: 'completionMarker', marker: 'DONE' },
              ],
              maxIterations: 4,
              onExhausted: 'FailRun',
            },
          },
        });
      });
    });

    it('shows a kind spelled differently from the list as written, and keeps it on save', async () => {
      // The server matches kinds case-insensitively. Built from the listed names
      // alone, the select showed its FIRST option for "aijudge" — with the judge
      // fields under it — and choosing completionMarker fired no change at all.
      const validate = captureValidate();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        withLoop({
          criteria: [
            { kind: 'aijudge', marker: null, judgeCriteria: ['ok?'], judgeInstructions: null, modes: [] },
            { kind: 'Reviewed', marker: null, judgeCriteria: [], judgeInstructions: null, modes: [] },
          ],
        }),
        validate.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      // The criteria come with the stored agent and their descriptions with the catalog, a query of its own: wait for the later one.
      await waitFor(() =>
        expect(screen.getByTestId('loop-criterion-description-1').textContent).toContain('The reviewer agent approves the draft.'),
      );

      const first = screen.getByTestId('loop-criterion-kind-0') as HTMLSelectElement;

      expect(first.value).toBe('aijudge');
      expect((screen.getByTestId('loop-criterion-kind-1') as HTMLSelectElement).value).toBe('Reviewed');
      expect(screen.getByTestId('loop-criterion-judge-criteria-0')).toBeTruthy();
      expect(screen.getByTestId('loop-criterion-description-1').textContent).toContain('The reviewer agent approves the draft.');
      expect(screen.queryByText('Not registered')).toBeNull();

      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(validate.sent()).toMatchObject({
          harness: { loop: { criteria: [{ kind: 'aijudge', judgeCriteria: ['ok?'] }, { kind: 'Reviewed' }] } },
        });
      });

      await user.selectOptions(first, 'completionMarker');

      expect(first.value).toBe('completionMarker');
      expect(screen.getByTestId('loop-criterion-marker-0')).toBeTruthy();
    });

    it('says nothing about registration while the kind list is unavailable', async () => {
      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', { title: 'Boom', status: 500 }, 500),
        withLoop({ criteria: [{ kind: 'reviewed', marker: null, judgeCriteria: [], judgeInstructions: null, modes: [] }] }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByText(/could not be loaded/);

      expect(screen.queryByText(/This host does not list this kind/)).toBeNull();
      expect(screen.queryByText('Not registered')).toBeNull();
    });

    // The built-in agentReview kind names a reviewer agent of the catalog.
    describe('agentReview', () => {
      const agents = [
        { name: 'support', description: 'Answers support questions.', origin: 'Database' },
        { name: 'draft-reviewer', description: 'Reviews drafts.', origin: 'Database' },
        { name: 'style-reviewer', description: null, origin: 'Code' },
      ];

      function reviewing(extra: Record<string, unknown> = {}) {
        return withLoop({
          criteria: [
            {
              kind: 'agentReview',
              marker: null,
              judgeCriteria: [],
              judgeInstructions: null,
              modes: [],
              reviewerAgent: null,
              reviewerAgentVersion: null,
              ...extra,
            },
          ],
        });
      }

      it('offers the catalog agents except the agent being edited, and describes the one chosen', async () => {
        const validate = captureValidate();

        restoreFetch = installApiMock([
          ...baseOverrides().filter((route) => route.pattern !== 'api/agents'),
          fixture('GET', 'api/agents', agents),
          fixture('GET', 'api/loop-criteria', catalog),
          reviewing(),
          validate.route,
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        const reviewer = (await screen.findByTestId('loop-criterion-reviewer-0')) as HTMLSelectElement;

        await waitFor(() => expect(reviewer.options.length).toBe(3));
        expect(Array.from(reviewer.options).map((option) => option.value)).toEqual(['', 'draft-reviewer', 'style-reviewer']);

        await user.selectOptions(reviewer, 'draft-reviewer');
        await user.type(screen.getByTestId('loop-criterion-reviewer-version-0'), '3');

        expect((await screen.findByTestId('loop-criterion-reviewer-description-0')).textContent).toBe('Reviews drafts.');

        await user.click(screen.getByTestId('agent-validate'));

        await waitFor(() => {
          expect(validate.sent()).toMatchObject({
            harness: { loop: { criteria: [{ kind: 'agentReview', reviewerAgent: 'draft-reviewer', reviewerAgentVersion: 3 }] } },
          });
        });
      });

      it('clearing the version sends null, not zero', async () => {
        const validate = captureValidate();

        restoreFetch = installApiMock([
          ...baseOverrides().filter((route) => route.pattern !== 'api/agents'),
          fixture('GET', 'api/agents', agents),
          fixture('GET', 'api/loop-criteria', catalog),
          reviewing({ reviewerAgent: 'draft-reviewer', reviewerAgentVersion: 2 }),
          validate.route,
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        const version = (await screen.findByTestId('loop-criterion-reviewer-version-0')) as HTMLInputElement;

        expect(version.value).toBe('2');

        await user.clear(version);
        await user.click(screen.getByTestId('agent-validate'));

        await waitFor(() => {
          expect(validate.sent()).toMatchObject({
            harness: { loop: { criteria: [{ kind: 'agentReview', reviewerAgent: 'draft-reviewer', reviewerAgentVersion: null }] } },
          });
        });
      });

      it('keeps a reviewer the list does not carry, and says so once the list has loaded', async () => {
        const validate = captureValidate();

        restoreFetch = installApiMock([
          ...baseOverrides().filter((route) => route.pattern !== 'api/agents'),
          fixture('GET', 'api/agents', agents),
          fixture('GET', 'api/loop-criteria', catalog),
          reviewing({ reviewerAgent: 'other-tenant-reviewer' }),
          validate.route,
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        const reviewer = (await screen.findByTestId('loop-criterion-reviewer-0')) as HTMLSelectElement;

        expect(reviewer.value).toBe('other-tenant-reviewer');
        expect(await screen.findByTestId('loop-criterion-reviewer-unlisted-0')).toBeTruthy();

        await user.click(screen.getByTestId('agent-validate'));

        await waitFor(() => {
          expect(validate.sent()).toMatchObject({
            harness: { loop: { criteria: [{ kind: 'agentReview', reviewerAgent: 'other-tenant-reviewer' }] } },
          });
        });
      });

      it('keeps the reviewer when the agent list fails to load', async () => {
        restoreFetch = installApiMock([
          ...baseOverrides().filter((route) => route.pattern !== 'api/agents'),
          fixture('GET', 'api/agents', { title: 'Boom', status: 500 }, 500),
          fixture('GET', 'api/loop-criteria', catalog),
          reviewing({ reviewerAgent: 'draft-reviewer' }),
        ]);

        renderScreen(<AgentEditorScreen name="support" />);

        const reviewer = (await screen.findByTestId('loop-criterion-reviewer-0')) as HTMLSelectElement;

        expect(reviewer.value).toBe('draft-reviewer');
        // Nothing is said about the agent not existing while the list is unavailable.
        expect(screen.queryByTestId('loop-criterion-reviewer-unlisted-0')).toBeNull();
      });

      it('a kind change clears the reviewer fields, and choosing agentReview again starts empty', async () => {
        const validate = captureValidate();

        restoreFetch = installApiMock([
          ...baseOverrides().filter((route) => route.pattern !== 'api/agents'),
          fixture('GET', 'api/agents', agents),
          fixture('GET', 'api/loop-criteria', catalog),
          reviewing({ reviewerAgent: 'draft-reviewer', reviewerAgentVersion: 2 }),
          validate.route,
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        await chooseCriterionKind(user, 0, 'aiJudge');
        expect(screen.queryByTestId('loop-criterion-reviewer-0')).toBeNull();

        await chooseCriterionKind(user, 0, 'agentReview');
        expect((screen.getByTestId('loop-criterion-reviewer-0') as HTMLSelectElement).value).toBe('');
        expect((screen.getByTestId('loop-criterion-reviewer-version-0') as HTMLInputElement).value).toBe('');

        await chooseCriterionKind(user, 0, 'completionMarker');
        await user.click(screen.getByTestId('agent-validate'));

        await waitFor(() => {
          expect(validate.sent()).toMatchObject({
            harness: { loop: { criteria: [{ kind: 'completionMarker', reviewerAgent: null, reviewerAgentVersion: null }] } },
          });
        });
      });

      it('loading and saving keep the reviewer fields of a kind that does not read them', async () => {
        // Only a kind CHANGE clears. A definition written over the API with a reviewer on another kind survives a save.
        const validate = captureValidate();

        restoreFetch = installApiMock([
          ...baseOverrides(),
          fixture('GET', 'api/loop-criteria', catalog),
          withLoop({
            criteria: [
              {
                kind: 'completionMarker',
                marker: 'DONE',
                judgeCriteria: [],
                judgeInstructions: null,
                modes: [],
                reviewerAgent: 'draft-reviewer',
                reviewerAgentVersion: 4,
              },
            ],
          }),
          validate.route,
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        await user.click(await screen.findByTestId('agent-validate'));

        await waitFor(() => {
          expect(validate.sent()).toMatchObject({
            harness: { loop: { criteria: [{ kind: 'completionMarker', reviewerAgent: 'draft-reviewer', reviewerAgentVersion: 4 }] } },
          });
        });
      });
    });

    it('clears the modes of a todo criterion, the one edit the form offers for them', async () => {
      // A save is refused for a mode name the agent does not have, and the form cannot retype the names.
      const validate = captureValidate();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        withLoop({
          criteria: [
            { kind: 'todoCompletion', marker: null, judgeCriteria: [], judgeInstructions: null, modes: ['exeucte', 'plan'] },
          ],
        }),
        validate.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.click(await screen.findByRole('button', { name: 'Clear modes' }));

      expect(screen.queryByRole('button', { name: 'Clear modes' })).toBeNull();
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(validate.sent()).toMatchObject({
          harness: { loop: { criteria: [{ kind: 'todoCompletion', modes: [] }] } },
        });
      });
    });

    it('drops blank judge criteria lines once the field is left', async () => {
      const validate = captureValidate();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        withLoop({ criteria: [{ kind: 'aiJudge', marker: null, judgeCriteria: [], judgeInstructions: null, modes: [] }] }),
        validate.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      const field = await screen.findByTestId('loop-criterion-judge-criteria-0');

      await user.click(field);
      fireEvent.change(field, { target: { value: 'Complete?\n\n  \nCites a source.\n' } });
      // Validate takes the focus, and the field's blur runs first.
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(validate.sent()).toMatchObject({
          harness: { loop: { criteria: [{ kind: 'aiJudge', judgeCriteria: ['Complete?', 'Cites a source.'] }] } },
        });
      });
    });

    it('says the judge model is not configured on an aiJudge criterion', async () => {
      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        withLoop({ criteria: [{ kind: 'aiJudge', marker: null, judgeCriteria: ['Complete?'], judgeInstructions: null, modes: [] }] }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      await waitFor(() => {
        expect(screen.getByTestId('loop-criterion-judge-0').textContent).toContain('No judge model is configured');
      });
    });

    it('turning the harness off says the loop is not saved, and the request carries none', async () => {
      const validate = captureValidate();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        withLoop({ criteria: [{ kind: 'completionMarker', marker: 'DONE', judgeCriteria: [], judgeInstructions: null, modes: [] }] }),
        validate.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByTestId('loop-section');
      await user.click(screen.getByLabelText('Enable harness features'));

      expect(screen.getByTestId('loop-dropped')).toBeTruthy();
      expect(screen.queryByTestId('loop-section')).toBeNull();

      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(validate.sent()).toMatchObject({ harness: null });
      });
    });

    it('a loop turned on from the console sends one criterion and the default outcomes', async () => {
      const validate = captureValidate();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/loop-criteria', catalog),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, harness: {} },
        }),
        validate.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.click(await screen.findByTestId('loop-enabled'));
      await user.type(screen.getByTestId('loop-criterion-marker-0'), 'ALL DONE');
      await user.type(screen.getByTestId('loop-max-iterations'), '3');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(validate.sent()).toMatchObject({
          harness: {
            loop: {
              criteria: [{ kind: 'completionMarker', marker: 'ALL DONE' }],
              maxIterations: 3,
              freshContextPerIteration: false,
              onExhausted: 'ReturnLastResponse',
              onCriterionError: 'ReturnLastResponse',
            },
          },
        });
      });
    });
  });

  it('shows an error note when Save fails', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      fixture('POST', 'api/agents', { title: 'Name already exists', detail: 'An agent named "demo" already exists.' }, 409),
    ]);

    const user = userEvent.setup();

    renderScreen(<AgentEditorScreen />);

    await user.type(await screen.findByTestId('agent-name'), 'demo');
    await user.type(screen.getByTestId('agent-model'), 'claude');
    await chooseProvider(user, 'anthropic');

    await user.click(screen.getByTestId('agent-save'));

    const alert = await screen.findByRole('alert');

    expect(alert.textContent).toContain('Name already exists');
  });

  // Retry is Save (or Validate) sent again from the form as it is NOW. The request leaves out what
  // it cannot hold (a seed that is not a safe integer, a schema that is not JSON), so a Retry from a
  // form the buttons refuse would store an agent without the field the user is still fixing.
  describe('Retry after a failed request', () => {
    type Sent = { model?: { seed?: number | null; responseFormat?: { schema?: unknown } | null } };

    /** A route that always fails and keeps every body it receives. */
    function failing(method: 'POST', pattern: string, sent: Sent[]): FixtureRoute {
      return {
        method,
        pattern,
        status: 503,
        handler: (_params, _url, body) => {
          sent.push(body as Sent);

          return { title: 'Store unavailable', status: 503 };
        },
      };
    }

    async function fillNewAgent(user: ReturnType<typeof userEvent.setup>): Promise<void> {
      await user.type(await screen.findByTestId('agent-name'), 'demo');
      await user.type(screen.getByTestId('agent-model'), 'claude');
      await chooseProvider(user, 'anthropic');
    }

    it('is not offered for a seed outside the safe integer range, and is again once the seed is fixed', async () => {
      const saves: Sent[] = [];

      restoreFetch = installApiMock([...baseOverrides(), failing('POST', 'api/agents', saves)]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen />);

      await fillNewAgent(user);
      await user.click(screen.getByText('Sampling and tool use'));

      const seed = screen.getByTestId('agent-seed');

      await user.type(seed, '7');
      await user.click(screen.getByTestId('agent-save'));

      // Nothing is wrong with the form yet, so the failure offers Retry.
      expect(await screen.findByTestId('error-retry')).toBeTruthy();
      expect(saves).toHaveLength(1);
      expect(saves[0]?.model?.seed).toBe(7);

      await user.clear(seed);
      await user.type(seed, '9007199254740993');

      await waitFor(() => {
        expect(screen.queryByTestId('error-retry')).toBeNull();
      });
      // The failure stays on screen; only the way to send it again with the seed dropped is gone.
      expect(screen.getByText(/Store unavailable/)).toBeTruthy();
      expect((screen.getByTestId('agent-save') as HTMLButtonElement).disabled).toBe(true);
      expect(saves).toHaveLength(1);

      await user.clear(seed);
      await user.type(seed, '8');
      await user.click(await screen.findByTestId('error-retry'));

      await waitFor(() => {
        expect(saves).toHaveLength(2);
      });
      expect(saves[1]?.model?.seed).toBe(8);
    });

    it('is not offered for a response schema that stopped being JSON, and is again once it parses', async () => {
      const saves: Sent[] = [];

      restoreFetch = installApiMock([...baseOverrides(), failing('POST', 'api/agents', saves)]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen />);

      await fillNewAgent(user);
      await user.selectOptions(screen.getByTestId('agent-response-format'), 'JsonSchema');

      const schema = screen.getByTestId('agent-response-schema');

      // `userEvent.type` reads `{` as key syntax; a change event puts the text in as it is.
      fireEvent.change(schema, { target: { value: '{"type":"object"}' } });
      await user.click(screen.getByTestId('agent-save'));

      expect(await screen.findByTestId('error-retry')).toBeTruthy();
      expect(saves).toHaveLength(1);
      expect(saves[0]?.model?.responseFormat?.schema).toEqual({ type: 'object' });

      fireEvent.change(schema, { target: { value: '{ not json' } });

      await waitFor(() => {
        expect(screen.queryByTestId('error-retry')).toBeNull();
      });
      expect(screen.getByText(/Store unavailable/)).toBeTruthy();
      expect(saves).toHaveLength(1);

      fireEvent.change(schema, { target: { value: '{"type":"string"}' } });
      await user.click(await screen.findByTestId('error-retry'));

      await waitFor(() => {
        expect(saves).toHaveLength(2);
      });
      expect(saves[1]?.model?.responseFormat?.schema).toEqual({ type: 'string' });
    });

    it('holds back the Retry of a failed Validate the same way', async () => {
      const validations: Sent[] = [];

      restoreFetch = installApiMock([...baseOverrides(), failing('POST', 'api/agents/validate', validations)]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen />);

      await fillNewAgent(user);
      await user.click(screen.getByText('Sampling and tool use'));

      const seed = screen.getByTestId('agent-seed');

      await user.type(seed, '7');
      await user.click(screen.getByTestId('agent-validate'));

      expect(await screen.findByTestId('error-retry')).toBeTruthy();
      expect(validations).toHaveLength(1);

      await user.clear(seed);
      await user.type(seed, '9007199254740993');

      await waitFor(() => {
        expect(screen.queryByTestId('error-retry')).toBeNull();
      });
      expect(screen.getByText(/Store unavailable/)).toBeTruthy();
      expect(validations).toHaveLength(1);

      await user.clear(seed);
      await user.type(seed, '8');
      await user.click(await screen.findByTestId('error-retry'));

      await waitFor(() => {
        expect(validations).toHaveLength(2);
      });
      expect(validations[1]?.model?.seed).toBe(8);
    });
  });
});
