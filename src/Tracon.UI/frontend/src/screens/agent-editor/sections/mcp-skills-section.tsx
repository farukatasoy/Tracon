import { useQueries, type UseQueryResult } from '@tanstack/react-query';
import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { client, unwrap } from '../../../lib/api';
import { useT } from '../../../lib/i18n';
import { Button, Panel, Select, TextInput } from '../../../components/ui';
import type { McpServerDefinition } from '../../../lib/server-types';
import type { FormState, McpSkillRow } from '../model';

type ListedSkill = { name: string; contentSha256?: string | null };

/**
 * Skills of the tenant's MCP servers, one row per skill: server, skill name and an optional content pin.
 *
 * The name is a choice from what the server publishes, and choosing one pins the content it publishes now.
 * When the list does not come - the server is down or has no skills extension - the row takes the name as
 * text, so an unreachable server never keeps the agent from being edited.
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
  const known = new Set((servers.data ?? []).map((server) => server.name));
  const asked = [...new Set(form.mcpSkills.map((row) => row.server).filter((server) => known.has(server)))];

  // One request per server named in a row, and none for a name still being typed.
  const lists = useQueries({
    queries: asked.map((name) => ({
      queryKey: ['mcp-server-skills', name],
      queryFn: () =>
        unwrap(client.GET('/api/mcp-servers/{name}/skills', { params: { path: { name } } })) as Promise<ListedSkill[]>,
      retry: false,
    })),
  });
  const listOf = (server: string): ListedSkill[] | null => {
    const data = lists[asked.indexOf(server)]?.data;

    return Array.isArray(data) && data.length > 0 ? data : null;
  };
  const unlisted = lists.some((list) => list.isError);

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
        {form.mcpSkills.map((row, index) => {
          const listed = listOf(row.server);
          const skill = listed?.find((item) => item.name === row.name);
          const digest = skill?.contentSha256 ?? null;

          return (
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
                {listed === null ? (
                  <TextInput
                    value={row.name}
                    aria-label={t('agentEditor.mcpSkillName')}
                    placeholder={t('agentEditor.mcpSkillName')}
                    data-testid={`mcp-skill-name-${index}`}
                    onChange={(event) => change(index, { name: event.target.value })}
                  />
                ) : (
                  <Select
                    ariaLabel={t('agentEditor.mcpSkillName')}
                    testId={`mcp-skill-name-${index}`}
                    value={row.name}
                    onChange={(name) =>
                      change(index, { name, contentSha256: listed.find((item) => item.name === name)?.contentSha256 ?? '' })
                    }
                  >
                    <option value="">{t('agentEditor.mcpSkillChoose')}</option>
                    {/* A stored name the server no longer lists stays a choice, so a save keeps it. */}
                    {row.name.length > 0 && skill === undefined && <option value={row.name}>{row.name}</option>}
                    {listed.map((item) => (
                      <option key={item.name} value={item.name}>
                        {item.name}
                      </option>
                    ))}
                  </Select>
                )}
              </div>
              <div className="flex flex-wrap items-center gap-2">
                <div className="min-w-0 flex-1">
                  <TextInput
                    value={row.contentSha256}
                    aria-label={t('agentEditor.mcpSkillPin')}
                    placeholder={t('agentEditor.mcpSkillPin')}
                    data-testid={`mcp-skill-pin-${index}`}
                    onChange={(event) => change(index, { contentSha256: event.target.value })}
                  />
                </div>
                {digest !== null && digest !== row.contentSha256 && (
                  <Button
                    type="button"
                    testId={`pin-mcp-skill-${index}`}
                    onClick={() => change(index, { contentSha256: digest })}
                  >
                    {t('agentEditor.pinMcpSkill')}
                  </Button>
                )}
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
              {skill !== undefined && digest === null && (
                <p className="text-sm text-warn" data-testid={`mcp-skill-no-digest-${index}`}>
                  {t('agentEditor.mcpSkillNoDigest')}
                </p>
              )}
            </div>
          );
        })}
        {unlisted && (
          <p className="text-sm text-muted" data-testid="mcp-skills-unlisted">
            {t('agentEditor.mcpSkillsUnlisted')}
          </p>
        )}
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
