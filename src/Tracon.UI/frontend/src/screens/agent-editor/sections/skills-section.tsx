import type { UseQueryResult } from '@tanstack/react-query';
import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { useT } from '../../../lib/i18n';
import { Badge, ErrorNote, Field, Loading, Mono, Panel, Surface, TextArea } from '../../../components/ui';
import type { AgentSkillDefinition } from '../../../lib/server-types';
import type { FormState } from '../model';
import { SkillOriginBadge } from '../../skills/origin-badge';

export function SkillsSection({
  form,
  setForm,
  skills,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
  skills: UseQueryResult<AgentSkillDefinition[]>;
}): ReactNode {
  const t = useT();

  return (
    <Panel title={t('nav.skills')}>
      <div className="p-4">
        {skills.isPending && <Loading rows={3} />}
        {skills.isError && <ErrorNote error={skills.error} onRetry={() => void skills.refetch()} />}
        {skills.isSuccess && skills.data.length === 0 && (
          <p className="text-base text-subtle">{t('agentEditor.noSkills')}</p>
        )}
        <p className="mb-3 text-sm text-muted">{t('agentEditor.skillLimit')}</p>
        <label className="mb-3 flex cursor-pointer items-start gap-2.5 text-sm">
          <input
            type="checkbox"
            className="mt-0.5 accent-[var(--tracon-accent)]"
            checked={form.skills.disableReadApproval === true}
            onChange={(event) =>
              setForm({ ...form, skills: { ...form.skills, disableReadApproval: event.target.checked } })
            }
          />
          <span className="min-w-0">
            {t('fields.disableSkillReadApproval')}
            <span className="block text-muted">{t('agentEditor.skillReadApprovalHint')}</span>
          </span>
        </label>
        <div className="mb-3">
          <Field label={t('fields.skillInstructionPrompt')} hint={t('agentEditor.skillInstructionHint')}>
            <TextArea
              data-testid="agent-skill-instruction"
              rows={3}
              value={form.skills.instructionPrompt ?? ''}
              onChange={(event) =>
                setForm({
                  ...form,
                  skills: {
                    ...form.skills,
                    instructionPrompt: event.target.value.length > 0 ? event.target.value : null,
                  },
                })
              }
            />
          </Field>
        </div>
        <div className="flex flex-col gap-1.5">
          {(skills.data ?? []).map((skill) => {
            const checked = form.skillNames.includes(skill.name);
            // Local and remote (MCP) skills share the per-agent limit.
            const limitReached = form.skillNames.length + form.mcpSkills.length >= 10;

            return (
              <Surface
                as="label"
                tone="interactive"
                key={skill.name}
                className="flex cursor-pointer items-start gap-2.5 px-3 py-2"
              >
                <input
                  type="checkbox"
                  className="mt-0.5 accent-[var(--tracon-accent)]"
                  checked={checked}
                  disabled={!skill.enabled || (!checked && limitReached)}
                  onChange={() =>
                    setForm({
                      ...form,
                      skillNames: checked
                        ? form.skillNames.filter((item) => item !== skill.name)
                        : [...form.skillNames, skill.name],
                    })
                  }
                />
                <span className="min-w-0">
                  <Mono className="font-medium">{skill.name}</Mono>
                  {/* A stored skill is the tenant's own and needs no mark; code and disk
                      skills ship with the deployment. */}
                  {skill.origin !== 'Database' && <SkillOriginBadge origin={skill.origin} hint={false} />}
                  {!skill.enabled && <Badge tone="warn">{t('common.disabled')}</Badge>}
                  <span className="block text-sm text-muted">{skill.description}</span>
                </span>
              </Surface>
            );
          })}
        </div>
      </div>
    </Panel>
  );
}
