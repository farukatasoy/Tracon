import { describe, expect, it } from 'vitest';
import type { AgentDefinition } from '../../lib/server-types';
import { enAgents } from '../../locales/en/agents';
import { trAgents } from '../../locales/tr/agents';
import { isIncompleteResource, uneditedSettings } from './advanced-fields';
import {
  emptyForm,
  fromDefinition,
  isValidSeed,
  isValidThreshold,
  toRequest,
  withDefaultProvider,
  withModes,
  type CompactionForm,
  type FormState,
} from './model';

describe('withDefaultProvider', () => {
  it('defaults to the first catalog provider when the form has none', () => {
    const next = withDefaultProvider(emptyForm, ['anthropic', 'openai']);

    expect(next.provider).toBe('anthropic');
  });

  it('leaves an empty form unchanged when the catalog is empty', () => {
    const next = withDefaultProvider(emptyForm, []);

    expect(next).toBe(emptyForm);
  });

  // The effect that loads an existing definition
  // and the effect that defaults the provider can both settle in the same
  // React commit. When that happens this function receives `current` as the
  // *already-loaded* form (the definition's real provider applied first),
  // not the stale pre-load form its own effect closed over. It must not
  // overwrite a provider that is already set, even though it differs from
  // the catalog's first entry.
  it('does not overwrite a provider already set by a concurrent update', () => {
    const loadedFromDefinition: typeof emptyForm = { ...emptyForm, provider: 'openai' };

    const next = withDefaultProvider(loadedFromDefinition, ['anthropic', 'google']);

    expect(next.provider).toBe('openai');
  });
});

// B01: the editor rebuilds the request from form state, and `PUT /api/agents`
// is a full replace — so a definition field the form never carries is not
// "left alone" by an edit, it is erased. Measured loss: `parameters`,
// `sharedInstructionsName`, the three `model` sub-fields, and a `memory` that
// only had vector search turned on.
describe('definition round trip', () => {
  const definition: AgentDefinition = {
    name: 'review-agent',
    displayName: 'Review Agent',
    description: 'Reviews pull requests.',
    instructions: 'Be brief.',
    model: {
      provider: 'openai',
      model: 'configured-model',
      temperature: null,
      maxOutputTokens: null,
      topP: null,
      fallbacks: [],
      providerSettings: { 'anthropic.promptCaching': true },
      responseCache: { enabled: true, lifetime: '00:05:00' },
      seed: 42,
      topK: 40,
      stopSequences: ['END', 'STOP'],
      frequencyPenalty: 0.25,
      presencePenalty: 0.5,
      toolMode: 'required:diff-tool',
      allowMultipleToolCalls: false,
      reasoningOutput: 'Summary',
      toolLoop: { allowConcurrentToolCalls: true, maximumConsecutiveErrors: 1, terminateOnUnknownCalls: false },
    },
    toolNames: ['diff-tool'],
    skillNames: [],
    // The order is the order the extensions run: the round trip must keep it.
    extensionNames: ['second-run', 'first-run'],
    callableAgents: [],
    subAgents: { waitTimeout: '00:00:30' },
    mcpResourceUris: ['docs:file:///handbook.md'],
    mcpSkills: [{ server: 'docs', name: 'handbook', contentSha256: 'd'.repeat(64) }, { server: 'docs', name: 'style', contentSha256: null }],
    memory: {
      enableFileMemory: false,
      enableTodo: false,
      enableTextSearch: false,
      enableVectorSearch: true,
      vectorCollection: 'internal-documents',
      enableConversationMemory: false,
      conversationMemorySearch: 'BeforeEachTurn',
    },
    metadata: { owner: 'platform-team' } as never,
    parameters: [{ name: 'tone', kind: 'Text', required: false }],
    sharedInstructionsName: 'shared-block',
    compaction: null,
    harness: null,
    origin: 'Database',
    version: 3,
  };

  const request = toRequest(fromDefinition(definition));

  it('keeps the fields the editor has no control for', () => {
    expect(request.parameters).toEqual(definition.parameters);
    expect(request.sharedInstructionsName).toBe('shared-block');
    expect(request.subAgents).toEqual(definition.subAgents);
    expect(request.mcpResourceUris).toEqual(definition.mcpResourceUris);
    expect(request.mcpSkills).toEqual(definition.mcpSkills);
    expect(request.metadata).toEqual(definition.metadata);
  });

  it('keeps the extension names in the order they run', () => {
    expect(request.extensionNames).toEqual(['second-run', 'first-run']);
  });

  it('keeps the model sub-fields the editor rebuilds around', () => {
    expect(request.model.providerSettings).toEqual(definition.model.providerSettings);
    expect(request.model.responseCache).toEqual(definition.model.responseCache);
  });

  // The sampling fields and the tool-call loop are the editor's own controls now,
  // so a definition that sets them must come back from the form as it went in.
  it('keeps the request fields and the tool-call loop the editor now has controls for', () => {
    expect(request.model.seed).toBe(42);
    expect(request.model.topK).toBe(40);
    expect(request.model.stopSequences).toEqual(['END', 'STOP']);
    expect(request.model.frequencyPenalty).toBe(0.25);
    expect(request.model.presencePenalty).toBe(0.5);
    expect(request.model.toolMode).toBe('required:diff-tool');
    expect(request.model.allowMultipleToolCalls).toBe(false);
    expect(request.model.reasoningOutput).toBe('Summary');
    expect(request.model.toolLoop).toEqual({
      allowConcurrentToolCalls: true,
      maximumConsecutiveErrors: 1,
      terminateOnUnknownCalls: false,
    });
  });

  it('sends the unset fields as null so the provider default applies', () => {
    const bare = toRequest(fromDefinition({ ...definition, model: { ...definition.model, seed: null, topK: null, stopSequences: null, frequencyPenalty: null, presencePenalty: null, toolMode: null, allowMultipleToolCalls: null, reasoningOutput: null, toolLoop: null } }));

    expect(bare.model.seed).toBeNull();
    expect(bare.model.topK).toBeNull();
    expect(bare.model.stopSequences).toBeNull();
    expect(bare.model.frequencyPenalty).toBeNull();
    expect(bare.model.presencePenalty).toBeNull();
    expect(bare.model.toolMode).toBeNull();
    expect(bare.model.allowMultipleToolCalls).toBeNull();
    expect(bare.model.reasoningOutput).toBeNull();
    expect(bare.model.toolLoop).toEqual({ allowConcurrentToolCalls: false, maximumConsecutiveErrors: null, terminateOnUnknownCalls: null });
  });

  it('writes one stop sequence per line and drops empty lines', () => {
    const form = { ...fromDefinition(definition), stopSequences: 'END\n\nSTOP\r\n' };

    expect(toRequest(form).model.stopSequences).toEqual(['END', 'STOP']);
    expect(toRequest({ ...form, stopSequences: '\n' }).model.stopSequences).toBeNull();
  });

  it('keeps a stop sequence exactly as typed, spaces included', () => {
    const form = { ...fromDefinition(definition), stopSequences: ' User:\nEND ' };

    expect(toRequest(form).model.stopSequences).toEqual([' User:', 'END ']);
  });

  // The text box holds one sequence per line: a stored sequence with a line break, or one that is only
  // whitespace, cannot be rebuilt from it. An edit of another field must not rewrite it.
  it('sends an untouched stop list as loaded, even one the text box cannot hold', () => {
    const awkward = ['\nUser:', '  ', 'a\r\nb'];
    const loaded = fromDefinition({ ...definition, model: { ...definition.model, stopSequences: awkward } });

    expect(toRequest({ ...loaded, description: 'edited elsewhere' }).model.stopSequences).toEqual(awkward);

    // Typing into the box takes the text as the new list.
    expect(toRequest({ ...loaded, stopSequences: 'END' }).model.stopSequences).toEqual(['END']);
  });

  // A half-filled remote skill row goes to the server, which refuses it, rather than disappearing.
  it('drops only an empty remote skill row and trims the others', () => {
    const form = {
      ...fromDefinition(definition),
      mcpSkills: [
        { server: ' docs ', name: ' handbook ', contentSha256: '  ' },
        { server: '', name: '', contentSha256: '' },
        { server: '', name: 'style', contentSha256: '' },
      ],
    };

    expect(toRequest(form).mcpSkills).toEqual([
      { server: 'docs', name: 'handbook', contentSha256: null },
      { server: '', name: 'style', contentSha256: null },
    ]);
  });

  // The read approval is the editor's own control. A definition that turned it off must come back
  // from the form as it went in; one that never set it must not grow the block.
  describe('skill settings', () => {
    it('keeps the setting a stored definition turned on', () => {
      const form = fromDefinition({ ...definition, skills: { disableReadApproval: true } });

      expect(form.skills.disableReadApproval).toBe(true);
      expect(toRequest(form).skills).toEqual({ disableReadApproval: true });
    });

    it('reads a definition without skill settings as the default and sends none', () => {
      expect(fromDefinition(definition).skills.disableReadApproval).toBeUndefined();
      expect(toRequest(fromDefinition(definition)).skills).toBeNull();
      expect(toRequest(fromDefinition({ ...definition, skills: null })).skills).toBeNull();
    });

    it('sends no block once the box is cleared, so the default approval applies again', () => {
      const form = { ...fromDefinition({ ...definition, skills: { disableReadApproval: true } }) };

      expect(toRequest({ ...form, skills: { ...form.skills, disableReadApproval: false } }).skills).toBeNull();
    });
  });

  // The workspace is the editor's own control. A definition that turned it on must come back from the form
  // as it went in; one that never set it must not grow the block.
  describe('workspace settings', () => {
    it('keeps the settings a stored definition turned on', () => {
      const stored = { enabled: true, readOnly: true, disableReadApproval: true };
      const form = fromDefinition({ ...definition, workspace: stored });

      expect(form.workspace).toEqual(stored);
      expect(toRequest(form).workspace).toEqual(stored);
    });

    it('reads a definition without a workspace as off and sends none', () => {
      expect(fromDefinition(definition).workspace.enabled).toBeUndefined();
      expect(toRequest(fromDefinition(definition)).workspace).toBeNull();
      expect(toRequest(fromDefinition({ ...definition, workspace: null })).workspace).toBeNull();
    });

    it('sends no block once every box is cleared, so the agent has no workspace again', () => {
      const form = fromDefinition({ ...definition, workspace: { enabled: true } });

      expect(toRequest({ ...form, workspace: { enabled: false, readOnly: false, disableReadApproval: false } }).workspace).toBeNull();
    });
  });

  // The call mode is the editor's own control; the wait limits beside it still are not.
  describe('sub-agent call mode', () => {
    it('reads a definition without sub-agent settings as background tasks and sends none', () => {
      const form = fromDefinition({ ...definition, subAgents: null });

      expect(form.subAgentCallMode).toBe('Background');
      expect(toRequest(form).subAgents).toBeNull();
    });

    it('sends the settings as loaded while the mode is not touched', () => {
      const stored = { waitTimeout: '00:00:30', callMode: 'Background' as const };

      expect(toRequest(fromDefinition({ ...definition, subAgents: stored })).subAgents).toEqual(stored);
    });

    it('turns tool mode on and keeps the wait limits the form has no control for', () => {
      const form = { ...fromDefinition(definition), subAgentCallMode: 'Tool' as const };

      expect(toRequest(form).subAgents).toEqual({ waitTimeout: '00:00:30', callMode: 'Tool' });
      expect(toRequest({ ...fromDefinition({ ...definition, subAgents: null }), subAgentCallMode: 'Tool' }).subAgents)
        .toEqual({ callMode: 'Tool' });
    });

    it('turns tool mode off by dropping the key, and the settings with it when nothing else is left', () => {
      const tool = { waitTimeout: '00:00:30', callMode: 'Tool' as const };
      const withLimits = { ...fromDefinition({ ...definition, subAgents: tool }), subAgentCallMode: 'Background' as const };
      const alone = { ...fromDefinition({ ...definition, subAgents: { callMode: 'Tool' } }), subAgentCallMode: 'Background' as const };

      // What the server sends back for a definition that set only the mode: the unset limits are null.
      const echoed = { ...fromDefinition({ ...definition, subAgents: { callMode: 'Tool', childDeadline: null, waitTimeout: null } }), subAgentCallMode: 'Background' as const };

      expect(toRequest(withLimits).subAgents).toEqual({ waitTimeout: '00:00:30' });
      expect(toRequest(alone).subAgents).toBeNull();
      expect(toRequest(echoed).subAgents).toBeNull();
    });
  });

  // The old predicate asked only about file/todo/text search, so a definition
  // whose sole memory feature was vector search serialized as `memory: null`.
  it('keeps a memory block that only has vector search turned on', () => {
    expect(request.memory).toEqual(definition.memory);
  });

  it('round-trips vector search with its knowledge collection', () => {
    const searching = {
      enableFileMemory: false,
      enableTodo: false,
      enableTextSearch: false,
      enableVectorSearch: true,
      vectorCollection: 'policies',
      enableConversationMemory: false,
      conversationMemorySearch: 'BeforeEachTurn' as const,
    };

    expect(toRequest(fromDefinition({ ...definition, memory: searching })).memory).toEqual(searching);
  });

  it('still drops a memory block in which nothing is turned on', () => {
    const nothingOn = {
      enableFileMemory: false,
      enableTodo: false,
      enableTextSearch: false,
      enableVectorSearch: false,
      // The server writes the default search mode into every block it returns.
      enableConversationMemory: false,
      conversationMemorySearch: 'BeforeEachTurn' as const,
    };

    const bare = toRequest(fromDefinition({ ...definition, memory: nothingOn }));

    expect(bare.memory).toBeNull();
  });

  it('keeps a memory block whose only setting is conversation memory', () => {
    const remembering = {
      enableFileMemory: false,
      enableTodo: false,
      enableTextSearch: false,
      enableVectorSearch: false,
      enableConversationMemory: true,
      conversationMemorySearch: 'OnDemand' as const,
      conversationMemoryMaxResults: 4,
    };

    const request = toRequest(fromDefinition({ ...definition, memory: remembering }));

    expect(request.memory).toEqual(remembering);
  });
});

// The server takes a 64-bit seed, a JavaScript number holds 53 bits exactly, and a number that does not fit
// comes back as another one. The form keeps the seed as text and never rounds it into a request.
describe('seed', () => {
  const withSeed = (seed: string) => ({ ...emptyForm, seed });
  const MAX_SAFE = '9007199254740991';

  it('sends a whole number inside the safe range as that number, the ends included', () => {
    expect(toRequest(withSeed('42')).model.seed).toBe(42);
    expect(toRequest(withSeed('-7')).model.seed).toBe(-7);
    expect(toRequest(withSeed('0')).model.seed).toBe(0);
    expect(toRequest(withSeed(' 42 ')).model.seed).toBe(42);
    expect(toRequest(withSeed('+5')).model.seed).toBe(5);
    expect(toRequest(withSeed(MAX_SAFE)).model.seed).toBe(Number.MAX_SAFE_INTEGER);
    expect(toRequest(withSeed(`-${MAX_SAFE}`)).model.seed).toBe(Number.MIN_SAFE_INTEGER);
  });

  it('does not send a seed outside the safe range, and says it is not valid', () => {
    for (const text of ['9007199254740992', '9007199254740993', '-9007199254740992', '3000000000000000000', '99999999999999999999']) {
      expect(isValidSeed(text), text).toBe(false);
      expect(toRequest(withSeed(text)).model.seed, text).toBeNull();
    }
  });

  it('does not send text that is not a whole number, and says it is not valid', () => {
    for (const text of ['1.5', 'abc', '12abc', '0x10', '1e3', '--1', '+-1', '++1', '+', '-', '1,000', '4 2']) {
      expect(isValidSeed(text), text).toBe(false);
      expect(toRequest(withSeed(text)).model.seed, text).toBeNull();
    }
  });

  it('treats an empty seed as not set', () => {
    for (const text of ['', '   ']) {
      expect(isValidSeed(text), text).toBe(true);
      expect(toRequest(withSeed(text)).model.seed, text).toBeNull();
    }
  });

  // The response is parsed before the form sees it: the server's 9007199254740993 reaches the form as the nearest
  // number, 9007199254740992. That number is not the stored seed, so it is never sent back.
  it('flags a stored seed the browser could not read exactly, and never sends the rounded number back', () => {
    const stored = JSON.parse('9007199254740993') as number;
    const form = fromDefinition({ ...definitionWithSeed(stored) });

    expect(form.seed).toBe('9007199254740992');
    expect(isValidSeed(form.seed)).toBe(false);
    expect(toRequest(form).model.seed).toBeNull();
  });

  it('flags a stored seed the browser writes with an exponent', () => {
    const form = fromDefinition(definitionWithSeed(JSON.parse('1000000000000000000000') as number));

    expect(form.seed).toBe('1e+21');
    expect(isValidSeed(form.seed)).toBe(false);
  });

  it('keeps a stored seed inside the safe range exactly', () => {
    const form = fromDefinition(definitionWithSeed(Number.MAX_SAFE_INTEGER));

    expect(isValidSeed(form.seed)).toBe(true);
    expect(toRequest(form).model.seed).toBe(Number.MAX_SAFE_INTEGER);
  });

  function definitionWithSeed(seed: number): AgentDefinition {
    return {
      name: 'seeded',
      instructions: 'Be brief.',
      model: { provider: 'openai', model: 'configured-model', fallbacks: [], seed },
      toolNames: [],
      skillNames: [],
      extensionNames: [],
      callableAgents: [],
      origin: 'Database',
      version: 1,
    } as unknown as AgentDefinition;
  }
});

describe('framework provider settings', () => {
  const base: AgentDefinition = {
    name: 'tuned',
    model: { provider: 'openai', model: 'configured-model' },
    toolNames: [],
    skillNames: [],
    callableAgents: [],
  } as unknown as AgentDefinition;

  it('keeps the context-window thresholds through the form', () => {
    const stored = {
      ...base,
      compaction: { strategy: 'ContextWindow', maxContextWindowTokens: 8000, toolEvictionThreshold: 0.4, truncationThreshold: null },
    } as unknown as AgentDefinition;

    expect(toRequest(fromDefinition(stored)).compaction).toStrictEqual(stored.compaction);
  });

  it('sends a typed threshold as a number, and none that was never set', () => {
    const form = {
      ...fromDefinition(base),
      compaction: { strategy: 'ContextWindow' as const },
      toolEvictionThreshold: '0.35',
    };

    expect(toRequest(form).compaction).toStrictEqual({ strategy: 'ContextWindow', toolEvictionThreshold: 0.35 });
  });

  it('sends no threshold with another strategy', () => {
    const form = { ...fromDefinition(base), compaction: { strategy: 'Truncation' as const }, toolEvictionThreshold: '0.4' };

    expect(toRequest(form).compaction).toStrictEqual({ strategy: 'Truncation' });
  });

  describe('when the strategy changes', () => {
    const summarization = {
      strategy: 'Summarization',
      triggerTokens: 1000,
      summarizationPrompt: 'Keep the decisions.',
      summarizationModel: { provider: 'openai', model: 'small', temperature: 0.2, providerSettings: { 'openai.store': true } },
    };
    const stored = { ...base, compaction: summarization } as unknown as AgentDefinition;
    const choose = (form: FormState, strategy: CompactionForm['strategy']): FormState => ({
      ...form,
      compaction: { ...form.compaction, strategy },
    });

    it('keeps the settings the new strategy has no control for, and names them', () => {
      const form = choose(fromDefinition(stored), 'Truncation');

      expect(toRequest(form).compaction).toStrictEqual({ ...summarization, strategy: 'Truncation' });
      expect(uneditedSettings(form)).toStrictEqual(['compaction.summarizationPrompt', 'compaction.summarizationModel']);
    });

    it('gives the stored settings back unchanged after a round trip', () => {
      const form = choose(choose(choose(fromDefinition(stored), 'ContextWindow'), 'None'), 'Summarization');

      expect(toRequest(form).compaction).toStrictEqual(summarization);
    });

    it('leaves the trigger behind for the context-window strategy, which would wait for it', () => {
      const sent = toRequest(choose(fromDefinition(stored), 'ContextWindow')).compaction;

      expect(sent).toStrictEqual({
        strategy: 'ContextWindow',
        summarizationPrompt: summarization.summarizationPrompt,
        summarizationModel: summarization.summarizationModel,
      });
    });

    it('leaves the thresholds behind for any other strategy, which the server refuses with them', () => {
      const contextWindow = { ...base, compaction: { strategy: 'ContextWindow', maxContextWindowTokens: 8000, toolEvictionThreshold: 0.4 } };
      const form = choose(fromDefinition(contextWindow as unknown as AgentDefinition), 'Truncation');

      expect(toRequest(form).compaction).toStrictEqual({ strategy: 'Truncation', maxContextWindowTokens: 8000 });
      expect(toRequest(choose(form, 'ContextWindow')).compaction).toStrictEqual(contextWindow.compaction);
    });

    it('does not send what was typed for the strategy that was left', () => {
      const typed = fromDefinition({ ...base, compaction: { strategy: 'SlidingWindow', triggerTurns: 4 } } as unknown as AgentDefinition);
      const form = choose({ ...typed, compaction: { ...typed.compaction, minimumPreservedTurns: 9 } }, 'Truncation');

      expect(toRequest(form).compaction).toStrictEqual({ strategy: 'Truncation', triggerTurns: 4 });
    });
  });

  it('names an example threshold that the form accepts, in both languages', () => {
    for (const messages of [enAgents, trAgents]) {
      const example = /\d+[.,]\d+/.exec(messages['agentEditor.thresholdError'])?.[0] ?? '';

      expect(example).not.toBe('');
      expect(isValidThreshold(example)).toBe(true);
    }
  });

  it('sends a threshold that is not a number as not set and flags it', () => {
    expect(isValidThreshold('abc')).toBe(false);
    expect(isValidThreshold('')).toBe(true);
    expect(isValidThreshold('0.5')).toBe(true);
  });

  it('sends no modes and no default for a mode list with no rows', () => {
    const form = { ...fromDefinition(base), harnessEnabled: true, harness: { modes: [], defaultMode: 'review' } };

    expect(toRequest(form).harness).toStrictEqual({});
  });

  it('keeps the default on its row through a rename and drops it with that row', () => {
    const harness = { modes: [{ name: 'review', instructions: 'x' }], defaultMode: 'review' };
    const form = fromDefinition({ ...base, harness } as unknown as AgentDefinition);

    expect(withModes(form, [{ name: 'check', instructions: 'x' }]).harness.defaultMode).toBe('check');
    expect(withModes(form, [], 0).harness.defaultMode).toBeNull();
  });

  it('drops a memory block in which only the default search timings are written', () => {
    const form = {
      ...fromDefinition(base),
      memory: { enableTextSearch: false, textSearchTime: 'BeforeEachTurn' as const, conversationMemorySearch: 'BeforeEachTurn' as const },
    };

    expect(toRequest(form).memory).toBeNull();
  });
});

// The fields the Advanced section edits. A save is a full replace, so each of them must come back from the
// form as the server stored it, whatever its shape, unless the person changed it.
describe('advanced fields', () => {
  const stored = {
    name: 'advanced',
    displayName: ' Advanced agent ',
    description: 'Answers.\n',
    instructions: 'Greet {{who}}.\n',
    instructionsByCulture: { tr: '  Selamla.  ' },
    model: {
      provider: 'openai',
      model: 'configured-model',
      fallbacks: [],
      providerSettings: {},
      responseFormat: { kind: 'Json', schemaName: ' unused ' },
      responseCache: { enabled: false, lifetime: '00:05:00' },
    },
    toolNames: [],
    skillNames: [],
    extensionNames: [],
    callableAgents: [],
    mcpResourceUris: ['docs:file:///a.md', 'no-separator', 'docs:'],
    metadata: { text: 'a', count: 3, nested: { list: [1, null] }, flag: false, none: null, numeric: '7' },
    parameters: [
      { name: 'who', kind: 'Text', required: true, defaultValue: '', description: '' },
      { name: 'n', kind: 'Number', required: false, defaultValue: null, description: null },
      { name: 'b', kind: 'Boolean', required: false },
    ],
    sharedInstructionsName: null,
    origin: 'Database',
    version: 1,
  } as unknown as AgentDefinition;

  const form = () => fromDefinition(stored);

  it('sends every advanced field back as stored when nothing is changed', () => {
    const request = toRequest(form());

    expect(request.parameters).toStrictEqual(stored.parameters);
    expect(request.metadata).toStrictEqual(stored.metadata);
    expect(request.mcpResourceUris).toStrictEqual(stored.mcpResourceUris);
    expect(request.sharedInstructionsName).toBeNull();
    expect(request.model.providerSettings).toStrictEqual({});
    expect(request.model.responseCache).toStrictEqual({ enabled: false, lifetime: '00:05:00' });
    expect(request.model.responseFormat).toStrictEqual(stored.model.responseFormat);
  });

  // The editor used to trim these on every save, so opening an agent and saving it rewrote the text.
  it('sends an untouched text field as stored, spaces and line ends included', () => {
    const request = toRequest(form());

    expect(request.displayName).toBe(' Advanced agent ');
    expect(request.description).toBe('Answers.\n');
    expect(request.instructions).toBe('Greet {{who}}.\n');
    expect(request.instructionsByCulture).toStrictEqual({ tr: '  Selamla.  ' });
  });

  it('trims a text field that was changed', () => {
    const changed = { ...form(), instructions: '  Greet {{who}} warmly.  ', description: ' Answers fast. ', displayName: '' };

    expect(toRequest(changed).instructions).toBe('Greet {{who}} warmly.');
    expect(toRequest(changed).description).toBe('Answers fast.');
    expect(toRequest(changed).displayName).toBeNull();
  });

  it('keeps a stored empty shared block name, and clears one that was picked', () => {
    const empty = fromDefinition({ ...stored, sharedInstructionsName: '' });

    expect(toRequest(empty).sharedInstructionsName).toBe('');
    expect(toRequest({ ...form(), sharedInstructionsName: 'house-style' }).sharedInstructionsName).toBe('house-style');
  });

  it('writes provider settings from the text and keeps the stored ones while the text is not a JSON object', () => {
    const settings = { 'anthropic.promptCaching': true, 'anthropic.thinking': { budget: 1024 } };
    const loaded = fromDefinition({ ...stored, model: { ...stored.model, providerSettings: settings } } as never);

    expect(toRequest(loaded).model.providerSettings).toStrictEqual(settings);
    expect(toRequest({ ...loaded, providerSettings: '{"openai.store": false}' }).model.providerSettings).toStrictEqual({ 'openai.store': false });
    expect(toRequest({ ...loaded, providerSettings: '  ' }).model.providerSettings).toStrictEqual({});

    for (const text of ['{', '[1]', '7', '"text"', 'null']) {
      expect(toRequest({ ...loaded, providerSettings: text }).model.providerSettings, text).toStrictEqual(settings);
    }
  });

  it('turns the response cache off without losing its lifetime, and reads seconds or a time span', () => {
    const loaded = form();

    expect(toRequest({ ...loaded, responseCache: { ...loaded.responseCache, enabled: true } }).model.responseCache)
      .toStrictEqual({ enabled: true, lifetime: '00:05:00' });
    expect(toRequest({ ...loaded, responseCacheLifetime: '90' }).model.responseCache)
      .toStrictEqual({ enabled: false, lifetime: '00:01:30' });
    expect(toRequest({ ...loaded, responseCacheLifetime: '1.00:00:00' }).model.responseCache)
      .toStrictEqual({ enabled: false, lifetime: '1.00:00:00' });
    // Empty leaves the lifetime out, so the server's default applies.
    expect(toRequest({ ...loaded, responseCacheLifetime: '' }).model.responseCache).toStrictEqual({ enabled: false });
    // Text that is not a length, and zero, keep what is stored: Save is off while the field says so.
    expect(toRequest({ ...loaded, responseCacheLifetime: 'soon' }).model.responseCache)
      .toStrictEqual({ enabled: false, lifetime: '00:05:00' });
    expect(toRequest({ ...loaded, responseCacheLifetime: '0' }).model.responseCache)
      .toStrictEqual({ enabled: false, lifetime: '00:05:00' });
  });

  it('keeps the type of an untouched metadata value and reads an edited one by its row', () => {
    const loaded = form();
    const rows = loaded.metadata.map((row) => (row.key === 'count' ? { ...row, value: '4' } : row));

    expect(toRequest({ ...loaded, metadata: rows }).metadata).toStrictEqual({ ...(stored.metadata as object), count: 4 });
    expect(
      toRequest({ ...loaded, metadata: [{ key: 'owner', value: '{"a":1}', json: false }] }).metadata,
    ).toStrictEqual({ owner: '{"a":1}' });
    expect(toRequest({ ...loaded, metadata: [{ key: '', value: '', json: false }] }).metadata).toStrictEqual({});
  });

  it('writes a resource as server and URI, and drops a row that was cleared', () => {
    const loaded = form();
    const rows = [
      { ...loaded.mcpResources[0]!, uri: 'file:///b.md' },
      { ...loaded.mcpResources[1]!, server: '', uri: '' },
      loaded.mcpResources[2]!,
      { server: ' wiki ', uri: ' wiki://home ', source: null },
      { server: '', uri: '', source: null },
    ];

    expect(toRequest({ ...loaded, mcpResources: rows }).mcpResourceUris)
      .toStrictEqual(['docs:file:///b.md', 'docs:', 'wiki:wiki://home']);
  });

  it('keeps a harness instruction typed or cleared in the form', () => {
    const loaded = fromDefinition({ ...stored, harness: { harnessInstructions: 'Plan first.' } } as never);

    expect(toRequest(loaded).harness?.harnessInstructions).toBe('Plan first.');
    expect(toRequest({ ...loaded, harness: { ...loaded.harness, harnessInstructions: null } }).harness?.harnessInstructions).toBeNull();
  });

  it('leaves only the sub-agent settings without a control', () => {
    expect(Object.keys(emptyForm.preserved)).toStrictEqual(['subAgents']);
  });
});

describe('settings the screen does not edit', () => {
  const base = {
    name: 'tuned',
    model: { provider: 'openai', model: 'configured-model' },
    toolNames: [],
    skillNames: [],
    callableAgents: [],
  } as unknown as AgentDefinition;

  it('names nothing for a definition that sets none of them', () => {
    expect(uneditedSettings(fromDefinition(base))).toStrictEqual([]);
    expect(
      uneditedSettings(
        fromDefinition({
          ...base,
          subAgents: { callMode: 'Tool', childDeadline: null, waitTimeout: null },
          harness: { disableAgentSkillsProvider: false, disableAgentModeProvider: false, disableWebSearch: false },
          memory: { enableConversationMemory: true, conversationMemoryMaxResults: null },
          compaction: {
            strategy: 'Summarization',
            summarizationModel: { provider: 'openai', model: 'm', providerSettings: {}, fallbacks: [], toolLoop: { allowConcurrentToolCalls: false } },
          },
        } as never),
      ),
    ).toStrictEqual([]);
  });

  it('names each stored setting that no control shows', () => {
    const names = uneditedSettings(
      fromDefinition({
        ...base,
        subAgents: { childDeadline: '00:00:10', waitTimeout: '00:00:30' },
        harness: {
          maxOutputTokens: 100,
          disableAgentSkillsProvider: true,
          disableAgentModeProvider: true,
          disableWebSearch: true,
          loop: { criteria: [{ kind: 'todoCompletion', modes: ['plan'] }] },
        },
        memory: { conversationMemoryMaxResults: 5, enableConversationMemory: true },
        compaction: {
          strategy: 'Summarization',
          maxContextWindowTokens: 1000,
          minimumPreservedTurns: 2,
          summarizationModel: { provider: 'openai', model: 'm', temperature: 0.5 },
        },
        workspace: { enabled: false, readOnly: true },
      } as never),
    );

    expect(names).toStrictEqual([
      'subAgents.childDeadline',
      'subAgents.waitTimeout',
      'harness.maxOutputTokens',
      'harness.disableAgentSkillsProvider',
      'harness.disableAgentModeProvider',
      'harness.disableWebSearch',
      'harness.loop.criteria.modes',
      'memory.conversationMemoryMaxResults',
      'compaction.minimumPreservedTurns',
      'compaction.maxContextWindowTokens',
      'compaction.summarizationModel.temperature',
      'workspace.readOnly',
    ]);
  });
});

// One changed row must not rewrite the rows beside it: each field goes back as stored unless it was changed.
describe('a change leaves the other stored values alone', () => {
  const stored = {
    name: 'spaced ',
    instructions: 'Be brief.',
    instructionsByCulture: { tr: ' Selamla. ', 'en-GB': '' },
    model: {
      provider: ' openai',
      model: 'configured-model ',
      fallbacks: [{ provider: '', model: ' kept ' }, { provider: 'anthropic ', model: 'claude' }],
      responseFormat: { kind: 'JsonSchema', schema: { type: 'object' }, schemaName: ' answer ', schemaDescription: ' d ' },
    },
    toolNames: [],
    skillNames: [],
    callableAgents: [],
    mcpSkills: [{ server: 'docs ', name: ' handbook', contentSha256: '' }],
    mcpResourceUris: ['docs :file:///a.md'],
  } as unknown as AgentDefinition;
  const form = () => fromDefinition(stored);

  it('keeps name, provider and model as stored until they are changed', () => {
    const request = toRequest(form());

    expect(request.name).toBe('spaced ');
    expect(request.model.provider).toBe(' openai');
    expect(request.model.model).toBe('configured-model ');
    expect(toRequest({ ...form(), model: ' other ' }).model.model).toBe('other');
    expect(toRequest({ ...form(), model: ' other ' }).model.provider).toBe(' openai');
  });

  it('keeps the other culture texts when one is changed', () => {
    const loaded = form();
    const rows = [...loaded.instructionsByCulture, { culture: ' de ', text: ' Hallo. ' }];

    expect(toRequest({ ...loaded, instructionsByCulture: rows }).instructionsByCulture)
      .toStrictEqual({ tr: ' Selamla. ', 'en-GB': '', de: 'Hallo.' });
  });

  it('keeps the schema name and description when another box of the format is changed', () => {
    const request = toRequest({ ...form(), responseFormatSchema: '{"type":"string"}' });

    expect(request.model.responseFormat?.schemaName).toBe(' answer ');
    expect(request.model.responseFormat?.schemaDescription).toBe(' d ');
    expect(toRequest({ ...form(), responseFormatSchemaName: ' reply ' }).model.responseFormat?.schemaName).toBe('reply');
  });

  it('keeps a stored fallback row and drops only a half-filled one added here', () => {
    const loaded = form();
    const rows = [...loaded.fallbacks, { provider: 'openai', model: '' }];

    expect(toRequest({ ...loaded, fallbacks: rows }).model.fallbacks).toStrictEqual(stored.model.fallbacks);
  });

  it('keeps a stored remote skill row when another is added', () => {
    const loaded = form();
    const rows = [...loaded.mcpSkills, { server: ' wiki ', name: ' page ', contentSha256: '' }];

    expect(toRequest({ ...loaded, mcpSkills: rows }).mcpSkills).toStrictEqual([
      stored.mcpSkills![0],
      { server: 'wiki', name: 'page', contentSha256: null },
    ]);
  });

  it('keeps the part of a resource that was not changed', () => {
    const loaded = form();
    const rows = [{ ...loaded.mcpResources[0]!, uri: ' file:///b.md ' }];

    expect(toRequest({ ...loaded, mcpResources: rows }).mcpResourceUris).toStrictEqual(['docs :file:///b.md']);
  });
});

describe('a half-filled MCP resource row', () => {
  it('is faulted unless it is a stored row nobody changed', () => {
    const stored = fromDefinition({
      name: 'a',
      model: { provider: 'p', model: 'm' },
      toolNames: [],
      skillNames: [],
      callableAgents: [],
      mcpResourceUris: ['wiki:', 'no-separator', 'wiki:file:///a.md'],
    } as unknown as AgentDefinition).mcpResources;

    expect(stored.map(isIncompleteResource)).toStrictEqual([false, false, false]);
    expect(isIncompleteResource({ ...stored[2]!, uri: '' })).toBe(true);
    expect(isIncompleteResource({ ...stored[0]!, server: 'other' })).toBe(true);
    expect(isIncompleteResource({ server: 'wiki', uri: '  ', source: null })).toBe(true);
    expect(isIncompleteResource({ server: '', uri: 'file:///a.md', source: null })).toBe(true);
    expect(isIncompleteResource({ server: '', uri: '', source: null })).toBe(true);
    expect(isIncompleteResource({ server: 'wiki', uri: 'file:///a.md', source: null })).toBe(false);
  });
});
