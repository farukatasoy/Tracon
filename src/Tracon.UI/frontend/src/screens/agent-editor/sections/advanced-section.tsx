import type { UseQueryResult } from '@tanstack/react-query';
import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { ParameterSchemaEditor } from '../../../components/parameter-schema-editor';
import { Field, GroupHeading, Panel, TextArea, TextInput } from '../../../components/ui';
import { useT } from '../../../lib/i18n';
import type { AgentDescriptor, McpServerDefinition } from '../../../lib/server-types';
import { useAutoOpen } from '../../../lib/use-auto-open';
import { hasInvalidAdvancedFields, hasUnsafeInteger, lifetimeValid, parseProviderSettings } from '../advanced-fields';
import type { FormState } from '../model';
import { McpResourcesField } from './mcp-resources-field';
import { MetadataField } from './metadata-field';
import { SharedInstructionsField } from './shared-instructions-field';

function advancedHasValue(form: FormState): boolean {
  return (
    form.parameters.length > 0 ||
    (form.sharedInstructionsName ?? '').length > 0 ||
    form.mcpResources.length > 0 ||
    form.providerSettings.length > 0 ||
    form.responseCache !== null ||
    form.metadata.length > 0
  );
}

/**
 * The settings most agents do not use: run parameters, a shared instructions block, MCP resources,
 * provider settings, the response cache and metadata. The group is closed until the definition holds
 * one of them.
 */
export function AdvancedSection({
  form,
  setForm,
  agents,
  servers,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
  agents: UseQueryResult<AgentDescriptor[]>;
  servers: UseQueryResult<McpServerDefinition[]>;
}): ReactNode {
  const t = useT();
  const [open, setOpen] = useAutoOpen(advancedHasValue(form));
  const settingsValid = parseProviderSettings(form.providerSettings).ok;
  const cacheOn = form.responseCache?.enabled === true;

  return (
    <Panel>
      <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)} data-testid="advanced-settings">
        <GroupHeading
          hasError={hasInvalidAdvancedFields(form)}
          className="rounded-surface px-4 py-2 text-section font-semibold tracking-tight"
        >
          {t('agentEditor.advanced')}
        </GroupHeading>
        <div className="flex flex-col gap-5 border-t border-line p-4">
          <div>
            <p className="mb-1 text-sm font-medium text-muted">{t('parameterSchema.title')}</p>
            <p className="mb-3 text-sm text-muted">{t('agentEditor.parametersHint')}</p>
            <ParameterSchemaEditor parameters={form.parameters} onChange={(parameters) => setForm({ ...form, parameters })} />
          </div>

          <SharedInstructionsField form={form} setForm={setForm} agents={agents} open={open} />

          <McpResourcesField form={form} setForm={setForm} servers={servers} />

          <div>
            <Field
              label={t('fields.providerSettings')}
              hint={t('agentEditor.providerSettingsHint')}
              error={settingsValid ? undefined : t('agentEditor.providerSettingsError')}
            >
              {(ids) => (
                <TextArea
                  {...ids}
                  rows={4}
                  data-testid="agent-provider-settings"
                  placeholder={'{\n  "openai.store": false\n}'}
                  value={form.providerSettings}
                  onChange={(event) => setForm({ ...form, providerSettings: event.target.value })}
                />
              )}
            </Field>
            {settingsValid && hasUnsafeInteger(form.providerSettings) && (
              <p className="mt-1 text-sm text-warn" data-testid="provider-settings-unsafe">
                {t('agentEditor.unsafeInteger')}
              </p>
            )}
          </div>

          <div>
            <label className="flex cursor-pointer items-center gap-2 text-sm">
              <input
                type="checkbox"
                className="accent-[var(--tracon-accent)]"
                data-testid="agent-response-cache"
                checked={cacheOn}
                onChange={(event) => {
                  // Off with nothing else in the block means no block; a stored lifetime is kept.
                  const enabled = event.target.checked;
                  const next = { ...form.responseCache, enabled };

                  setForm({ ...form, responseCache: enabled || next.lifetime !== undefined ? next : null });
                }}
              />
              {t('fields.responseCache')}
            </label>
            <p className="mt-1 text-sm text-muted">{t('agentEditor.responseCacheHint')}</p>
            {cacheOn && (
              <div className="mt-3 max-w-xs">
                <Field
                  label={t('fields.responseCacheLifetime')}
                  hint={t('agentEditor.responseCacheLifetimeHint')}
                  error={lifetimeValid(form.responseCacheLifetime) ? undefined : t('agentEditor.responseCacheLifetimeError')}
                >
                  {(ids) => (
                    <TextInput
                      {...ids}
                      data-testid="agent-response-cache-lifetime"
                      inputMode="decimal"
                      placeholder="600"
                      value={form.responseCacheLifetime}
                      onChange={(event) => setForm({ ...form, responseCacheLifetime: event.target.value })}
                    />
                  )}
                </Field>
              </div>
            )}
          </div>

          <MetadataField form={form} setForm={setForm} />
        </div>
      </details>
    </Panel>
  );
}
