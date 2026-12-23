import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { useT } from '../../../lib/i18n';
import { Button, Field, Panel, Select, TextArea, TextInput } from '../../../components/ui';
import { MAX_AGENT_MODES, toNumber, withDefaultMode, withModes, type FormState } from '../model';

const HARNESS_TOGGLES = [
  ['disableCompaction', 'fields.disableCompaction'],
  ['disableTodoProvider', 'fields.disableTodoProvider'],
  ['disableFileMemory', 'fields.disableFileMemory'],
  ['enableWebSearch', 'fields.enableWebSearch'],
  ['disableToolAutoApproval', 'fields.requireToolApproval'],
] as const;

/** The operating modes of the agent; with no rows the framework's plan and execute modes apply. */
function ModeList({
  form,
  setForm,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
}): ReactNode {
  const t = useT();
  const modes = form.harness.modes ?? [];
  const change = (next: typeof modes, removed?: number) => setForm(withModes(form, next, removed));

  return (
    <div className="border-t border-line pt-4" data-testid="agent-modes">
      <p className="text-sm font-medium text-muted">{t('agentEditor.modes')}</p>
      <p className="mt-1 text-sm text-muted">{t('agentEditor.modesHint')}</p>

      {modes.map((mode, index) => (
        <div key={index} className="mt-3 grid gap-3 sm:grid-cols-[minmax(0,12rem)_minmax(0,1fr)_auto] sm:items-end">
          <Field label={t('fields.modeName')} required>
            <TextInput
              data-testid={`agent-mode-name-${index}`}
              value={mode.name}
              onChange={(event) =>
                change(modes.map((item, position) => (position === index ? { ...item, name: event.target.value } : item)))
              }
            />
          </Field>
          <Field label={t('fields.modeInstructions')} required>
            <TextArea
              data-testid={`agent-mode-instructions-${index}`}
              rows={1}
              value={mode.instructions}
              onChange={(event) =>
                change(
                  modes.map((item, position) =>
                    position === index ? { ...item, instructions: event.target.value } : item,
                  ),
                )
              }
            />
          </Field>
          <Button tone="ghost" onClick={() => change(modes.filter((_, position) => position !== index), index)}>
            {t('agentEditor.removeMode')}
          </Button>
        </div>
      ))}

      <div className="mt-3 flex flex-wrap items-end gap-4">
        <Button
          testId="agent-add-mode"
          disabled={modes.length >= MAX_AGENT_MODES}
          onClick={() => change([...modes, { name: '', instructions: '' }])}
        >
          {t('agentEditor.addMode')}
        </Button>
        {modes.length > 0 && (
          <Field label={t('fields.defaultMode')}>
            <Select
              testId="agent-default-mode"
              value={form.defaultModeRow?.toString() ?? ''}
              onChange={(value) => setForm(withDefaultMode(form, value.length > 0 ? Number(value) : null))}
            >
              <option value="">{t('agentEditor.defaultModeFirst')}</option>
              {modes.map((mode, index) =>
                mode.name.length > 0 || index === form.defaultModeRow ? (
                  <option key={index} value={index}>
                    {mode.name}
                  </option>
                ) : null,
              )}
            </Select>
          </Field>
        )}
      </div>
    </div>
  );
}

export function HarnessSection({
  form,
  setForm,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
}): ReactNode {
  const t = useT();

  return (
    <Panel title={t('agentDetail.harness')}>
      <div className="p-4">
        <label className="flex cursor-pointer items-center gap-2 text-base">
          <input
            type="checkbox"
            className="accent-[var(--tracon-accent)]"
            checked={form.harnessEnabled}
            onChange={(event) => setForm({ ...form, harnessEnabled: event.target.checked })}
          />
          {t('agentEditor.harnessEnable')}
        </label>
        <p className="mt-1 text-sm text-muted">{t('agentEditor.harnessNotice')}</p>
        {/* The loop is a harness setting: with the harness off, toRequest sends no
            harness at all, so a loop still in the form would be dropped in silence. */}
        {!form.harnessEnabled && form.harness.loop != null && (
          <p className="mt-2 text-sm text-warn" data-testid="loop-dropped">
            {t('agentEditor.loop.dropped')}
          </p>
        )}

        {form.harnessEnabled && (
          <div className="mt-4 grid gap-4 sm:grid-cols-2">
            <Field label={t('fields.maxContextWindowTokens')}>
              <TextInput
                inputMode="numeric"
                value={form.harness.maxContextWindowTokens?.toString() ?? ''}
                placeholder="32000"
                onChange={(event) =>
                  setForm({
                    ...form,
                    harness: { ...form.harness, maxContextWindowTokens: toNumber(event.target.value) },
                  })
                }
              />
            </Field>
            <Field label={t('fields.maxIterations')}>
              <TextInput
                inputMode="numeric"
                value={form.harness.maximumIterationsPerRequest?.toString() ?? ''}
                placeholder="8"
                onChange={(event) =>
                  setForm({
                    ...form,
                    harness: {
                      ...form.harness,
                      maximumIterationsPerRequest: toNumber(event.target.value),
                    },
                  })
                }
              />
            </Field>
            <div className="sm:col-span-2 flex flex-wrap gap-x-5 gap-y-2">
              {HARNESS_TOGGLES.map(([key, label]) => (
                <label key={key} className="flex cursor-pointer items-center gap-2 text-sm">
                  <input
                    type="checkbox"
                    className="accent-[var(--tracon-accent)]"
                    checked={form.harness[key] === true}
                    onChange={(event) =>
                      setForm({
                        ...form,
                        harness: {
                          ...form.harness,
                          [key]: event.target.checked,
                          // A stored definition may still carry the old off switch;
                          // the server refuses both at once.
                          ...(key === 'enableWebSearch' && event.target.checked ? { disableWebSearch: false } : {}),
                        },
                      })
                    }
                  />
                  {t(label)}
                </label>
              ))}
            </div>
            <div className="sm:col-span-2">
              <Field label={t('fields.harnessInstructions')} hint={t('agentEditor.harnessInstructionsHint')}>
                <TextArea
                  data-testid="agent-harness-instructions"
                  rows={3}
                  value={form.harness.harnessInstructions ?? ''}
                  onChange={(event) =>
                    setForm({
                      ...form,
                      harness: {
                        ...form.harness,
                        harnessInstructions: event.target.value.length > 0 ? event.target.value : null,
                      },
                    })
                  }
                />
              </Field>
            </div>
            {form.harness.disableAgentModeProvider !== true && (
              <div className="sm:col-span-2">
                <ModeList form={form} setForm={setForm} />
              </div>
            )}
          </div>
        )}
      </div>
    </Panel>
  );
}
