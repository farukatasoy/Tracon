import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock, type FixtureRoute } from '../../test/api-fixtures';
import { renderScreen, screen, waitFor, within } from '../../test/render';
import { AgentEditorScreen } from '../agent-editor';
import { baseOverrides, fullDefinition, providers } from '../../test/agent-editor-helpers';

describe('AgentEditorScreen sections', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
  });

  describe('callable agents section', () => {
    type Sent = { subAgents?: Record<string, unknown> | null };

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

    it('shows background tasks for a definition that sets no mode and sends none until it is changed', async () => {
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

      expect((screen.getByTestId('agent-call-mode') as HTMLSelectElement).value).toBe('Background');

      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(sent).toBeDefined());

      expect(sent?.subAgents ?? null).toBeNull();
    });

    it('sends the mode that was picked and keeps the wait limits the stored definition carries', async () => {
      let sent: Sent | undefined;

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, subAgents: { waitTimeout: '00:00:30' } },
        }),
        validateInto((body) => {
          sent = body;
        }),
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByTestId('agent-name');
      await user.selectOptions(screen.getByTestId('agent-call-mode'), 'Tool');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(sent?.subAgents).toEqual({ waitTimeout: '00:00:30', callMode: 'Tool' }));
    });

    it('loads the stored tool mode into the select', async () => {
      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, subAgents: { callMode: 'Tool' } },
        }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      await waitFor(() => {
        expect((screen.getByTestId('agent-call-mode') as HTMLSelectElement).value).toBe('Tool');
      });
    });
  });

  describe('skill read approval', () => {
    function withSkills(stored: { disableReadApproval?: boolean } | null) {
      return [
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', [{ name: 'house-style', description: 'How replies are worded.', enabled: true }]),
        fixture('GET', 'api/agent-extensions', []),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, skillNames: ['house-style'], skills: stored },
        }),
      ];
    }

    function captureValidate(): { route: FixtureRoute; sent: () => { skills?: { disableReadApproval?: boolean } | null } } {
      let body: { skills?: { disableReadApproval?: boolean } | null } = {};

      return {
        route: {
          method: 'POST',
          pattern: 'api/agents/validate',
          handler: (_params, _url, sent) => {
            body = sent as typeof body;

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
        sent: () => body,
      };
    }

    it('shows the box checked for a definition that turned the approval off', async () => {
      restoreFetch = installApiMock(withSkills({ disableReadApproval: true }));

      renderScreen(<AgentEditorScreen name="support" />);

      const box = await screen.findByLabelText(/Read skills without approval/);

      await waitFor(() => expect((box as HTMLInputElement).checked).toBe(true));
    });

    it('shows the box checked for a code-defined agent, which has no stored definition', async () => {
      restoreFetch = installApiMock([
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', [{ name: 'house-style', description: 'How replies are worded.', enabled: true }]),
        fixture('GET', 'api/agent-extensions', []),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: {
            name: 'support',
            origin: 'Code',
            sourceName: 'code',
            model: { provider: 'anthropic', model: 'claude' },
            toolNames: [],
            skillNames: ['house-style'],
            skills: { disableReadApproval: true },
            extensionNames: [],
            callableAgentNames: [],
          },
          definition: null,
        }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      const box = await screen.findByLabelText(/Read skills without approval/);

      await waitFor(() => expect((box as HTMLInputElement).checked).toBe(true));
    });

    it('writes the setting when the box is checked and none when it is not', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withSkills(null), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      const box = await screen.findByLabelText(/Read skills without approval/);

      expect((box as HTMLInputElement).checked).toBe(false);

      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(capture.sent().skills).toBeNull());

      await user.click(box);
      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(capture.sent().skills).toEqual({ disableReadApproval: true }));
    });
  });

  describe('skill picker', () => {
    it('lists every skill a run resolves, marks code and disk ones, and keeps a disabled one unselectable', async () => {
      restoreFetch = installApiMock([
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', [
          { name: 'disk-skill', description: 'Read from disk.', enabled: true, origin: 'Disk' },
          { name: 'house-style', description: 'How replies are worded.', enabled: true, origin: 'Database' },
          { name: 'invoices', description: 'Registered in code.', enabled: true, origin: 'Code' },
          { name: 'switched-off', description: 'Hides a disk skill.', enabled: false, origin: 'Database' },
        ]),
        fixture('GET', 'api/agent-extensions', []),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, skillNames: [] },
        }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      const disk = (await screen.findByText('disk-skill')).closest('label') as HTMLElement;
      expect(within(disk).getByText('disk')).toBeTruthy();
      expect((within(disk).getByRole('checkbox') as HTMLInputElement).disabled).toBe(false);

      const code = screen.getByText('invoices').closest('label') as HTMLElement;
      expect(within(code).getByText('code')).toBeTruthy();

      const stored = screen.getByText('house-style').closest('label') as HTMLElement;
      expect(within(stored).queryByText('stored')).toBeNull();

      const off = screen.getByText('switched-off').closest('label') as HTMLElement;
      expect((within(off).getByRole('checkbox') as HTMLInputElement).disabled).toBe(true);
      expect(screen.queryByText('No skill is available to this tenant.')).toBeNull();
    });
  });

  describe('session workspace', () => {
    type Sent = { workspace?: { enabled?: boolean; readOnly?: boolean; disableReadApproval?: boolean } | null };

    function withWorkspace(stored: NonNullable<Sent['workspace']> | null) {
      return [
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', []),
        fixture('GET', 'api/agent-extensions', []),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, workspace: stored },
        }),
      ];
    }

    function captureValidate(): { route: FixtureRoute; sent: () => Sent } {
      let body: Sent = {};

      return {
        route: {
          method: 'POST',
          pattern: 'api/agents/validate',
          handler: (_params, _url, sent) => {
            body = sent as Sent;

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
        sent: () => body,
      };
    }

    it('shows the three boxes for a definition that has a read-only workspace with no read approval', async () => {
      restoreFetch = installApiMock(withWorkspace({ enabled: true, readOnly: true, disableReadApproval: true }));

      renderScreen(<AgentEditorScreen name="support" />);

      await waitFor(() => expect((screen.getByTestId('agent-workspace-enabled') as HTMLInputElement).checked).toBe(true));
      expect((screen.getByTestId('agent-workspace-read-only') as HTMLInputElement).checked).toBe(true);
      expect((screen.getByTestId('agent-workspace-disable-read-approval') as HTMLInputElement).checked).toBe(true);
    });

    it('shows the workspace of a code-defined agent, which has no stored definition', async () => {
      restoreFetch = installApiMock([
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', []),
        fixture('GET', 'api/agent-extensions', []),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: {
            name: 'support',
            origin: 'Code',
            sourceName: 'code',
            model: { provider: 'anthropic', model: 'claude' },
            toolNames: [],
            skillNames: [],
            workspace: { enabled: true, disableReadApproval: true },
            extensionNames: [],
            callableAgentNames: [],
          },
          definition: null,
        }),
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      await waitFor(() => expect((screen.getByTestId('agent-workspace-enabled') as HTMLInputElement).checked).toBe(true));
      expect((screen.getByTestId('agent-workspace-disable-read-approval') as HTMLInputElement).checked).toBe(true);
    });

    it('hides the two options while the workspace is off', async () => {
      restoreFetch = installApiMock(withWorkspace(null));

      renderScreen(<AgentEditorScreen name="support" />);

      const enabled = await screen.findByTestId('agent-workspace-enabled');

      expect((enabled as HTMLInputElement).checked).toBe(false);
      expect(screen.queryByTestId('agent-workspace-read-only')).toBeNull();
      expect(screen.queryByTestId('agent-workspace-disable-read-approval')).toBeNull();
    });

    it('writes the settings that are on, and none once the workspace is turned off again', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withWorkspace(null), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.click(await screen.findByTestId('agent-workspace-enabled'));
      await user.click(screen.getByTestId('agent-workspace-read-only'));
      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(capture.sent().workspace).toEqual({ enabled: true, readOnly: true }));

      await user.click(screen.getByTestId('agent-workspace-disable-read-approval'));
      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(capture.sent().workspace).toEqual({ enabled: true, readOnly: true, disableReadApproval: true }));

      // Turning the workspace off drops the two options with it: they would change nothing.
      await user.click(screen.getByTestId('agent-workspace-enabled'));
      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(capture.sent().workspace).toBeNull());
    });
  });

  describe('knowledge search', () => {
    type Sent = { memory?: { enableVectorSearch?: boolean; vectorCollection?: string | null } | null };

    const collections = [{ name: 'policies', sourceCount: 2 }];
    const searchBox = 'Search a knowledge collection';

    function editor(memory: Sent['memory'], ...routes: FixtureRoute[]): { sent: () => Sent } {
      let body: Sent = {};

      restoreFetch = installApiMock([
        ...routes,
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', []),
        fixture('GET', 'api/agent-extensions', []),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, memory },
        }),
        {
          method: 'POST',
          pattern: 'api/agents/validate',
          handler: (_params, _url, sent) => {
            body = sent as Sent;

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
      ]);

      renderScreen(<AgentEditorScreen name="support" />);

      return { sent: () => body };
    }

    it('writes the switch and the chosen collection, and drops the collection with the switch', async () => {
      const user = userEvent.setup();
      const { sent } = editor(null, fixture('GET', 'api/knowledge', collections));

      await user.click(await screen.findByRole('checkbox', { name: searchBox }));
      const select = await screen.findByTestId('agent-vector-collection');
      await waitFor(() => expect(select.querySelector('option[value="policies"]')).not.toBeNull());
      await user.selectOptions(select, 'policies');
      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(sent().memory).toEqual({ enableVectorSearch: true, vectorCollection: 'policies' }));

      await user.click(screen.getByRole('checkbox', { name: searchBox }));
      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(sent().memory).toBeNull());
    });

    it('shows a stored collection the server does not list, and the agent name as the empty choice', async () => {
      editor({ enableVectorSearch: true, vectorCollection: 'archive' }, fixture('GET', 'api/knowledge', collections));

      const select = (await screen.findByTestId('agent-vector-collection')) as HTMLSelectElement;
      await waitFor(() => expect(select.querySelector('option[value="policies"]')).not.toBeNull());

      expect(select.value).toBe('archive');
      expect(select.querySelector('option[value=""]')?.textContent).toContain('support');
    });

    it('keeps a text field when the collections cannot be listed', async () => {
      const user = userEvent.setup();
      const { sent } = editor(null, {
        method: 'GET',
        pattern: 'api/knowledge',
        handler: () =>
          new Response(JSON.stringify({ title: 'Knowledge base not supported' }), {
            status: 501,
            headers: { 'Content-Type': 'application/problem+json' },
          }),
      });

      await user.click(await screen.findByRole('checkbox', { name: searchBox }));
      await user.type(await screen.findByRole('textbox', { name: /^Knowledge collection/ }), 'handbooks');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(sent().memory).toEqual({ enableVectorSearch: true, vectorCollection: 'handbooks' }));
    });
  });

  describe('extensions section', () => {
    const registered = [
      { name: 'audit', description: 'Records every model call.' },
      { name: 'policy', description: null },
    ];

    function withExtensions(stored: string[]) {
      return [
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', []),
        fixture('GET', 'api/agent-extensions', registered),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database', extensionNames: stored },
          definition: { ...fullDefinition, extensionNames: stored },
        }),
      ];
    }

    function captureValidate(): { route: FixtureRoute; sent: () => { extensionNames?: string[] } } {
      let body: { extensionNames?: string[] } = {};

      return {
        route: {
          method: 'POST',
          pattern: 'api/agents/validate',
          handler: (_params, _url, sent) => {
            body = sent as typeof body;

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
        sent: () => body,
      };
    }

    it('lists what the host registered, with the description when there is one', async () => {
      restoreFetch = installApiMock(withExtensions([]));

      renderScreen(<AgentEditorScreen name="support" />);

      expect(await screen.findByText('audit')).toBeTruthy();
      expect(screen.getByText('Records every model call.')).toBeTruthy();
      expect(screen.getByText('policy')).toBeTruthy();
      expect(screen.queryAllByRole('checkbox', { checked: true })).toHaveLength(0);
    });

    it('sends the checked names in the order they were checked', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withExtensions([]), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.click(await screen.findByLabelText('policy'));
      await user.click(screen.getByLabelText(/^audit/));
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().extensionNames).toEqual(['policy', 'audit']));
    });

    it('shows a name the host no longer registers and lets the user remove it', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withExtensions(['audit', 'retired']), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      expect(await screen.findByText('Not registered')).toBeTruthy();

      await user.click(screen.getByLabelText(/^retired/));
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().extensionNames).toEqual(['audit']));
      expect(screen.queryByText('Not registered')).toBeNull();
    });

    it('keeps the names of a code-defined agent, which has no stored definition', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', []),
        fixture('GET', 'api/agent-extensions', registered),
        fixture('GET', 'api/agents', []),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name', {
          descriptor: {
            name: 'support',
            origin: 'Code',
            sourceName: 'code',
            model: { provider: 'anthropic', model: 'claude' },
            toolNames: [],
            skillNames: [],
            extensionNames: ['audit'],
            callableAgentNames: [],
          },
          definition: null,
        }),
        capture.route,
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await waitFor(() => expect((screen.getByLabelText(/^audit/) as HTMLInputElement).checked).toBe(true));
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().extensionNames).toEqual(['audit']));
    });

    it('says how to add one when nothing is registered', async () => {
      restoreFetch = installApiMock(baseOverrides());

      renderScreen(<AgentEditorScreen />);

      expect(await screen.findByText('AddAgentExtension(...)')).toBeTruthy();
    });
  });

  describe('callable agents', () => {
    type Sent = { callableAgents?: Array<{ name: string; version: number | null }> };

    const listed = [
      { name: 'researcher', origin: 'Database', sourceName: 'database', description: 'Finds sources.', version: 3 },
      { name: 'coded-helper', origin: 'Code', sourceName: 'code', description: 'Defined in code.', version: 1 },
    ];
    const versionsOfResearcher = [3, 2, 1].map((version) => ({ ...fullDefinition, name: 'researcher', version }));

    function withCallable(callableAgents: unknown[]): FixtureRoute[] {
      return [
        fixture('GET', 'api/tools', []),
        fixture('GET', 'api/skills', []),
        fixture('GET', 'api/agent-extensions', []),
        fixture('GET', 'api/agents', listed),
        fixture('GET', 'api/models', providers),
        fixture('GET', 'api/agents/:name/versions', versionsOfResearcher),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, callableAgents },
        }),
      ];
    }

    function captureValidate(): { route: FixtureRoute; sent: () => Sent } {
      let body: Sent = {};

      return {
        route: {
          method: 'POST',
          pattern: 'api/agents/validate',
          handler: (_params, _url, sent) => {
            body = sent as Sent;

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
        sent: () => body,
      };
    }

    it('sends a callable agent with no version when none is chosen', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withCallable([]), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.click(await screen.findByLabelText(/^researcher/));
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().callableAgents).toEqual([{ name: 'researcher', version: null }]));
    });

    it('pins a callable agent to a version it has and sends the pin', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withCallable([{ name: 'researcher', version: null }]), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      const select = (await screen.findByTestId('agent-callable-version-researcher')) as HTMLSelectElement;

      await waitFor(() => expect(Array.from(select.options).map((option) => option.textContent)).toEqual(['Current version', 'v3', 'v2', 'v1']));

      await user.selectOptions(select, '2');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().callableAgents).toEqual([{ name: 'researcher', version: 2 }]));
    });

    it('shows a stored pin and sends it back unchanged', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withCallable([{ name: 'researcher', version: 1 }]), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      const select = (await screen.findByTestId('agent-callable-version-researcher')) as HTMLSelectElement;

      await waitFor(() => expect(select.value).toBe('1'));
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().callableAgents).toEqual([{ name: 'researcher', version: 1 }]));
    });

    it('drops the pin when the user goes back to the current version', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withCallable([{ name: 'researcher', version: 1 }]), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await user.selectOptions(await screen.findByTestId('agent-callable-version-researcher'), '');
      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().callableAgents).toEqual([{ name: 'researcher', version: null }]));
    });

    it('offers no version for an agent defined in code, which keeps none', async () => {
      restoreFetch = installApiMock(withCallable([{ name: 'coded-helper', version: null }]));

      renderScreen(<AgentEditorScreen name="support" />);

      await waitFor(() => expect((screen.getByLabelText(/^coded-helper/) as HTMLInputElement).checked).toBe(true));

      expect(screen.queryByTestId('agent-callable-version-coded-helper')).toBeNull();
    });

    it('shows a pin the agent no longer lists as not found and keeps it selectable', async () => {
      const capture = captureValidate();

      restoreFetch = installApiMock([...withCallable([{ name: 'researcher', version: 9 }]), capture.route]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      const select = (await screen.findByTestId('agent-callable-version-researcher')) as HTMLSelectElement;

      await waitFor(() => expect(Array.from(select.options).map((option) => option.textContent)).toContain('Version 9 (not found)'));

      await user.click(screen.getByTestId('agent-validate'));

      await waitFor(() => expect(capture.sent().callableAgents).toEqual([{ name: 'researcher', version: 9 }]));
    });
  });

  describe('operating modes', () => {
    type Sent = { harness?: { modes?: { name: string }[]; defaultMode?: string | null } | null };

    async function openWithModes(modes: string[], defaultMode: string) {
      let sent: Sent | undefined;

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, harness: { modes: modes.map((name) => ({ name, instructions: name })), defaultMode } },
        }),
        {
          method: 'POST' as const,
          pattern: 'api/agents/validate',
          handler: (_params: unknown, _url: unknown, body: unknown) => {
            sent = body as Sent;

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);
      await screen.findByTestId('agent-default-mode');

      return {
        user,
        picked: () => (screen.getByTestId('agent-default-mode') as HTMLSelectElement).selectedOptions[0]?.textContent,
        async validated() {
          sent = undefined;
          await user.click(screen.getByTestId('agent-validate'));
          await waitFor(() => expect(sent).toBeDefined());

          return sent!.harness;
        },
      };
    }

    it('keeps the default on its row while another name passes through the default name', async () => {
      const editor = await openWithModes(['review'], 'review');

      await editor.user.click(screen.getByTestId('agent-add-mode'));
      await editor.user.type(screen.getByTestId('agent-mode-name-1'), 'reviewer');

      expect(editor.picked()).toBe('review');
      expect((await editor.validated())?.defaultMode).toBe('review');
    });

    it('keeps the default on the renamed row when its name passes through the name of another row', async () => {
      const editor = await openWithModes(['rev', 'review'], 'rev');

      await editor.user.type(screen.getByTestId('agent-mode-name-0'), 'iewer');

      expect(editor.picked()).toBe('reviewer');
      expect((await editor.validated())?.defaultMode).toBe('reviewer');
    });

    it('moves the default with its row when a row above it is removed, and drops it with its own row', async () => {
      const editor = await openWithModes(['plan', 'review', 'write'], 'review');

      await editor.user.click(screen.getAllByRole('button', { name: 'Remove mode' })[0]!);

      expect(editor.picked()).toBe('review');
      expect((await editor.validated())?.defaultMode).toBe('review');

      await editor.user.click(screen.getAllByRole('button', { name: 'Remove mode' })[0]!);

      expect((await editor.validated())?.defaultMode).toBeNull();
    });
  });

  describe('MCP skills section', () => {
    it('adds a row, warns about the read approval and sends the reference', async () => {
      let sent: { mcpSkills?: unknown } | undefined;

      restoreFetch = installApiMock([
        ...baseOverrides(),
        fixture('GET', 'api/agents/:name', {
          descriptor: { name: 'support', origin: 'Database', sourceName: 'database' },
          definition: { ...fullDefinition, skills: { disableReadApproval: true } },
        }),
        {
          method: 'POST' as const,
          pattern: 'api/agents/validate',
          handler: (_params: unknown, _url: unknown, body: unknown) => {
            sent = body as { mcpSkills?: unknown };

            return { valid: true, inconclusive: false, messages: [] };
          },
        },
      ]);

      const user = userEvent.setup();

      renderScreen(<AgentEditorScreen name="support" />);

      await screen.findByTestId('agent-name');
      expect(screen.queryByRole('alert')).toBeNull();

      await user.click(screen.getByTestId('add-mcp-skill'));
      await user.type(screen.getByTestId('mcp-skill-server-0'), 'docs');
      await user.type(screen.getByTestId('mcp-skill-name-0'), 'handbook');

      expect(screen.getByRole('alert').textContent).toContain('cannot be combined');

      await user.click(screen.getByTestId('agent-validate'));
      await waitFor(() => expect(sent?.mcpSkills).toEqual([{ server: 'docs', name: 'handbook', contentSha256: null }]));

      await user.click(screen.getByTestId('remove-mcp-skill-0'));
      expect(screen.queryByTestId('mcp-skill-server-0')).toBeNull();
    });
  });
});
