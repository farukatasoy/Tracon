import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it } from 'vitest';
import { baseOverrides, fullDefinition } from '../../test/agent-editor-helpers';
import { fixture, installApiMock, type FixtureRoute } from '../../test/api-fixtures';
import { fireEvent, renderScreen, screen, waitFor, within } from '../../test/render';
import { AgentEditorScreen } from '../agent-editor';

const descriptor = { name: 'support', origin: 'Database', sourceName: 'database' };

let restoreFetch: () => void = () => undefined;

afterEach(() => {
  restoreFetch();
});

/** Opens the editor on a stored agent; `extra` routes answer ahead of the empty catalogues. */
function open(definition: Record<string, unknown>, extra: FixtureRoute[] = []): void {
  restoreFetch = installApiMock([
    ...extra,
    fixture('GET', 'api/agents/support', { descriptor, definition: { ...fullDefinition, ...definition } }),
    ...baseOverrides(),
  ]);

  renderScreen(<AgentEditorScreen name="support" />);
}

/** The stored definition is on screen: the form fills one render after the request answers. */
async function loaded(): Promise<void> {
  await waitFor(() => expect((screen.getByTestId('agent-name') as HTMLInputElement).value).toBe('support'));
}

const advanced = (): HTMLDetailsElement => screen.getByTestId('advanced-settings') as HTMLDetailsElement;

describe('the Advanced section', () => {
  it('starts closed when the definition uses none of it', async () => {
    open({});
    await loaded();

    expect(advanced().open).toBe(false);
  });

  it('opens by itself when the definition holds a value', async () => {
    open({ metadata: { owner: 'platform' } });
    await loaded();

    await waitFor(() => expect(advanced().open).toBe(true));
  });
});

describe('provider settings', () => {
  const save = () => screen.getByTestId('agent-save');
  const validate = () => screen.getByTestId('agent-validate');

  it('holds Save and Validate back while the text is not a JSON object', async () => {
    open({});
    await loaded();

    await waitFor(() => expect(save()).toHaveProperty('disabled', false));

    fireEvent.change(screen.getByTestId('agent-provider-settings'), { target: { value: '{"a":' } });

    expect(save()).toHaveProperty('disabled', true);
    expect(validate()).toHaveProperty('disabled', true);
    expect(screen.getByTestId('agent-provider-settings').getAttribute('aria-invalid')).toBe('true');

    fireEvent.change(screen.getByTestId('agent-provider-settings'), { target: { value: '{"a": 1}' } });

    expect(save()).toHaveProperty('disabled', false);
  });

  // A rejected save offers Retry, which sends the form as it is now. Text that stopped being JSON after the
  // rejection must not go out as the old settings.
  it('takes Retry away once the text stops being JSON', async () => {
    open({}, [{ method: 'PUT', pattern: 'api/agents/:name', handler: () => ({ title: 'refused' }), status: 400 }]);
    await loaded();

    await waitFor(() => expect(save()).toHaveProperty('disabled', false));
    await userEvent.setup().click(save());
    expect(await screen.findByTestId('error-retry')).toBeTruthy();

    fireEvent.change(screen.getByTestId('agent-provider-settings'), { target: { value: '{' } });

    expect(screen.queryByTestId('error-retry')).toBeNull();
  });

  it('warns that a number past 2^53 is rounded before it is sent', async () => {
    open({});
    await loaded();

    expect(screen.queryByTestId('provider-settings-unsafe')).toBeNull();

    fireEvent.change(screen.getByTestId('agent-provider-settings'), { target: { value: '{"seed": 9007199254740993}' } });

    expect(screen.getByTestId('provider-settings-unsafe')).toBeTruthy();

    fireEvent.change(screen.getByTestId('agent-provider-settings'), { target: { value: '{"id": "9007199254740993", "n": 9007199254740991}' } });

    expect(screen.queryByTestId('provider-settings-unsafe')).toBeNull();
  });
});

describe('response cache', () => {
  it('holds Save back for a lifetime that is not a length', async () => {
    open({ model: { ...fullDefinition.model, responseCache: { enabled: true, lifetime: '00:05:00' } } });
    await loaded();

    expect((screen.getByTestId('agent-response-cache-lifetime') as HTMLInputElement).value).toBe('300');

    for (const text of ['soon', '0', '-1']) {
      fireEvent.change(screen.getByTestId('agent-response-cache-lifetime'), { target: { value: text } });
      expect(screen.getByTestId('agent-save'), text).toHaveProperty('disabled', true);
    }

    fireEvent.change(screen.getByTestId('agent-response-cache-lifetime'), { target: { value: '00:10:00' } });
    await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
  });
});

describe('metadata', () => {
  it('holds Save back for a key used twice, a value with no key and a JSON value that does not parse', async () => {
    open({ metadata: { count: 3 } });
    await loaded();

    const user = userEvent.setup();
    const save = screen.getByTestId('agent-save');

    await waitFor(() => expect(save).toHaveProperty('disabled', false));

    fireEvent.change(screen.getByTestId('metadata-value-0'), { target: { value: '{' } });
    expect(save).toHaveProperty('disabled', true);

    fireEvent.change(screen.getByTestId('metadata-value-0'), { target: { value: '4' } });
    expect(save).toHaveProperty('disabled', false);

    await user.click(screen.getByTestId('add-metadata'));
    await user.type(screen.getByTestId('metadata-key-1'), 'count');
    expect(save).toHaveProperty('disabled', true);

    await user.clear(screen.getByTestId('metadata-key-1'));
    await user.type(screen.getByTestId('metadata-value-1'), 'orphan');
    expect(save).toHaveProperty('disabled', true);

    await user.click(screen.getByTestId('remove-metadata-1'));
    expect(save).toHaveProperty('disabled', false);
  });
});

describe('shared instructions block', () => {
  const agents = [
    { name: 'support', origin: 'Database' },
    { name: 'house-style', origin: 'Database' },
    { name: 'chained', origin: 'Database' },
    { name: 'from-code', origin: 'Code' },
  ];

  const details = [
    fixture('GET', 'api/agents/house-style', { descriptor: { ...descriptor, name: 'house-style' }, definition: { ...fullDefinition, name: 'house-style' } }),
    fixture('GET', 'api/agents/chained', {
      descriptor: { ...descriptor, name: 'chained' },
      definition: { ...fullDefinition, name: 'chained', sharedInstructionsName: 'house-style' },
    }),
  ];

  const options = (): string[] =>
    Array.from((screen.getByTestId('agent-shared-instructions') as HTMLSelectElement).options).map((option) => option.value);

  // A block may not reference another block, and a code agent is not in the definition store the server reads
  // the block from, so neither is offered.
  it('offers only stored agents that have no block of their own', async () => {
    open({}, [fixture('GET', 'api/agents', agents), ...details]);
    await loaded();

    fireEvent.click(within(advanced()).getByText('Advanced'));
    await waitFor(() => expect(options()).toStrictEqual(['', 'house-style']));
  });

  it('keeps a stored block on the list even when it is not offered', async () => {
    open({ sharedInstructionsName: 'gone' }, [fixture('GET', 'api/agents', agents), ...details]);
    await loaded();

    await waitFor(() => expect(options()).toStrictEqual(['', 'gone', 'house-style']));
    expect((screen.getByTestId('agent-shared-instructions') as HTMLSelectElement).value).toBe('gone');
  });
});

describe('MCP resources', () => {
  const servers = [{ name: 'wiki' }, { name: 'down' }];
  const routes: FixtureRoute[] = [
    fixture('GET', 'api/mcp-servers', servers),
    fixture('GET', 'api/mcp-servers/wiki/resources', [
      { uri: 'file:///a.md', name: 'Handbook' },
      { uri: 'file:///b.md', name: 'Policy' },
    ]),
    fixture('GET', 'api/mcp-servers/down/resources', { title: 'unreachable' }, 502),
  ];

  it('picks a resource from the list the server publishes', async () => {
    let sent: unknown;
    open({ mcpResourceUris: ['wiki:file:///a.md'] }, [
      ...routes,
      { method: 'PUT', pattern: 'api/agents/:name', handler: (_params, _url, body) => ((sent = body), {}) },
    ]);
    await loaded();

    const user = userEvent.setup();

    await waitFor(() => expect(screen.getByTestId('mcp-resource-uri-0').tagName).toBe('SELECT'));
    await user.selectOptions(screen.getByTestId('mcp-resource-uri-0'), 'file:///b.md');
    await user.click(screen.getByTestId('agent-save'));

    await waitFor(() => expect(sent).toBeDefined());
    expect((sent as { mcpResourceUris: string[] }).mcpResourceUris).toStrictEqual(['wiki:file:///b.md']);
  });

  it('keeps a stored URI the server no longer lists as a choice', async () => {
    open({ mcpResourceUris: ['wiki:file:///gone.md'] }, routes);
    await loaded();

    await waitFor(() => expect(screen.getByTestId('mcp-resource-uri-0').tagName).toBe('SELECT'));
    expect((screen.getByTestId('mcp-resource-uri-0') as HTMLSelectElement).value).toBe('file:///gone.md');
  });

  // A server that is down must not keep anyone from editing the agent.
  it('takes the URI as text when the server does not list its resources', async () => {
    open({ mcpResourceUris: ['down:file:///a.md'] }, routes);
    await loaded();

    await waitFor(() => expect(screen.getByTestId('mcp-resources-unlisted')).toBeTruthy());

    const input = screen.getByTestId('mcp-resource-uri-0');

    expect(input.tagName).toBe('INPUT');
    fireEvent.change(input, { target: { value: 'file:///typed.md' } });
    expect((input as HTMLInputElement).value).toBe('file:///typed.md');
    await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
  });
});

describe('a half-filled resource row', () => {
  it('holds Save back until it has a server and a URI', async () => {
    open({});
    await loaded();

    const user = userEvent.setup();

    await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
    await user.click(screen.getByTestId('add-mcp-resource'));
    expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', true);

    await user.type(screen.getByTestId('mcp-resource-server-0'), 'wiki');
    expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', true);
    expect(screen.getByTestId('mcp-resource-uri-0').getAttribute('aria-invalid')).toBe('true');
    expect(screen.getByText('A resource needs both a server and a URI.')).toBeTruthy();

    await user.type(screen.getByTestId('mcp-resource-uri-0'), 'file:///a.md');
    expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false);
    expect(screen.queryByText('A resource needs both a server and a URI.')).toBeNull();
  });

  it('does not hold back a stored row nobody changed', async () => {
    open({ mcpResourceUris: ['wiki:'] });
    await loaded();

    await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
    expect(screen.queryByText('A resource needs both a server and a URI.')).toBeNull();
  });
});

describe('the parameter rows of the agent', () => {
  it('hold Save back for an empty or a repeated name', async () => {
    open({});
    await loaded();

    const user = userEvent.setup();

    await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
    await user.click(screen.getByTestId('add-parameter'));
    expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', true);

    await user.type(screen.getByTestId('parameter-name-0'), 'who');
    expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false);

    await user.click(screen.getByTestId('add-parameter'));
    await user.type(screen.getByTestId('parameter-name-1'), 'who');
    expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', true);
  });
});

describe('the settings the screen does not edit', () => {
  it('are named above the form', async () => {
    open({ subAgents: { waitTimeout: '00:00:30' }, harness: { disableAgentSkillsProvider: true } });
    await loaded();

    const note = await screen.findByTestId('unedited-settings');

    expect(note.textContent).toContain('subAgents.waitTimeout');
    expect(note.textContent).toContain('harness.disableAgentSkillsProvider');
  });

  it('are not announced when there are none', async () => {
    open({});
    await loaded();

    expect(screen.queryByTestId('unedited-settings')).toBeNull();
  });
});

// Save and Validate are held back by a field nobody can see while its group is closed.
describe('a closed group that holds an error', () => {
  const heading = (group: string): HTMLElement => screen.getByTestId(group).querySelector('summary') as HTMLElement;

  it('says so on the Advanced heading until the error is gone', async () => {
    open({});
    await loaded();
    expect(within(heading('advanced-settings')).queryByText('Has an error')).toBeNull();

    fireEvent.click(screen.getByTestId('add-parameter'));
    // A row with no name keeps Save closed, also after the group is closed again.
    await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', true));
    advanced().open = false;

    expect(within(heading('advanced-settings')).getByText('Has an error')).toBeTruthy();

    fireEvent.click(screen.getByTestId('remove-parameter-0'));
    expect(within(heading('advanced-settings')).queryByText('Has an error')).toBeNull();
    await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
  });

  it('says so on the sampling heading for a seed that cannot be sent', async () => {
    open({});
    await loaded();

    fireEvent.change(screen.getByTestId('agent-seed'), { target: { value: '9007199254740993' } });
    expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', true);
    expect(within(heading('sampling-settings')).getByText('Has an error')).toBeTruthy();
    expect(within(heading('advanced-settings')).queryByText('Has an error')).toBeNull();

    fireEvent.change(screen.getByTestId('agent-seed'), { target: { value: '42' } });
    expect(within(heading('sampling-settings')).queryByText('Has an error')).toBeNull();
  });
});

describe('the summarization model', () => {
  const summarizer = {
    provider: 'openai',
    model: 'gpt-5.4-mini',
    temperature: 0.2,
    maxOutputTokens: 512,
    providerSettings: { 'openai.store': true },
    fallbacks: [{ provider: 'anthropic', model: 'claude' }],
  };

  /** Opens an agent with a summarization model; the returned function saves and gives the model that was sent. */
  async function openSummarizer(): Promise<() => Promise<unknown>> {
    const sent: { compaction?: { summarizationModel?: unknown } }[] = [];
    open({ compaction: { strategy: 'Summarization', triggerTokens: 1000, summarizationModel: summarizer } }, [
      {
        method: 'PUT',
        pattern: 'api/agents/:name',
        handler: (_params, _url, body) => {
          sent.push(body as (typeof sent)[number]);

          return { title: 'refused' };
        },
        status: 400,
      },
    ]);
    await loaded();
    await waitFor(() => expect((screen.getByLabelText('Summarization model name') as HTMLInputElement).value).toBe('gpt-5.4-mini'));

    return async () => {
      const before = sent.length;
      await waitFor(() => expect(screen.getByTestId('agent-save')).toHaveProperty('disabled', false));
      fireEvent.click(screen.getByTestId('agent-save'));
      await waitFor(() => expect(sent).toHaveLength(before + 1));

      return sent[before]?.compaction?.summarizationModel;
    };
  }

  const type = (label: RegExp | string, value: string): boolean =>
    fireEvent.change(screen.getByLabelText(label), { target: { value } });

  it('keeps the settings that have no field when its name changes', async () => {
    const save = await openSummarizer();

    type('Summarization model name', 'gpt-5.4-nano');

    expect(await save()).toStrictEqual({ ...summarizer, model: 'gpt-5.4-nano' });
  });

  // A provider setting carries the provider's own prefix, and the server refuses one that belongs to another provider.
  it('drops only the provider settings when its provider changes, and has them again with the stored provider', async () => {
    const save = await openSummarizer();
    expect(screen.getByText(/compaction\.summarizationModel\.providerSettings/)).toBeTruthy();

    type(/^Summarization model provider/, 'google');
    expect(await save()).toStrictEqual({ ...summarizer, provider: 'google', providerSettings: {} });
    expect(screen.queryByText(/compaction\.summarizationModel\.providerSettings/)).toBeNull();

    type(/^Summarization model provider/, 'OpenAI');
    expect(await save()).toStrictEqual({ ...summarizer, provider: 'OpenAI' });
  });

  it('keeps every setting when another strategy is chosen and the first one is chosen again', async () => {
    const save = await openSummarizer();
    const strategy = screen.getByLabelText('Compaction strategy');

    fireEvent.change(strategy, { target: { value: 'Truncation' } });
    expect(await save()).toStrictEqual(summarizer);

    fireEvent.change(strategy, { target: { value: 'Pipeline' } });
    expect((screen.getByLabelText('Summarization model name') as HTMLInputElement).value).toBe('gpt-5.4-mini');
    expect(await save()).toStrictEqual(summarizer);
  });

  it('is removed when both fields are empty, and keeps its settings while they are typed again', async () => {
    const save = await openSummarizer();

    type(/^Summarization model provider/, '');
    type('Summarization model name', '');
    expect(await save()).toBeNull();

    type(/^Summarization model provider/, 'openai');
    type('Summarization model name', 'gpt-5.4');
    expect(await save()).toStrictEqual({ ...summarizer, model: 'gpt-5.4' });
  });
});
