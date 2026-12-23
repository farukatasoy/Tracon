import type { Dispatch, ReactNode, SetStateAction } from 'react';
import type { CompactionStrategyKind } from '@tracon/client';
import { useT } from '../../../lib/i18n';
import { useKnowledgeCollections } from '../../../lib/knowledge';
import { Field, Panel, Select, TextArea, TextInput } from '../../../components/ui';
import {
  COMPACTION_STRATEGIES,
  CONVERSATION_MEMORY_SEARCHES,
  TEXT_SEARCH_TIMES,
  isValidThreshold,
  toNumber,
  type ConversationMemorySearchOption,
  type FormState,
  type TextSearchTimeOption,
} from '../model';

const MEMORY_TOGGLES = [
  ['enableFileMemory', 'fields.enableFileMemory'],
  ['enableTodo', 'fields.enableTodo'],
  ['enableTextSearch', 'fields.enableTextSearch'],
  ['enableVectorSearch', 'fields.enableVectorSearch'],
  ['enableConversationMemory', 'fields.enableConversationMemory'],
] as const;

/**
 * Turns one memory flag on or off. Turning conversation memory, the text search or the knowledge search off also
 * drops its search settings, so a definition does not keep options that change nothing (the server refuses the text
 * search's).
 */
function withToggle(memory: FormState['memory'], key: (typeof MEMORY_TOGGLES)[number][0], on: boolean): FormState['memory'] {
  if (key === 'enableConversationMemory' && !on) {
    return { ...memory, enableConversationMemory: false, conversationMemorySearch: undefined, conversationMemoryMaxResults: undefined };
  }

  if (key === 'enableVectorSearch' && !on) {
    return { ...memory, enableVectorSearch: false, vectorCollection: undefined };
  }

  if (key === 'enableTextSearch' && !on) {
    return { ...memory, enableTextSearch: false, textSearchTime: undefined, textSearchCitationsPrompt: undefined };
  }

  return { ...memory, [key]: on };
}

/**
 * The knowledge collection `search_knowledge` reads; empty means the one named after the agent. The collections come
 * from the server, and a host that cannot list them leaves a text field.
 */
function VectorCollectionField({
  form,
  setForm,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
}): ReactNode {
  const t = useT();
  const collections = useKnowledgeCollections();
  const value = form.memory.vectorCollection ?? '';
  const names = (collections.data ?? []).map((collection) => collection.name);
  const change = (next: string): void =>
    setForm({ ...form, memory: { ...form.memory, vectorCollection: next.length > 0 ? next : undefined } });

  return (
    <Field label={t('fields.vectorCollection')} hint={t('agentEditor.vectorCollectionHint')}>
      {collections.isError ? (
        <TextInput data-testid="agent-vector-collection" value={value} onChange={(event) => change(event.target.value)} />
      ) : (
        <Select testId="agent-vector-collection" value={value} onChange={change}>
          <option value="">
            {form.name.trim().length > 0
              ? t('agentEditor.vectorCollectionAgentName', { name: form.name.trim() })
              : t('agentEditor.vectorCollectionAgentNameUnset')}
          </option>
          {names.map((name) => (
            <option key={name} value={name}>
              {name}
            </option>
          ))}
          {/* A stored collection that holds no source yet is not listed, and must not be lost. */}
          {value.length > 0 && !names.includes(value) && <option value={value}>{value}</option>}
        </Select>
      )}
    </Field>
  );
}

/**
 * Turns the workspace on or off. Turning it off also drops its other two settings, so a definition that has no
 * workspace does not keep options that change nothing (the server warns about them).
 */
function withWorkspaceEnabled(on: boolean): FormState['workspace'] {
  return on ? { enabled: true } : {};
}

export function ContextSection({
  form,
  setForm,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
}): ReactNode {
  const t = useT();

  return (
    <Panel title={t('agentEditor.context')}>
      <div className="p-4">
        <Field label={t('agentEditor.compactionStrategy')}>
          <Select
            value={form.compaction.strategy}
            onChange={(value) =>
              setForm({
                ...form,
                compaction: { strategy: value as CompactionStrategyKind },
                toolEvictionThreshold: '',
                truncationThreshold: '',
              })
            }
          >
            {COMPACTION_STRATEGIES.map((strategy) => (
              <option key={strategy} value={strategy}>
                {strategy}
              </option>
            ))}
          </Select>
        </Field>
        <p className="mt-1 text-sm text-muted">{t('agentEditor.compactionNotice')}</p>

        {form.compaction.strategy !== 'None' && (
          <div className="mt-4 grid gap-4 sm:grid-cols-2">
            {form.compaction.strategy !== 'ContextWindow' && (
              <>
                <Field label={t('fields.triggerTokens')}>
                  <TextInput
                    inputMode="numeric"
                    value={form.compaction.triggerTokens?.toString() ?? ''}
                    onChange={(event) =>
                      setForm({
                        ...form,
                        compaction: { ...form.compaction, triggerTokens: toNumber(event.target.value) },
                      })
                    }
                  />
                </Field>
                <Field label={t('fields.triggerMessages')}>
                  <TextInput
                    inputMode="numeric"
                    value={form.compaction.triggerMessages?.toString() ?? ''}
                    onChange={(event) =>
                      setForm({
                        ...form,
                        compaction: { ...form.compaction, triggerMessages: toNumber(event.target.value) },
                      })
                    }
                  />
                </Field>
                <Field label={t('fields.triggerTurns')}>
                  <TextInput
                    inputMode="numeric"
                    value={form.compaction.triggerTurns?.toString() ?? ''}
                    onChange={(event) =>
                      setForm({
                        ...form,
                        compaction: { ...form.compaction, triggerTurns: toNumber(event.target.value) },
                      })
                    }
                  />
                </Field>
              </>
            )}

            {(form.compaction.strategy === 'SlidingWindow' || form.compaction.strategy === 'Pipeline') && (
              <Field label={t('fields.minPreservedTurns')}>
                <TextInput
                  inputMode="numeric"
                  placeholder="2"
                  value={form.compaction.minimumPreservedTurns?.toString() ?? ''}
                  onChange={(event) =>
                    setForm({
                      ...form,
                      compaction: {
                        ...form.compaction,
                        minimumPreservedTurns: toNumber(event.target.value),
                      },
                    })
                  }
                />
              </Field>
            )}

            {(['Truncation', 'ToolResult', 'Summarization', 'Pipeline'] as CompactionStrategyKind[]).includes(
              form.compaction.strategy,
            ) && (
              <Field label={t('fields.minPreservedGroups')}>
                <TextInput
                  inputMode="numeric"
                  placeholder="4"
                  value={form.compaction.minimumPreservedGroups?.toString() ?? ''}
                  onChange={(event) =>
                    setForm({
                      ...form,
                      compaction: {
                        ...form.compaction,
                        minimumPreservedGroups: toNumber(event.target.value),
                      },
                    })
                  }
                />
              </Field>
            )}

            {form.compaction.strategy === 'ContextWindow' && (
              <>
                <Field label={t('fields.maxContextWindowTokens')} required>
                  <TextInput
                    inputMode="numeric"
                    value={form.compaction.maxContextWindowTokens?.toString() ?? ''}
                    onChange={(event) =>
                      setForm({
                        ...form,
                        compaction: {
                          ...form.compaction,
                          maxContextWindowTokens: toNumber(event.target.value),
                        },
                      })
                    }
                  />
                </Field>
                <Field label={t('fields.maxOutputTokens')}>
                  <TextInput
                    inputMode="numeric"
                    placeholder="4096"
                    value={form.compaction.maxOutputTokens?.toString() ?? ''}
                    onChange={(event) =>
                      setForm({
                        ...form,
                        compaction: { ...form.compaction, maxOutputTokens: toNumber(event.target.value) },
                      })
                    }
                  />
                </Field>
                <Field
                  label={t('fields.toolEvictionThreshold')}
                  hint={t('agentEditor.thresholdHint')}
                  error={isValidThreshold(form.toolEvictionThreshold) ? undefined : t('agentEditor.thresholdError')}
                >
                  <TextInput
                    data-testid="agent-tool-eviction-threshold"
                    inputMode="decimal"
                    placeholder="0.5"
                    value={form.toolEvictionThreshold}
                    onChange={(event) => setForm({ ...form, toolEvictionThreshold: event.target.value })}
                  />
                </Field>
                <Field
                  label={t('fields.truncationThreshold')}
                  hint={t('agentEditor.thresholdHint')}
                  error={isValidThreshold(form.truncationThreshold) ? undefined : t('agentEditor.thresholdError')}
                >
                  <TextInput
                    data-testid="agent-truncation-threshold"
                    inputMode="decimal"
                    placeholder="0.7"
                    value={form.truncationThreshold}
                    onChange={(event) => setForm({ ...form, truncationThreshold: event.target.value })}
                  />
                </Field>
              </>
            )}

            {(form.compaction.strategy === 'Summarization' || form.compaction.strategy === 'Pipeline') && (
              <>
                <div className="sm:col-span-2">
                  <Field label={t('fields.summarizationPrompt')}>
                    <TextArea
                      rows={2}
                      value={form.compaction.summarizationPrompt ?? ''}
                      onChange={(event) =>
                        setForm({
                          ...form,
                          compaction: {
                            ...form.compaction,
                            summarizationPrompt: event.target.value.length > 0 ? event.target.value : null,
                          },
                        })
                      }
                    />
                  </Field>
                </div>
                <Field label={t('fields.summarizationProvider')} hint={t('agentEditor.summarizationModelHint')}>
                  <TextInput
                    value={form.compaction.summarizationModel?.provider ?? ''}
                    onChange={(event) => {
                      const provider = event.target.value;
                      const model = form.compaction.summarizationModel?.model ?? '';

                      setForm({
                        ...form,
                        compaction: {
                          ...form.compaction,
                          summarizationModel: provider.length === 0 && model.length === 0 ? null : { provider, model },
                        },
                      });
                    }}
                  />
                </Field>
                <Field label={t('fields.summarizationModel')}>
                  <TextInput
                    value={form.compaction.summarizationModel?.model ?? ''}
                    onChange={(event) => {
                      const model = event.target.value;
                      const provider = form.compaction.summarizationModel?.provider ?? '';

                      setForm({
                        ...form,
                        compaction: {
                          ...form.compaction,
                          summarizationModel: provider.length === 0 && model.length === 0 ? null : { provider, model },
                        },
                      });
                    }}
                  />
                </Field>
              </>
            )}
          </div>
        )}

        <div className="mt-5 border-t border-line pt-4">
          <p className="mb-2 text-sm font-medium text-muted">{t('agentDetail.memory')}</p>
          <div className="flex flex-wrap gap-x-5 gap-y-2">
            {MEMORY_TOGGLES.map(([key, label]) => (
              <label key={key} className="flex cursor-pointer items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  className="accent-[var(--tracon-accent)]"
                  checked={form.memory[key] === true}
                  onChange={(event) => setForm({ ...form, memory: withToggle(form.memory, key, event.target.checked) })}
                />
                {t(label)}
              </label>
            ))}
          </div>

          {form.memory.enableVectorSearch === true && (
            <div className="mt-3">
              <VectorCollectionField form={form} setForm={setForm} />
            </div>
          )}

          {form.memory.enableTextSearch === true && (
            <div className="mt-3 flex flex-col gap-3">
              <Field label={t('fields.textSearchTime')}>
                <Select
                  testId="agent-text-search-time"
                  value={form.memory.textSearchTime ?? 'BeforeEachTurn'}
                  onChange={(value) =>
                    setForm({ ...form, memory: { ...form.memory, textSearchTime: value as TextSearchTimeOption } })
                  }
                >
                  {TEXT_SEARCH_TIMES.map((time) => (
                    <option key={time} value={time}>
                      {t(`agentEditor.textSearchTime.${time}`)}
                    </option>
                  ))}
                </Select>
              </Field>
              <Field label={t('fields.textSearchCitationsPrompt')} hint={t('agentEditor.textSearchCitationsHint')}>
                <TextArea
                  data-testid="agent-text-search-citations"
                  rows={2}
                  value={form.memory.textSearchCitationsPrompt ?? ''}
                  onChange={(event) =>
                    setForm({
                      ...form,
                      memory: {
                        ...form.memory,
                        textSearchCitationsPrompt: event.target.value.length > 0 ? event.target.value : null,
                      },
                    })
                  }
                />
              </Field>
            </div>
          )}

          {form.memory.enableConversationMemory === true && (
            <div className="mt-3">
              <Field label={t('fields.conversationMemorySearch')}>
                <Select
                  testId="agent-conversation-memory-search"
                  value={form.memory.conversationMemorySearch ?? 'BeforeEachTurn'}
                  onChange={(value) =>
                    setForm({
                      ...form,
                      memory: { ...form.memory, conversationMemorySearch: value as ConversationMemorySearchOption },
                    })
                  }
                >
                  {CONVERSATION_MEMORY_SEARCHES.map((search) => (
                    <option key={search} value={search}>
                      {t(`agentEditor.conversationMemorySearch.${search}`)}
                    </option>
                  ))}
                </Select>
              </Field>
              <p className="mt-1 text-sm text-muted">{t('agentEditor.conversationMemoryNotice')}</p>
            </div>
          )}
        </div>

        <div className="mt-5 border-t border-line pt-4">
          <p className="mb-2 text-sm font-medium text-muted">{t('agentEditor.workspace')}</p>
          <label className="flex cursor-pointer items-center gap-2 text-sm">
            <input
              type="checkbox"
              data-testid="agent-workspace-enabled"
              className="accent-[var(--tracon-accent)]"
              checked={form.workspace.enabled === true}
              onChange={(event) => setForm({ ...form, workspace: withWorkspaceEnabled(event.target.checked) })}
            />
            {t('fields.enableWorkspace')}
          </label>

          {form.workspace.enabled === true && (
            <div className="mt-3 flex flex-col gap-2">
              <label className="flex cursor-pointer items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  data-testid="agent-workspace-read-only"
                  className="accent-[var(--tracon-accent)]"
                  checked={form.workspace.readOnly === true}
                  onChange={(event) => setForm({ ...form, workspace: { ...form.workspace, readOnly: event.target.checked } })}
                />
                {t('fields.workspaceReadOnly')}
              </label>
              <label className="flex cursor-pointer items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  data-testid="agent-workspace-disable-read-approval"
                  className="accent-[var(--tracon-accent)]"
                  checked={form.workspace.disableReadApproval === true}
                  onChange={(event) =>
                    setForm({ ...form, workspace: { ...form.workspace, disableReadApproval: event.target.checked } })
                  }
                />
                {t('fields.workspaceDisableReadApproval')}
              </label>
              <p className="mt-1 text-sm text-muted">{t('agentEditor.workspaceNotice')}</p>
            </div>
          )}
        </div>

        <div className="mt-5 border-t border-line pt-4">
          <p className="mb-2 text-sm font-medium text-muted">{t('agentEditor.cancellation')}</p>
          <label className="flex cursor-pointer items-center gap-2 text-sm">
            <input
              type="checkbox"
              data-testid="agent-persist-partial-on-cancel"
              className="accent-[var(--tracon-accent)]"
              checked={form.persistPartialMessagesOnCancellation}
              onChange={(event) => setForm({ ...form, persistPartialMessagesOnCancellation: event.target.checked })}
            />
            {t('fields.persistPartialMessagesOnCancellation')}
          </label>
          <p className="mt-1 text-sm text-muted">{t('agentEditor.persistPartialNotice')}</p>
          <label className="mt-3 flex cursor-pointer items-center gap-2 text-sm">
            <input
              type="checkbox"
              data-testid="agent-allow-message-injection"
              className="accent-[var(--tracon-accent)]"
              checked={form.allowMessageInjection}
              onChange={(event) => setForm({ ...form, allowMessageInjection: event.target.checked })}
            />
            {t('fields.allowMessageInjection')}
          </label>
          <p className="mt-1 text-sm text-muted wrap-anywhere">{t('agentEditor.allowMessageInjectionNotice')}</p>
        </div>
      </div>
    </Panel>
  );
}
