import type {
  AgentDefinitionRequest,
  AgentModeSettings,
  AgentParameter,
  AgentResponseFormat,
  CompactionSettings,
  CompactionStrategyKind,
  HarnessSettings,
  McpSkillReference,
  MemorySettings,
  ModelBinding,
  ModelFallback,
  ResponseCacheSettings,
  SkillSettings,
  WorkspaceSettings,
} from '@tracon/client';
// The definition READ back from the server, not the generated shape: the
// generated one marks fields optional that a response always carries.
import type { AgentDefinition, CallableAgentReference } from '../../lib/server-types';
import { keepStored, trimUnlessStored } from '../../lib/stored-text';
import { timeoutText } from '../../lib/workflow-steps';
import {
  fromMcpResource,
  metadataRows,
  providerSettingsText,
  shownCompaction,
  summarizationModelToSend,
  toMcpResourceUris,
  toMetadata,
  toProviderSettings,
  toResponseCache,
  unshownCompaction,
  type McpResourceRow,
  type MetadataRow,
} from './advanced-fields';

export const REASONING_EFFORTS = ['', 'None', 'Low', 'Medium', 'High', 'ExtraHigh'] as const;

export const REASONING_OUTPUTS = ['', 'None', 'Summary', 'Full'] as const;

/** The tool modes that take no tool name. `required:<tool>` is built from the definition's tool list. */
export const TOOL_MODES = ['', 'auto', 'none', 'required'] as const;

/** A setting that is on, off, or left to the provider (an unset `boolean | null`). */
export const TRI_STATES = ['', 'true', 'false'] as const;
export type TriState = (typeof TRI_STATES)[number];

export function toTriState(value: boolean | null | undefined): TriState {
  return value === true ? 'true' : value === false ? 'false' : '';
}

function fromTriState(value: TriState): boolean | null {
  return value === 'true' ? true : value === 'false' ? false : null;
}

/**
 * One stop sequence per line; empty lines are dropped and a form with none sends `null`. A line is
 * kept exactly as typed: a stop sequence may start or end with a space.
 */
function toStopSequences(text: string): string[] | null {
  const sequences = text
    .split('\n')
    .map((line) => line.replace(/\r$/, ''))
    .filter((line) => line.length > 0);

  return sequences.length > 0 ? sequences : null;
}

/**
 * The stop sequences to send. A list the person did not touch is sent as it was loaded: the text box
 * holds one sequence per line, so a stored sequence that contains a line break, or that is only
 * whitespace, would come back changed if it were rebuilt from the text.
 */
function stopSequencesToSend(form: FormState): string[] | null {
  const source = form.stopSequencesSource;

  return source !== null && form.stopSequences === source.join('\n') ? source : toStopSequences(form.stopSequences);
}

export const RESPONSE_FORMAT_KINDS = ['', 'Text', 'Json', 'JsonSchema'] as const;
export type ResponseFormatKindOption = (typeof RESPONSE_FORMAT_KINDS)[number];

/** How an agent calls its callable agents: framework background tasks, or one tool for each agent. */
export const SUB_AGENT_CALL_MODES = ['Background', 'Tool'] as const;
export type SubAgentCallModeOption = (typeof SUB_AGENT_CALL_MODES)[number];

/** When an agent searches its conversation memory: before every turn, or when the model asks. */
export const CONVERSATION_MEMORY_SEARCHES = ['BeforeEachTurn', 'OnDemand'] as const;
export type ConversationMemorySearchOption = (typeof CONVERSATION_MEMORY_SEARCHES)[number];

/** When the agent searches its files: before every turn, or when the model asks. */
export const TEXT_SEARCH_TIMES = ['BeforeEachTurn', 'OnDemand'] as const;
export type TextSearchTimeOption = (typeof TEXT_SEARCH_TIMES)[number];

/** The most operating modes a definition may name. */
export const MAX_AGENT_MODES = 16;

export const DEFAULT_SCHEMA_TEXT = '{\n  "type": "object",\n  "properties": {}\n}';

export function isValidJson(text: string): boolean {
  try {
    JSON.parse(text);

    return true;
  } catch {
    return false;
  }
}

export const COMPACTION_STRATEGIES: CompactionStrategyKind[] = [
  'None',
  'SlidingWindow',
  'Truncation',
  'ToolResult',
  'Summarization',
  'ContextWindow',
  'Pipeline',
];

// `strategy` is optional on the generated (request-shaped) type, but the form
// always carries one — narrowed locally so the strategy switch below and the
// `<Select>` binding don't need an `?? 'None'` at every read.
export type CompactionForm = Omit<CompactionSettings, 'strategy'> & { strategy: CompactionStrategyKind };

export const emptyCompaction: CompactionForm = { strategy: 'None' };
export const emptyMemory: MemorySettings = {};
export const emptySkills: SkillSettings = {};
export const emptyWorkspace: WorkspaceSettings = {};

export interface CultureInstructions {
  culture: string;
  text: string;
}

/** One row of the remote (MCP) skills list; the pin is text in the form and `null` when empty. */
export interface McpSkillRow {
  server: string;
  name: string;
  contentSha256: string;
}

/**
 * Definition fields the console stores but offers no control for.
 *
 * `PUT /api/agents/{name}` is a full replace, so anything the form does not
 * carry is erased rather than left alone — a definition written from code or
 * from the HTTP API lost its parameters, its shared instructions block and
 * three of its model settings the first time somebody edited its description
 * in the console (B01).
 *
 * Preserving a field is deliberately separate from editing it: these travel
 * through the form untouched. Adding a real control for one of them means
 * moving it out of here into `FormState` proper, not widening this type.
 */
export interface PreservedFields {
  /** The wait limits; the call mode has a control of its own. */
  subAgents: AgentDefinitionRequest['subAgents'];
}

export const emptyPreserved: PreservedFields = {
  subAgents: null,
};

export interface FormState {
  /**
   * The definition as it was loaded; `null` for a new agent. A field the person did not change goes back
   * as it was stored: the form trims text, and it holds some values in a shape of its own.
   */
  stored: AgentDefinition | null;
  name: string;
  displayName: string;
  description: string;
  instructions: string;
  instructionsByCulture: CultureInstructions[];
  provider: string;
  model: string;
  temperature: string;
  maxOutputTokens: string;
  topP: string;
  reasoningEffort: string;
  reasoningOutput: string;
  seed: string;
  topK: string;
  stopSequences: string;
  /** The list as it was loaded; `null` for a new agent. See {@link stopSequencesToSend}. */
  stopSequencesSource: string[] | null;
  frequencyPenalty: string;
  presencePenalty: string;
  toolMode: string;
  allowMultipleToolCalls: TriState;
  toolLoopAllowConcurrentToolCalls: boolean;
  toolLoopMaximumConsecutiveErrors: string;
  toolLoopTerminateOnUnknownCalls: TriState;
  responseFormatKind: ResponseFormatKindOption;
  responseFormatSchema: string;
  responseFormatSchemaName: string;
  responseFormatSchemaDescription: string;
  fallbacks: ModelFallback[];
  toolNames: string[];
  skillNames: string[];
  mcpSkills: McpSkillRow[];
  skills: SkillSettings;
  workspace: WorkspaceSettings;
  extensionNames: string[];
  callableAgents: CallableAgentReference[];
  subAgentCallMode: SubAgentCallModeOption;
  harnessEnabled: boolean;
  harness: HarnessSettings;
  /** The row of `harness.modes` that is the default; `harness.defaultMode` is that row's name. */
  defaultModeRow: number | null;
  compaction: CompactionForm;
  /** The context-window thresholds as typed; a number-bound input would drop the "." of "0." while typing. */
  toolEvictionThreshold: string;
  truncationThreshold: string;
  memory: MemorySettings;
  persistPartialMessagesOnCancellation: boolean;
  allowMessageInjection: boolean;
  parameters: AgentParameter[];
  sharedInstructionsName: string | null;
  mcpResources: McpResourceRow[];
  /** The provider settings as JSON text; empty means none. */
  providerSettings: string;
  responseCache: ResponseCacheSettings | null;
  /** The cache lifetime as typed: seconds or `[d.]hh:mm:ss`. */
  responseCacheLifetime: string;
  metadata: MetadataRow[];
  preserved: PreservedFields;
}

export const emptyForm: FormState = {
  stored: null,
  name: '',
  displayName: '',
  description: '',
  instructions: '',
  instructionsByCulture: [],
  provider: '',
  model: '',
  temperature: '',
  maxOutputTokens: '',
  topP: '',
  reasoningEffort: '',
  reasoningOutput: '',
  seed: '',
  topK: '',
  stopSequences: '',
  stopSequencesSource: null,
  frequencyPenalty: '',
  presencePenalty: '',
  toolMode: '',
  allowMultipleToolCalls: '',
  toolLoopAllowConcurrentToolCalls: false,
  toolLoopMaximumConsecutiveErrors: '',
  toolLoopTerminateOnUnknownCalls: '',
  responseFormatKind: '',
  responseFormatSchema: DEFAULT_SCHEMA_TEXT,
  responseFormatSchemaName: '',
  responseFormatSchemaDescription: '',
  fallbacks: [],
  toolNames: [],
  skillNames: [],
  mcpSkills: [],
  skills: emptySkills,
  workspace: emptyWorkspace,
  extensionNames: [],
  callableAgents: [],
  subAgentCallMode: 'Background',
  harnessEnabled: false,
  harness: {},
  defaultModeRow: null,
  compaction: emptyCompaction,
  toolEvictionThreshold: '',
  truncationThreshold: '',
  memory: emptyMemory,
  persistPartialMessagesOnCancellation: false,
  allowMessageInjection: false,
  parameters: [],
  sharedInstructionsName: null,
  mcpResources: [],
  providerSettings: '',
  responseCache: null,
  responseCacheLifetime: '',
  metadata: [],
  preserved: emptyPreserved,
};

/** True when a threshold text can be sent: empty (not set), or a finite number. */
export function isValidThreshold(text: string): boolean {
  return text.trim().length === 0 || toNumber(text) !== null;
}

export function toNumber(value: string): number | null {
  if (value.trim().length === 0) {
    return null;
  }

  const parsed = Number(value);

  return Number.isFinite(parsed) ? parsed : null;
}

const WHOLE_NUMBER = /^[+-]?\d+$/;

/**
 * True when the seed text can be sent as it is: empty (not set), or a whole number a JavaScript number
 * holds exactly.
 *
 * The server takes a 64-bit seed, and a JavaScript number is exact only up to `Number.MAX_SAFE_INTEGER`.
 * A larger number is not an error to JavaScript: it is rounded, so `9007199254740993` would go out as
 * `9007199254740992` and the agent would run with a seed nobody wrote. The text is therefore checked
 * before it becomes a number, and a seed outside the range is refused rather than rounded. A stored seed
 * outside the range fails the same check: the response was parsed before the form saw it, so what the
 * form holds is already the rounded number.
 */
export function isValidSeed(text: string): boolean {
  const trimmed = text.trim();

  return trimmed.length === 0 || (WHOLE_NUMBER.test(trimmed) && Number.isSafeInteger(Number(trimmed)));
}

function toSeed(text: string): number | null {
  // An invalid seed is left out here; the field shows its own error and the save and validate
  // buttons are disabled until it is a seed the form can send.
  return isValidSeed(text) ? toNumber(text) : null;
}

function toResponseFormat(form: FormState): AgentResponseFormat | null {
  const stored = form.stored?.model.responseFormat;

  if (stored !== undefined && stored !== null && isUntouchedResponseFormat(form, stored)) {
    return stored;
  }

  if (form.responseFormatKind === '') {
    return null;
  }

  if (form.responseFormatKind !== 'JsonSchema') {
    return { kind: form.responseFormatKind };
  }

  return {
    kind: 'JsonSchema',
    // Invalid JSON is left out here; the schema textbox shows its own error
    // and the save/validate buttons are disabled until it parses.
    schema: isValidJson(form.responseFormatSchema) ? JSON.parse(form.responseFormatSchema) : undefined,
    schemaName: keepStored(form.responseFormatSchemaName, stored?.schemaName),
    schemaDescription: keepStored(form.responseFormatSchemaDescription, stored?.schemaDescription),
  };
}

/** True when every box of the response format still holds what the stored format put there. */
function isUntouchedResponseFormat(form: FormState, stored: AgentResponseFormat): boolean {
  return (
    form.responseFormatKind === stored.kind &&
    form.responseFormatSchema === responseSchemaText(stored) &&
    form.responseFormatSchemaName === (stored.schemaName ?? '') &&
    form.responseFormatSchemaDescription === (stored.schemaDescription ?? '')
  );
}

function responseSchemaText(format: AgentResponseFormat | null | undefined): string {
  return format?.schema !== undefined && format.schema !== null
    ? JSON.stringify(format.schema, null, 2)
    : DEFAULT_SCHEMA_TEXT;
}

/**
 * The remote skills to send. A row that is as stored goes back as stored. Of the others, only a row with
 * nothing in it is dropped: a half-filled row goes to the server, which refuses it with a message, instead
 * of disappearing without a word.
 */
function toMcpSkills(rows: McpSkillRow[], stored: McpSkillReference[] | null | undefined): McpSkillReference[] {
  return rows.flatMap((row) => {
    const unchanged = stored?.find(
      (reference) =>
        reference.server === row.server &&
        reference.name === row.name &&
        (reference.contentSha256 ?? '') === row.contentSha256,
    );

    if (unchanged !== undefined) {
      return [unchanged];
    }

    const server = row.server.trim();
    const name = row.name.trim();
    const contentSha256 = row.contentSha256.trim();

    return server.length === 0 && name.length === 0 && contentSha256.length === 0
      ? []
      : [{ server, name, contentSha256: contentSha256.length > 0 ? contentSha256 : null }];
  });
}

export function fromMcpSkills(references: McpSkillReference[] | null | undefined): McpSkillRow[] {
  return (references ?? []).map(({ server, name, contentSha256 }) => ({
    server,
    name,
    contentSha256: contentSha256 ?? '',
  }));
}

export function toRequest(form: FormState): AgentDefinitionRequest {
  const storedFallbacks = form.stored?.model.fallbacks;
  const model: ModelBinding = {
    provider: trimUnlessStored(form.provider, form.stored?.model.provider),
    model: trimUnlessStored(form.model, form.stored?.model.model),
    temperature: toNumber(form.temperature),
    maxOutputTokens: toNumber(form.maxOutputTokens),
    topP: toNumber(form.topP),
    reasoningEffort: form.reasoningEffort.length > 0 ? form.reasoningEffort : null,
    reasoningOutput: form.reasoningOutput.length > 0 ? form.reasoningOutput : null,
    seed: toSeed(form.seed),
    topK: toNumber(form.topK),
    stopSequences: stopSequencesToSend(form),
    frequencyPenalty: toNumber(form.frequencyPenalty),
    presencePenalty: toNumber(form.presencePenalty),
    toolMode: form.toolMode.length > 0 ? form.toolMode : null,
    allowMultipleToolCalls: fromTriState(form.allowMultipleToolCalls),
    toolLoop: {
      allowConcurrentToolCalls: form.toolLoopAllowConcurrentToolCalls,
      maximumConsecutiveErrors: toNumber(form.toolLoopMaximumConsecutiveErrors),
      terminateOnUnknownCalls: fromTriState(form.toolLoopTerminateOnUnknownCalls),
    },
    responseFormat: toResponseFormat(form),
    // A stored row stays; a row added or changed here needs both ends.
    fallbacks: form.fallbacks.filter(
      (fallback) =>
        storedFallbacks?.includes(fallback) === true ||
        (fallback.provider.trim().length > 0 && fallback.model.trim().length > 0),
    ),
    providerSettings: toProviderSettings(form.providerSettings, form.stored?.model.providerSettings),
    responseCache: toResponseCache(form),
  };

  return {
    name: trimUnlessStored(form.name, form.stored?.name),
    displayName: keepStored(form.displayName, form.stored?.displayName),
    description: keepStored(form.description, form.stored?.description),
    instructions: keepStored(form.instructions, form.stored?.instructions),
    instructionsByCulture: toInstructionsByCulture(form.instructionsByCulture, form.stored?.instructionsByCulture),
    model,
    toolNames: form.toolNames,
    skillNames: form.skillNames,
    mcpSkills: toMcpSkills(form.mcpSkills, form.stored?.mcpSkills),
    skills: anySettingOn(form.skills) ? form.skills : null,
    workspace: anySettingOn(form.workspace) ? form.workspace : null,
    extensionNames: form.extensionNames,
    callableAgents: form.callableAgents,
    harness: form.harnessEnabled ? toHarness(form.harness) : null,
    compaction: form.compaction.strategy === 'None' ? null : toCompaction(form),
    memory: memoryIsOn(form.memory) ? form.memory : null,
    subAgents: toSubAgents(form),
    mcpResourceUris: toMcpResourceUris(form.mcpResources),
    metadata: toMetadata(form.metadata, form.stored?.metadata),
    parameters: form.parameters,
    sharedInstructionsName: form.sharedInstructionsName,
    persistPartialMessagesOnCancellation: form.persistPartialMessagesOnCancellation,
    allowMessageInjection: form.allowMessageInjection,
  };
}

/**
 * Builds the form state for an existing definition.
 *
 * The inverse of {@link toRequest}, and deliberately in the same file: the two
 * are only correct as a pair, and while the load half lived in the editor hook
 * nothing could test that a definition survived a trip through the form.
 * Everything the form has no control for is carried in `preserved`.
 */
export function fromDefinition(definition: AgentDefinition): FormState {
  return {
    stored: definition,
    name: definition.name,
    displayName: definition.displayName ?? '',
    description: definition.description ?? '',
    instructions: definition.instructions ?? '',
    instructionsByCulture: cultureRows(definition.instructionsByCulture),
    provider: definition.model.provider,
    model: definition.model.model,
    temperature: definition.model.temperature?.toString() ?? '',
    maxOutputTokens: definition.model.maxOutputTokens?.toString() ?? '',
    topP: definition.model.topP?.toString() ?? '',
    reasoningEffort: definition.model.reasoningEffort ?? '',
    reasoningOutput: definition.model.reasoningOutput ?? '',
    seed: definition.model.seed?.toString() ?? '',
    topK: definition.model.topK?.toString() ?? '',
    stopSequences: (definition.model.stopSequences ?? []).join('\n'),
    stopSequencesSource: definition.model.stopSequences ?? null,
    frequencyPenalty: definition.model.frequencyPenalty?.toString() ?? '',
    presencePenalty: definition.model.presencePenalty?.toString() ?? '',
    toolMode: definition.model.toolMode ?? '',
    allowMultipleToolCalls: toTriState(definition.model.allowMultipleToolCalls),
    toolLoopAllowConcurrentToolCalls: definition.model.toolLoop?.allowConcurrentToolCalls ?? false,
    toolLoopMaximumConsecutiveErrors: definition.model.toolLoop?.maximumConsecutiveErrors?.toString() ?? '',
    toolLoopTerminateOnUnknownCalls: toTriState(definition.model.toolLoop?.terminateOnUnknownCalls),
    responseFormatKind: definition.model.responseFormat?.kind ?? '',
    responseFormatSchema: responseSchemaText(definition.model.responseFormat),
    responseFormatSchemaName: definition.model.responseFormat?.schemaName ?? '',
    responseFormatSchemaDescription: definition.model.responseFormat?.schemaDescription ?? '',
    fallbacks: definition.model.fallbacks ?? [],
    toolNames: [...definition.toolNames],
    skillNames: [...definition.skillNames],
    mcpSkills: fromMcpSkills(definition.mcpSkills),
    skills: definition.skills ?? emptySkills,
    workspace: definition.workspace ?? emptyWorkspace,
    extensionNames: [...(definition.extensionNames ?? [])],
    callableAgents: (definition.callableAgents ?? []).map(({ name, version }) => ({ name, version: version ?? null })),
    subAgentCallMode: definition.subAgents?.callMode ?? 'Background',
    harnessEnabled: definition.harness !== null && definition.harness !== undefined,
    harness: definition.harness ?? {},
    defaultModeRow: defaultModeRowOf(definition.harness),
    compaction: definition.compaction ?? emptyCompaction,
    toolEvictionThreshold: definition.compaction?.toolEvictionThreshold?.toString() ?? '',
    truncationThreshold: definition.compaction?.truncationThreshold?.toString() ?? '',
    memory: definition.memory ?? emptyMemory,
    persistPartialMessagesOnCancellation: definition.persistPartialMessagesOnCancellation ?? false,
    allowMessageInjection: definition.allowMessageInjection ?? false,
    parameters: [...(definition.parameters ?? [])],
    sharedInstructionsName: definition.sharedInstructionsName ?? null,
    mcpResources: (definition.mcpResourceUris ?? []).map(fromMcpResource),
    providerSettings: providerSettingsText(definition.model.providerSettings),
    responseCache: definition.model.responseCache ?? null,
    responseCacheLifetime: timeoutText(definition.model.responseCache?.lifetime),
    metadata: metadataRows(definition.metadata),
    preserved: {
      subAgents: definition.subAgents ?? null,
    },
  };
}

/**
 * The harness settings to send. A mode list with no rows means the framework's modes: the server refuses an
 * empty list, and a default mode without a list.
 */
function toHarness(harness: HarnessSettings): HarnessSettings {
  if (harness.modes?.length !== 0) {
    return harness;
  }

  const rest: HarnessSettings = { ...harness };
  delete rest.modes;
  delete rest.defaultMode;

  return rest;
}

/**
 * The compaction settings to send: what the selected strategy has a control for, and the stored settings it has none
 * for (`unshownCompaction`). Only the context-window strategy reads the thresholds. A threshold the
 * stored definition carries as `null` stays `null`, and one that was never set stays absent.
 */
function toCompaction(form: FormState): CompactionSettings {
  const compaction: CompactionSettings = { ...shownCompaction(form), ...unshownCompaction(form) };

  if (
    'summarizationModel' in compaction &&
    (form.compaction.strategy === 'Summarization' || form.compaction.strategy === 'Pipeline')
  ) {
    compaction.summarizationModel = summarizationModelToSend(form);
  }

  if (form.compaction.strategy !== 'ContextWindow') {
    return compaction;
  }

  for (const key of ['toolEvictionThreshold', 'truncationThreshold'] as const) {
    const value = toNumber(form[key]);

    if (value !== null || key in compaction) {
      compaction[key] = value;
    }
  }

  return compaction;
}

/**
 * The form after the mode rows changed. The default follows its row, not its name: a name that is being
 * typed passes through other names. `removed` is the row that went away.
 */
export function withModes(form: FormState, modes: AgentModeSettings[], removed?: number): FormState {
  let row = form.defaultModeRow;

  if (row !== null && removed !== undefined) {
    row = removed === row ? null : removed < row ? row - 1 : row;
  }

  const next: FormState = { ...form, harness: { ...form.harness, modes } };

  return form.defaultModeRow === null ? next : withDefaultMode(next, row);
}

/** The form with the default mode picked by its row; `null` leaves the first mode as the default. */
export function withDefaultMode(form: FormState, row: number | null): FormState {
  const defaultMode = row === null ? null : (form.harness.modes?.[row]?.name ?? null);

  return { ...form, defaultModeRow: row, harness: { ...form.harness, defaultMode } };
}

/** The row the stored default mode names, or `null`. */
function defaultModeRowOf(harness: HarnessSettings | null | undefined): number | null {
  const row = harness?.modes?.findIndex((mode) => mode.name === harness.defaultMode) ?? -1;

  return row < 0 ? null : row;
}

/**
 * The sub-agent settings to send: the wait limits the console has no control for, plus the call mode
 * it does. A mode the person did not change is sent as it was loaded, so a stored `Background` and an
 * absent one both come back unchanged; a changed mode to `Background` drops the key, and the settings
 * become `null` when nothing else is left.
 */
function toSubAgents(form: FormState): AgentDefinitionRequest['subAgents'] {
  const stored = form.preserved.subAgents ?? null;

  if ((stored?.callMode ?? 'Background') === form.subAgentCallMode) {
    return stored;
  }

  if (form.subAgentCallMode === 'Tool') {
    return { ...stored, callMode: 'Tool' };
  }

  // The server writes the unset wait limits as null, so a key with no value is not "something else".
  const rest = Object.fromEntries(
    Object.entries(stored ?? {}).filter(([key, value]) => key !== 'callMode' && value !== null && value !== undefined),
  );

  return Object.keys(rest).length > 0 ? rest : null;
}

function cultureRows(byCulture: Record<string, string> | null | undefined): CultureInstructions[] {
  return Object.entries(byCulture ?? {}).map(([culture, text]) => ({ culture, text }));
}

/**
 * The map as stored while no row was changed. Otherwise an entry that is as stored stays so; a new or
 * changed row is trimmed, dropped when its culture code or text is empty, and wins over an earlier row
 * with the same code.
 */
function toInstructionsByCulture(
  rows: CultureInstructions[],
  stored: Record<string, string> | null | undefined,
): Record<string, string> | null {
  const loaded = cultureRows(stored);

  if (
    stored !== undefined &&
    stored !== null &&
    rows.length === loaded.length &&
    rows.every((row, index) => row.culture === loaded[index]?.culture && row.text === loaded[index]?.text)
  ) {
    return stored;
  }

  const entries = rows.flatMap((row): [string, string][] => {
    if (stored !== undefined && stored !== null && Object.hasOwn(stored, row.culture) && stored[row.culture] === row.text) {
      return [[row.culture, row.text]];
    }

    const culture = row.culture.trim();
    const text = row.text.trim();

    return culture.length > 0 && text.length > 0 ? [[culture, text]] : [];
  });

  return entries.length > 0 ? Object.fromEntries(entries) : null;
}

/**
 * True when any setting of a settings block (memory, skills, workspace) is actually turned on.
 *
 * Deliberately generic rather than a list of the flags that existed when this
 * was written: the previous version named file/todo/text search only, so a
 * definition whose sole memory feature was vector search serialized as
 * `memory: null` and lost the block on save. A predicate that enumerates
 * fields goes stale every time one is added; this one cannot.
 */
function anySettingOn(settings: object): boolean {
  return Object.values(settings).some((value) =>
    typeof value === 'string' ? value.trim().length > 0 : value !== null && value !== undefined && value !== false,
  );
}

/**
 * True when a memory block turns anything on. The two search timings do not count while they hold their
 * default: the server writes them into every block it returns, so a block with everything off would
 * otherwise never be dropped.
 */
function memoryIsOn(memory: MemorySettings): boolean {
  return anySettingOn(
    Object.fromEntries(
      Object.entries(memory).filter(
        ([key, value]) =>
          !((key === 'conversationMemorySearch' || key === 'textSearchTime') && value === 'BeforeEachTurn'),
      ),
    ),
  );
}

/**
 * Defaults `provider` to the first catalog entry, but only if the form still
 * has none. Takes `current` (the live state at apply time) rather than a
 * value captured earlier, so a concurrent update that already set a provider
 * (e.g. loading an existing definition) is never stomped — see
 * `model.test.ts` for the race this guards against.
 */
export function withDefaultProvider(current: FormState, providerNames: readonly string[]): FormState {
  if (current.provider.length > 0 || providerNames.length === 0) {
    return current;
  }

  return { ...current, provider: providerNames[0] ?? '' };
}
