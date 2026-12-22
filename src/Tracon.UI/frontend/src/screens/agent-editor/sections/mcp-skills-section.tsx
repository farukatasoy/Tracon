import type { UseQueryResult } from '@tanstack/react-query';
import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { useT } from '../../../lib/i18n';
import { Button, Panel, TextInput } from '../../../components/ui';
import type { McpServerDefinition } from '../../../lib/server-types';
import type { FormState, McpSkillRow } from '../model';

/**
 * Skills of the tenant's MCP servers, one row per skill: server, skill name and an optional content pin.
 *
 * The server checks the rows when the agent is saved or validated, so this section does not repeat its
 * rules: it only says up front the two things the form itself can cause — the shared skill limit and a
 * read approval that is turned off.
 */
export function McpSkillsSection({
  form,
  setForm,
  servers,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
  servers: UseQueryResult<McpServerDefinition[]>;
}): ReactNode {
  const t = useT();
  const limitReached = form.skillNames.length + form.mcpSkills.length >= 10;

  const change = (index: number, patch: Partial<McpSkillRow>): void =>
    setForm({
      ...form,
      mcpSkills: form.mcpSkills.map((row, rowIndex) => (rowIndex === index ? { ...row, ...patch } : row)),
    });

  return (
    <Panel title={t('agentEditor.mcpSkills')}>
      <div className="flex flex-col gap-3 p-4">
        <p className="text-sm text-muted">{t('agentEditor.mcpSkillsNotice')}</p>
        {form.mcpSkills.length > 0 && form.skills.disableReadApproval === true && (
          <p role="alert" className="text-sm text-warn">
            {t('agentEditor.mcpSkillsReadApproval')}
          </p>
        )}
        <datalist id="mcp-skill-servers">
          {(servers.data ?? []).map((server) => (
            <option key={server.name} value={server.name} />
          ))}
        </datalist>
        {form.mcpSkills.map((row, index) => (
          <div key={index} className="flex flex-col gap-2 rounded border border-line p-3">
            <div className="flex flex-col gap-2 sm:flex-row">
              <TextInput
                value={row.server}
                list="mcp-skill-servers"
                aria-label={t('agentEditor.mcpSkillServer')}
                placeholder={t('agentEditor.mcpSkillServer')}
                data-testid={`mcp-skill-server-${index}`}
                onChange={(event) => change(index, { server: event.target.value })}
              />
              <TextInput
                value={row.name}
                aria-label={t('agentEditor.mcpSkillName')}
                placeholder={t('agentEditor.mcpSkillName')}
                data-testid={`mcp-skill-name-${index}`}
                onChange={(event) => change(index, { name: event.target.value })}
              />
            </div>
            <div className="flex items-center gap-2">
              <TextInput
                value={row.contentSha256}
                aria-label={t('agentEditor.mcpSkillPin')}
                placeholder={t('agentEditor.mcpSkillPin')}
                data-testid={`mcp-skill-pin-${index}`}
                onChange={(event) => change(index, { contentSha256: event.target.value })}
              />
              <Button
                type="button"
                tone="ghost"
                testId={`remove-mcp-skill-${index}`}
                onClick={() =>
                  setForm({ ...form, mcpSkills: form.mcpSkills.filter((_, rowIndex) => rowIndex !== index) })
                }
              >
                {t('agentEditor.removeMcpSkill')}
              </Button>
            </div>
          </div>
        ))}
        <Button
          type="button"
          testId="add-mcp-skill"
          className="self-start"
          disabled={limitReached}
          onClick={() =>
            setForm({ ...form, mcpSkills: [...form.mcpSkills, { server: '', name: '', contentSha256: '' }] })
          }
        >
          {t('agentEditor.addMcpSkill')}
        </Button>
      </div>
    </Panel>
  );
}
