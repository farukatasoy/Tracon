import { useQueries, type UseQueryResult } from '@tanstack/react-query';
import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { client, unwrap } from '../../../lib/api';
import { useT } from '../../../lib/i18n';
import { Field, Select } from '../../../components/ui';
import type { AgentDescriptor, AgentDetailResponse } from '../../../lib/server-types';
import type { FormState } from '../model';

/**
 * The stored agent whose instructions are put before this agent's.
 *
 * Only an agent in the definition store can be a block, and a block may not reference another block,
 * which the server refuses. The catalogue list does not say which agents reference one, so each
 * candidate's definition is read - only while the group is open.
 */
export function SharedInstructionsField({
  form,
  setForm,
  agents,
  open,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
  agents: UseQueryResult<AgentDescriptor[]>;
  open: boolean;
}): ReactNode {
  const t = useT();
  const candidates = (agents.data ?? []).filter((agent) => agent.origin === 'Database' && agent.name !== form.name);
  const details = useQueries({
    queries: candidates.map((agent) => ({
      // Its own key: an editor opened later must not start from a copy cached here.
      queryKey: ['agent-shared-block', agent.name],
      queryFn: () =>
        unwrap(client.GET('/api/agents/{name}', { params: { path: { name: agent.name } } })) as Promise<AgentDetailResponse>,
      enabled: open,
      retry: false,
    })),
  });

  // An agent whose definition could not be read is still offered: the server refuses a chain.
  const offered = candidates
    .map((agent) => agent.name)
    .filter((_, index) => {
      const detail = details[index];

      return detail?.isError === true || (detail?.data !== undefined && !detail.data.definition?.sharedInstructionsName);
    });
  const current = form.sharedInstructionsName ?? '';

  return (
    <Field label={t('agentEditor.sharedInstructions')} hint={t('agentEditor.sharedInstructionsHint')}>
      {(ids) => (
        <Select
          {...ids}
          testId="agent-shared-instructions"
          value={current}
          onChange={(value) => setForm({ ...form, sharedInstructionsName: value.length > 0 ? value : null })}
        >
          <option value="">{t('agentEditor.sharedInstructionsNone')}</option>
          {current.length > 0 && !offered.includes(current) && <option value={current}>{current}</option>}
          {offered.map((name) => (
            <option key={name} value={name}>
              {name}
            </option>
          ))}
        </Select>
      )}
    </Field>
  );
}
