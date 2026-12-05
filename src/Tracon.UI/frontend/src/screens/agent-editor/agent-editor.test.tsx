import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock } from '../../test/api-fixtures';
import { fireEvent, renderScreen, screen, waitFor } from '../../test/render';
import { AgentEditorScreen } from '../agent-editor';
import { baseOverrides, chooseProvider, fullDefinition } from '../../test/agent-editor-helpers';

describe('AgentEditorScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  it('loads an existing definition into the form', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      fixture('GET', 'api/agents/:name', { descriptor: { name: 'support', origin: 'Database', sourceName: 'database' }, definition: fullDefinition }),
    ]);

    renderScreen(<AgentEditorScreen name="support" />);

    const nameInput = await screen.findByTestId('agent-name');

    await waitFor(() => {
      expect((nameInput as HTMLInputElement).value).toBe('support');
    });

    expect((screen.getByTestId('agent-instructions') as HTMLTextAreaElement).value).toBe('Be brief.');
    expect((screen.getByTestId('agent-model') as HTMLInputElement).value).toBe('claude');
  });

  it('turning web search on clears the old off switch a stored definition carries', async () => {
    // Web search is opt-in; a definition saved before it may still
    // carry disableWebSearch: true, and the server refuses both at once.
    let sent: { harness?: { enableWebSearch?: boolean; disableWebSearch?: boolean } } | undefined;

    restoreFetch = installApiMock([
      ...baseOverrides(),
      fixture('GET', 'api/agents/:name', {
        descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
        definition: { ...fullDefinition, harness: { disableWebSearch: true } },
      }),
      {
        method: 'POST',
        pattern: 'api/agents/validate',
        handler: (_params, _url, body) => {
          sent = body as typeof sent;

          return { valid: true, inconclusive: false, messages: [] };
        },
      },
    ]);

    const user = userEvent.setup();

    renderScreen(<AgentEditorScreen name="support" />);

    await user.click(await screen.findByLabelText('Enable web search'));
    await user.click(screen.getByTestId('agent-validate'));

    await waitFor(() => {
      expect(sent?.harness).toMatchObject({ enableWebSearch: true, disableWebSearch: false });
    });
  });

  // Conversation memory is one box and one choice in the context section.
  describe('conversation memory', () => {
    type Sent = { memory?: Record<string, unknown> | null };

    function validateInto(capture: (body: Sent) => void) {
      return {
        method: 'POST' as const,
        pattern: 'api/agents/validate',
        handler: (_params: unknown, _url: unknown, body: unknown) => {
          capture(body as Sent);

          return { valid: true, inconclusive: false, messages: [] };
        },
      };
    }

    function loadSupport(memory: unknown, capture: (body: Sent) => void) {
      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, memory },
        }),
        validateInto(capture),
      ]);
    }

    it('shows the search choice only while the box is checked and sends the choice made', async () => {
      let sent: Sent | undefined;
      loadSupport(null, (body) => (sent = body));
      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByLabelText('Remember the user across sessions');
      expect(screen.queryByTestId('agent-conversation-memory-search')).toBeNull();

      await user.click(screen.getByLabelText('Remember the user across sessions'));
      await user.selectOptions(screen.getByTestId('agent-conversation-memory-search'), 'OnDemand');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(sent?.memory).toMatchObject({ enableConversationMemory: true, conversationMemorySearch: 'OnDemand' });
      });
    });

    it('drops the search choice when the box is cleared, so no option is saved that changes nothing', async () => {
      let sent: Sent | undefined;
      loadSupport({ enableTodo: true, enableConversationMemory: true, conversationMemorySearch: 'OnDemand', conversationMemoryMaxResults: 4 }, (body) => (sent = body));
      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.click(await screen.findByLabelText('Remember the user across sessions'));
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(sent?.memory).toBeDefined();
      });

      expect(sent?.memory).toMatchObject({ enableTodo: true, enableConversationMemory: false });
      expect(sent?.memory).not.toHaveProperty('conversationMemorySearch');
      expect(sent?.memory).not.toHaveProperty('conversationMemoryMaxResults');
    });

    it('keeps the search limit an API client set when the box stays checked', async () => {
      let sent: Sent | undefined;
      loadSupport({ enableConversationMemory: true, conversationMemorySearch: 'BeforeEachTurn', conversationMemoryMaxResults: 4 }, (body) => (sent = body));
      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByLabelText('Remember the user across sessions');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(sent?.memory).toMatchObject({ enableConversationMemory: true, conversationMemoryMaxResults: 4 });
      });
    });
  });

  // The request fields and the tool-call loop are edited in the model section.
  describe('request fields and tool-call loop', () => {
    type Sent = { model?: Record<string, unknown> };

    function validateInto(capture: (body: Sent) => void) {
      return {
        method: 'POST' as const,
        pattern: 'api/agents/validate',
        handler: (_params: unknown, _url: unknown, body: unknown) => {
          capture(body as Sent);

          return { valid: true, inconclusive: false, messages: [] };
        },
      };
    }

    it('keeps both groups closed for a definition that sets none and opens them for one that does', async () => {
      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', { descriptor: { name: 'support', origin: 'Database', sourceName: 'database' }, definition: fullDefinition }),
      ]);

      const first = renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByTestId('agent-name');

      expect((screen.getByTestId('sampling-settings') as HTMLDetailsElement).open).toBe(false);
      expect((screen.getByTestId('tool-loop-settings') as HTMLDetailsElement).open).toBe(false);

      first.unmount();
      restoreFetch();

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: {
            ...fullDefinition,
            model: { ...fullDefinition.model, seed: 42, toolLoop: { allowConcurrentToolCalls: true, maximumConsecutiveErrors: null, terminateOnUnknownCalls: null } },
          },
        }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      await waitFor(() => {
        expect((screen.getByTestId('sampling-settings') as HTMLDetailsElement).open).toBe(true);
        expect((screen.getByTestId('tool-loop-settings') as HTMLDetailsElement).open).toBe(true);
      });
      expect((screen.getByTestId('agent-seed') as HTMLInputElement).value).toBe('42');
      expect((screen.getByTestId('tool-loop-concurrent') as HTMLInputElement).checked).toBe(true);
    });

    it('sends what was typed and leaves the rest null', async () => {
      let sent: Sent | undefined;

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', { descriptor: { name: 'support', origin: 'Database', sourceName: 'database' }, definition: { ...fullDefinition, toolNames: ['lookup'] } }),
        fixture('GET', 'api/tools', [{ name: 'lookup', description: 'Looks it up.', effect: 'ReadOnly', requiresApproval: false, runsOnClient: false }]),
        validateInto((body) => {
          sent = body;
        }),
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByTestId('agent-name');
      await user.click(screen.getByText('Sampling and tool use'));
      await user.type(screen.getByTestId('agent-seed'), '7');
      await user.type(screen.getByTestId('agent-top-k'), '40');
      await user.type(screen.getByTestId('agent-stop-sequences'), 'END{Enter}STOP');
      await user.selectOptions(screen.getByTestId('agent-tool-mode'), 'required:lookup');
      await user.selectOptions(screen.getByTestId('agent-allow-multiple-tool-calls'), 'false');
      await user.selectOptions(screen.getByTestId('agent-reasoning-output'), 'Summary');
      await user.click(screen.getByText('Tool-call loop'));
      await user.click(screen.getByTestId('tool-loop-concurrent'));
      await user.type(screen.getByTestId('tool-loop-max-errors'), '0');
      await user.selectOptions(screen.getByTestId('tool-loop-terminate-unknown'), 'true');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(sent?.model).toMatchObject({
          seed: 7,
          topK: 40,
          stopSequences: ['END', 'STOP'],
          toolMode: 'required:lookup',
          allowMultipleToolCalls: false,
          reasoningOutput: 'Summary',
          frequencyPenalty: null,
          presencePenalty: null,
          toolLoop: { allowConcurrentToolCalls: true, maximumConsecutiveErrors: 0, terminateOnUnknownCalls: true },
        });
      });
    });

    // A seed the browser cannot hold exactly is refused with an error, never rounded and sent.
    describe('seed range', () => {
      const SEED_ERROR = /Seed must be a whole number from -9007199254740991 to 9007199254740991/;

      it('refuses a typed seed outside the safe integer range, says why, and sends it nowhere', async () => {
        let sent: Sent | undefined;

        restoreFetch = installApiMock([
          ...baseOverrides(),
          fixture('GET', 'api/agents/:name', { descriptor: { name: 'support', origin: 'Database', sourceName: 'database' }, definition: fullDefinition }),
          validateInto((body) => {
            sent = body;
          }),
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        await screen.findByTestId('agent-name');
        await user.click(screen.getByText('Sampling and tool use'));

        const seed = screen.getByTestId('agent-seed');

        expect(screen.queryByText(SEED_ERROR)).toBeNull();

        await user.type(seed, '9007199254740993');

        expect(await screen.findByText(SEED_ERROR)).toBeTruthy();
        expect(seed.getAttribute('aria-invalid')).toBe('true');
        expect((screen.getByTestId('agent-validate') as HTMLButtonElement).disabled).toBe(true);
        expect((screen.getByTestId('agent-save') as HTMLButtonElement).disabled).toBe(true);

        // A seed inside the range clears the error and is sent as typed.
        await user.clear(seed);
        await user.type(seed, '9007199254740991');

        await waitFor(() => {
          expect(screen.queryByText(SEED_ERROR)).toBeNull();
        });
        expect(seed.getAttribute('aria-invalid')).toBeNull();

        await user.click(screen.getByTestId('agent-validate'));

        await waitFor(() => {
          expect(sent?.model?.seed).toBe(9007199254740991);
        });
      });

      it('flags a stored seed the browser read rounded, and does not save before it is replaced or cleared', async () => {
        // The server stores 9007199254740993; JSON.parse in the browser reads it as 9007199254740992.
        let sent: Sent | undefined;

        restoreFetch = installApiMock([
          ...baseOverrides(),
          fixture('GET', 'api/agents/:name', {
            descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
            definition: { ...fullDefinition, model: { ...fullDefinition.model, seed: JSON.parse('9007199254740993') as number } },
          }),
          validateInto((body) => {
            sent = body;
          }),
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        // The group opens by itself for a stored value, and the error is already on the field.
        expect(await screen.findByText(SEED_ERROR)).toBeTruthy();
        expect((screen.getByTestId('sampling-settings') as HTMLDetailsElement).open).toBe(true);
        expect((screen.getByTestId('agent-seed') as HTMLInputElement).value).toBe('9007199254740992');
        expect((screen.getByTestId('agent-save') as HTMLButtonElement).disabled).toBe(true);
        expect((screen.getByTestId('agent-validate') as HTMLButtonElement).disabled).toBe(true);

        // Editing another field does not let the rounded seed through.
        await user.type(screen.getByTestId('agent-display-name'), ' Two');

        expect((screen.getByTestId('agent-save') as HTMLButtonElement).disabled).toBe(true);

        // Replacing the seed does.
        await user.clear(screen.getByTestId('agent-seed'));
        await user.type(screen.getByTestId('agent-seed'), '7');

        await waitFor(() => {
          expect((screen.getByTestId('agent-save') as HTMLButtonElement).disabled).toBe(false);
        });

        await user.click(screen.getByTestId('agent-validate'));

        await waitFor(() => {
          expect(sent?.model?.seed).toBe(7);
        });
      });

      it('lets a stored seed be cleared, which sends no seed', async () => {
        let sent: Sent | undefined;

        restoreFetch = installApiMock([
          ...baseOverrides(),
          fixture('GET', 'api/agents/:name', {
            descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
            definition: { ...fullDefinition, model: { ...fullDefinition.model, seed: JSON.parse('9007199254740993') as number } },
          }),
          validateInto((body) => {
            sent = body;
          }),
        ]);

        const user = userEvent.setup();

        renderScreen(<AgentEditorScreen name="support" />);

        await screen.findByText(SEED_ERROR);
        await user.clear(screen.getByTestId('agent-seed'));
        await user.click(screen.getByTestId('agent-validate'));

        await waitFor(() => {
          expect(sent?.model).toBeDefined();
        });

        expect(sent?.model?.seed).toBeNull();
        expect(screen.queryByText(SEED_ERROR)).toBeNull();
      });
    });

    it('marks a hosted tool and does not offer it as a required tool', async () => {
      // The first matching route wins, so the screen's own fixtures come before the empty defaults.
      restoreFetch = installApiMock([
        fixture('GET', 'api/agents/:name', { descriptor: { name: 'support', origin: 'Database', sourceName: 'database' }, definition: { ...fullDefinition, toolNames: ['lookup', 'search'] } }),
        fixture('GET', 'api/tools', [
          { name: 'lookup', description: 'Looks it up.', effect: 'Read', requiresApproval: false, runsOnClient: false },
          { name: 'search', description: 'Searches the web.', effect: 'External', requiresApproval: false, runsOnClient: false, hostedKind: 'WebSearch' },
        ]),
        ...baseOverrides(),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      expect(await screen.findByText('hosted web search')).toBeTruthy();
      expect(screen.getByText(/A hosted tool runs on the model provider/)).toBeTruthy();

      await screen.findByTestId('agent-name');
      const options = Array.from((screen.getByTestId('agent-tool-mode') as HTMLSelectElement).options).map((option) => option.value);

      expect(options).toContain('required:lookup');
      expect(options).not.toContain('required:search');
    });

    it('keeps a tool mode that names a tool the definition no longer lists', async () => {
      let sent: Sent | undefined;

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, model: { ...fullDefinition.model, toolMode: 'required:retired' } },
        }),
        validateInto((body) => {
          sent = body;
        }),
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByTestId('agent-name');

      expect((screen.getByTestId('agent-tool-mode') as HTMLSelectElement).value).toBe('required:retired');

      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => {
        expect(sent?.model?.toolMode).toBe('required:retired');
      });
    });
  });

  it('defaults the provider for a new agent once the catalogue loads', async () => {
    restoreFetch = installApiMock(baseOverrides());

    renderScreen(<AgentEditorScreen />);

    await waitFor(() => {
      const providerSelect = screen.getByLabelText(/^Provider/) as HTMLSelectElement;

      expect(providerSelect.value).toBe('anthropic');
    });
  });

  it('shows the failure instead of an endless skeleton when the definition cannot be loaded', async () => {
    // A definition that does not resolve — another tenant's agent, a deleted
    // one, a store that is down. `ready` only ever turns true on SUCCESS, so
    // without an error branch this screen sat on `aria-busy` for ever.
    restoreFetch = installApiMock([
      ...baseOverrides(),
      fixture('GET', 'api/agents/support', { title: 'Agent not found', status: 404 }, 404),
    ]);

    renderScreen(<AgentEditorScreen name="support" />);

    const alert = await screen.findByRole('alert');

    expect(alert.textContent).toContain('Agent not found');
    expect(screen.getByTestId('error-retry')).toBeDefined();
    expect(screen.queryByRole('status')).toBeNull();
  });

  it('flags invalid JSON in the response schema and disables Validate/Save', async () => {
    restoreFetch = installApiMock(baseOverrides());

    const user = userEvent.setup();

    renderScreen(<AgentEditorScreen />);

    await user.type(await screen.findByTestId('agent-name'), 'demo');
    await user.type(screen.getByTestId('agent-model'), 'claude');
    await chooseProvider(user, 'anthropic');
    await user.selectOptions(screen.getByTestId('agent-response-format'), 'JsonSchema');

    const schema = screen.getByTestId('agent-response-schema');

    // `userEvent.type` parses `{`/`}` as special-key syntax; a raw DOM change
    // event is the right tool for pasting literal, syntactically invalid text.
    fireEvent.change(schema, { target: { value: '{ not json' } });

    expect(screen.getByRole('alert')).toHaveProperty('textContent', 'Not valid JSON.');
    expect((screen.getByTestId('agent-validate') as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByTestId('agent-save') as HTMLButtonElement).disabled).toBe(true);
  });

  it('shows the validation report after Validate succeeds', async () => {
    restoreFetch = installApiMock([
      ...baseOverrides(),
      fixture('POST', 'api/agents/validate', { valid: true, inconclusive: false, messages: [] }),
    ]);

    const user = userEvent.setup();

    renderScreen(<AgentEditorScreen />);

    await user.type(await screen.findByTestId('agent-name'), 'demo');
    await user.type(screen.getByTestId('agent-model'), 'claude');
    await chooseProvider(user, 'anthropic');

    await user.click(screen.getByTestId('agent-validate'));

    expect(await screen.findByText('Valid')).toBeTruthy();
  });

});
