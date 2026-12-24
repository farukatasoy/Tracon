import type {
  AgentDefinitionRequest,
  CompactionSettings,
  CompactionStrategyKind,
  ModelBinding,
  ResponseCacheSettings,
} from '@tracon/client';
import { hasParameterNameProblems } from '../../lib/parameters';
import { trimUnlessStored } from '../../lib/stored-text';
import { parseTimeout, timeoutText, timeoutValue } from '../../lib/workflow-steps';
import type { FormState } from './model';

/*
  The fields of the Advanced section, and how each of them goes from the stored definition into the form
  and back. A save replaces the whole definition, so every one of them follows one rule: what was not
  changed goes back exactly as it was stored.
*/

/** One MCP resource the agent reads: `server:uri` in the definition, two boxes on screen. */
export interface McpResourceRow {
  server: string;
  uri: string;
  /** The stored string; `null` for a row added here. */
  source: string | null;
}

/** The first colon splits: the server name holds none. A string with no colon is all server name. */
function splitReference(reference: string): { server: string; uri: string } {
  const separator = reference.indexOf(':');

  return separator < 0
    ? { server: reference, uri: '' }
    : { server: reference.slice(0, separator), uri: reference.slice(separator + 1) };
}

export function fromMcpResource(reference: string): McpResourceRow {
  return { ...splitReference(reference), source: reference };
}

/** The stored string of a row nobody changed, else `null`. */
function unchangedReference(row: McpResourceRow): string | null {
  if (row.source === null) {
    return null;
  }

  const stored = splitReference(row.source);

  return stored.server === row.server && stored.uri === row.uri ? row.source : null;
}

/**
 * True for a new or changed row with no server or no URI. The row shows an error and Save waits for it:
 * the server does not check the form of a reference when it saves, so it would store one that reads
 * nothing. A stored row nobody changed is not faulted.
 */
export function isIncompleteResource(row: McpResourceRow): boolean {
  return unchangedReference(row) === null && (row.server.trim().length === 0 || row.uri.trim().length === 0);
}

/** A row nobody filled in is left out; the part of a changed row that was not touched stays as stored. */
export function toMcpResourceUris(rows: readonly McpResourceRow[]): string[] {
  return rows.flatMap((row) => {
    const unchanged = unchangedReference(row);

    if (unchanged !== null) {
      return [unchanged];
    }

    const stored = row.source === null ? undefined : splitReference(row.source);
    const server = trimUnlessStored(row.server, stored?.server);
    const uri = trimUnlessStored(row.uri, stored?.uri);

    return server.length === 0 && uri.length === 0 ? [] : [`${server}:${uri}`];
  });
}

/** One metadata entry. A value that is not text is shown as JSON and read back as JSON. */
export interface MetadataRow {
  key: string;
  value: string;
  json: boolean;
}

export function metadataRows(metadata: AgentDefinitionRequest['metadata']): MetadataRow[] {
  return Object.entries(metadata ?? {}).map(([key, value]) =>
    typeof value === 'string' ? { key, value, json: false } : { key, value: JSON.stringify(value), json: true },
  );
}

function sameRows(left: readonly MetadataRow[], right: readonly MetadataRow[]): boolean {
  return (
    left.length === right.length &&
    left.every((row, index) => {
      const other = right[index];

      return other !== undefined && row.key === other.key && row.value === other.value && row.json === other.json;
    })
  );
}

export type MetadataProblem = 'key' | 'duplicate' | 'json';

/** A row with no key and no value is ignored. Rows that are as stored are never faulted. */
export function metadataProblems(
  rows: readonly MetadataRow[],
  stored: AgentDefinitionRequest['metadata'],
): (MetadataProblem | null)[] {
  if (stored !== undefined && stored !== null && sameRows(rows, metadataRows(stored))) {
    return rows.map(() => null);
  }

  return rows.map((row, index) => {
    if (row.key.length === 0) {
      return row.value.length === 0 ? null : 'key';
    }

    if (rows.some((other, position) => position !== index && other.key === row.key)) {
      return 'duplicate';
    }

    return row.json && !parsesAsJson(row.value) ? 'json' : null;
  });
}

function parsesAsJson(text: string): boolean {
  try {
    JSON.parse(text);

    return true;
  } catch {
    return false;
  }
}

export function toMetadata(
  rows: readonly MetadataRow[],
  stored: AgentDefinitionRequest['metadata'],
): AgentDefinitionRequest['metadata'] {
  if (stored !== undefined && stored !== null && sameRows(rows, metadataRows(stored))) {
    return stored;
  }

  // A row that cannot be read keeps the stored map: Save is off while it shows its error.
  if (metadataProblems(rows, stored).some((problem) => problem !== null)) {
    return stored ?? {};
  }

  return Object.fromEntries(
    rows
      .filter((row) => row.key.length > 0 || row.value.length > 0)
      .map((row) => [row.key, row.json ? (JSON.parse(row.value) as unknown) : row.value]),
  ) as AgentDefinitionRequest['metadata'];
}

/** Provider settings as editable text; an empty object is an empty box. */
export function providerSettingsText(settings: ModelBinding['providerSettings']): string {
  return settings === undefined || settings === null || Object.keys(settings).length === 0
    ? ''
    : JSON.stringify(settings, null, 2);
}

export type ProviderSettingsParse = { ok: true; value: Record<string, unknown> } | { ok: false };

/** An empty box means no settings; anything else must be a JSON object. */
export function parseProviderSettings(text: string): ProviderSettingsParse {
  if (text.trim().length === 0) {
    return { ok: true, value: {} };
  }

  try {
    const value = JSON.parse(text) as unknown;

    return typeof value === 'object' && value !== null && !Array.isArray(value)
      ? { ok: true, value: value as Record<string, unknown> }
      : { ok: false };
  } catch {
    return { ok: false };
  }
}

export function toProviderSettings(
  text: string,
  stored: ModelBinding['providerSettings'],
): ModelBinding['providerSettings'] {
  if (stored !== undefined && stored !== null && text === providerSettingsText(stored)) {
    return stored;
  }

  const parsed = parseProviderSettings(text);

  // Text that is not an object keeps what is stored: Save is off while it shows its error.
  return parsed.ok ? (parsed.value as ModelBinding['providerSettings']) : (stored ?? {});
}

/**
 * True when the text holds a whole number a JavaScript number cannot keep exactly. The request is
 * built in the browser, so such a number is rounded before it is sent.
 */
export function hasUnsafeInteger(text: string): boolean {
  const withoutStrings = text.replace(/"(?:\\.|[^"\\])*"/g, '""');
  const numbers = withoutStrings.match(/-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/g) ?? [];

  return numbers.some((token) => /^-?\d+$/.test(token) && !Number.isSafeInteger(Number(token)));
}

/** Seconds or `[d.]hh:mm:ss`, above zero; empty is the server's default. */
export function lifetimeValid(text: string): boolean {
  const parsed = parseTimeout(text);

  return parsed.ok && (parsed.value === null || /[1-9]/.test(parsed.value));
}

export function toResponseCache(form: FormState): ResponseCacheSettings | null {
  const cache = form.responseCache;

  if (cache === null) {
    return null;
  }

  const stored = form.stored?.model.responseCache?.lifetime ?? null;
  const text = form.responseCacheLifetime;

  if (text === timeoutText(stored) || !lifetimeValid(text)) {
    return cache;
  }

  const next: ResponseCacheSettings = { ...cache };
  const lifetime = timeoutValue(text, stored);

  if (lifetime === null) {
    delete next.lifetime;
  } else {
    next.lifetime = lifetime;
  }

  return next;
}

/** True while a field of the Advanced section shows an error that Save must wait for. */
export function hasInvalidAdvancedFields(form: FormState): boolean {
  const lifetimeChanged = form.responseCacheLifetime !== timeoutText(form.stored?.model.responseCache?.lifetime ?? null);

  return (
    hasParameterNameProblems(form.parameters) ||
    form.mcpResources.some(isIncompleteResource) ||
    !parseProviderSettings(form.providerSettings).ok ||
    (form.responseCache?.enabled === true && lifetimeChanged && !lifetimeValid(form.responseCacheLifetime)) ||
    metadataProblems(form.metadata, form.stored?.metadata).some((problem) => problem !== null)
  );
}

/** The compaction settings the context section shows a control for, per strategy. */
function compactionControls(strategy: CompactionStrategyKind): ReadonlySet<keyof CompactionSettings> {
  const controls: (keyof CompactionSettings)[] = [];

  if (strategy !== 'ContextWindow') {
    controls.push('triggerTokens', 'triggerMessages', 'triggerTurns');
  }

  if (strategy === 'SlidingWindow' || strategy === 'Pipeline') {
    controls.push('minimumPreservedTurns');
  }

  if (strategy === 'Truncation' || strategy === 'ToolResult' || strategy === 'Summarization' || strategy === 'Pipeline') {
    controls.push('minimumPreservedGroups');
  }

  if (strategy === 'ContextWindow') {
    controls.push('maxContextWindowTokens', 'maxOutputTokens', 'toolEvictionThreshold', 'truncationThreshold');
  }

  if (strategy === 'Summarization' || strategy === 'Pipeline') {
    controls.push('summarizationPrompt', 'summarizationModel');
  }

  return new Set(controls);
}

const COMPACTION_SETTINGS: readonly (keyof CompactionSettings)[] = [
  'triggerTokens',
  'triggerMessages',
  'triggerTurns',
  'minimumPreservedTurns',
  'minimumPreservedGroups',
  'maxContextWindowTokens',
  'maxOutputTokens',
  'toolEvictionThreshold',
  'truncationThreshold',
  'summarizationPrompt',
  'summarizationModel',
];

/**
 * The stored compaction settings that the selected strategy has no control for. A save sends them as they were stored,
 * so choosing another strategy does not delete what the person cannot see.
 *
 * Two kinds stay behind when the strategy changes, because they would not rest unread: the server refuses a threshold
 * with any strategy but the context-window one, and a trigger left over from another strategy would hold the
 * context-window one back.
 */
export function unshownCompaction(form: FormState): Partial<CompactionSettings> {
  const stored = form.stored?.compaction;
  const strategy = form.compaction.strategy;

  if (stored === null || stored === undefined) {
    return {};
  }

  const controls = compactionControls(strategy);
  const left: readonly (keyof CompactionSettings)[] =
    stored.strategy === strategy
      ? []
      : ['toolEvictionThreshold', 'truncationThreshold', 'triggerTokens', 'triggerMessages', 'triggerTurns'];

  return Object.fromEntries(
    COMPACTION_SETTINGS.filter((setting) => setting in stored && !controls.has(setting) && !left.includes(setting)).map(
      (setting) => [setting, stored[setting]],
    ),
  );
}

/** The compaction settings the form holds and the selected strategy has a control for. */
export function shownCompaction(form: FormState): CompactionSettings {
  const compaction: CompactionSettings = { ...form.compaction };
  const controls = compactionControls(form.compaction.strategy);

  for (const setting of COMPACTION_SETTINGS) {
    if (!controls.has(setting)) {
      delete compaction[setting];
    }
  }

  return compaction;
}

/**
 * The summarization model to send. The screen has a box for the provider and one for the name; every other setting of
 * the stored model stays.
 *
 * The provider settings are the exception: their keys carry the provider's own prefix, and the server refuses a model
 * with the keys of another provider. No control shows them, so nobody could take them out: they go only while the
 * provider is the stored one. The form keeps them, so a provider that is being typed does not lose them. With both
 * boxes empty there is no summarization model.
 */
export function summarizationModelToSend(form: FormState): CompactionSettings['summarizationModel'] {
  const current = form.compaction.summarizationModel;

  if (current === null || current === undefined) {
    return current;
  }

  if (current.provider.length === 0 && current.model.length === 0) {
    return null;
  }

  const stored = form.stored?.compaction?.summarizationModel;

  // The server matches provider names case-insensitively.
  return current.providerSettings === undefined || stored?.provider.toLowerCase() === current.provider.toLowerCase()
    ? current
    : { ...current, providerSettings: {} };
}

/** A value that says nothing: absent, off, empty, or an object of such values. */
function isUnset(value: unknown): boolean {
  if (value === null || value === undefined || value === false || value === '') {
    return true;
  }

  if (Array.isArray(value)) {
    return value.length === 0;
  }

  return typeof value === 'object' && Object.values(value).every(isUnset);
}

/**
 * The stored settings that are in force and that no control of the screen shows, by their field name in
 * the definition. A save keeps them; the screen names them so the person knows they exist.
 */
export function uneditedSettings(form: FormState): string[] {
  const names: string[] = [];
  const add = (name: string, value: unknown): void => {
    if (!isUnset(value)) {
      names.push(name);
    }
  };

  add('subAgents.childDeadline', form.preserved.subAgents?.childDeadline);
  add('subAgents.waitTimeout', form.preserved.subAgents?.waitTimeout);

  // With the harness off, none of its settings is saved.
  if (form.harnessEnabled) {
    add('harness.maxOutputTokens', form.harness.maxOutputTokens);
    add('harness.disableAgentSkillsProvider', form.harness.disableAgentSkillsProvider);
    add('harness.disableAgentModeProvider', form.harness.disableAgentModeProvider);
    add('harness.disableWebSearch', form.harness.disableWebSearch);
    add('harness.loop.criteria.modes', (form.harness.loop?.criteria ?? []).flatMap((criterion) => criterion.modes ?? []));
  }

  const memory = form.memory;

  add('memory.conversationMemoryMaxResults', memory.conversationMemoryMaxResults);

  if (memory.enableTextSearch !== true) {
    add('memory.textSearchTime', memory.textSearchTime === 'BeforeEachTurn' ? null : memory.textSearchTime);
    add('memory.textSearchCitationsPrompt', memory.textSearchCitationsPrompt);
  }

  if (memory.enableConversationMemory !== true) {
    add(
      'memory.conversationMemorySearch',
      memory.conversationMemorySearch === 'BeforeEachTurn' ? null : memory.conversationMemorySearch,
    );
  }

  const strategy = form.compaction.strategy;

  if (strategy !== 'None') {
    for (const [setting, value] of Object.entries(unshownCompaction(form))) {
      add(`compaction.${setting}`, value);
    }

    // The summarization model has a provider and a model box only.
    if (compactionControls(strategy).has('summarizationModel')) {
      for (const [key, value] of Object.entries(summarizationModelToSend(form) ?? {})) {
        if (key !== 'provider' && key !== 'model') {
          add(`compaction.summarizationModel.${key}`, value);
        }
      }
    }
  }

  if (form.workspace.enabled !== true) {
    add('workspace.readOnly', form.workspace.readOnly);
    add('workspace.disableReadApproval', form.workspace.disableReadApproval);
  }

  return names;
}
