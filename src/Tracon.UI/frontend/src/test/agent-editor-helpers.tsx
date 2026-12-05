import userEvent from '@testing-library/user-event';
import { expect } from 'vitest';
import { fixture } from './api-fixtures';
import { screen, waitFor } from './render';

export const providers = [
  { name: 'anthropic', displayName: 'Anthropic', status: 'Unknown', models: [{ name: 'claude', contextWindowTokens: null }] },
  { name: 'openai', displayName: 'OpenAI', status: 'Unknown', models: [] },
];

export const fullDefinition = {
  name: 'support',
  displayName: 'Support',
  description: 'Answers support questions.',
  instructions: 'Be brief.',
  instructionsByCulture: {},
  model: { provider: 'anthropic', model: 'claude', temperature: null, maxOutputTokens: null, topP: null, reasoningEffort: null, responseFormat: null, fallbacks: [] },
  toolNames: [],
  skillNames: [],
  extensionNames: [],
  callableAgents: [],
  harness: null,
  compaction: null,
  memory: null,
  origin: 'Database',
  version: 1,
};

/** Empty catalogue lists for every section — enough for the screen to settle without a section-specific override. */
/**
 * The provider list is a query of its own, and the field is on the screen before the list is: choosing at once finds no
 * option. Wait for the option, then choose it.
 */
export async function chooseProvider(user: ReturnType<typeof userEvent.setup>, provider: string): Promise<void> {
  const select = screen.getByLabelText(/^Provider/);

  await waitFor(() => expect(select.querySelector(`option[value="${provider}"]`)).not.toBeNull());
  await user.selectOptions(select, provider);
}

/**
 * A loop criterion's kind list comes from the catalog, a query of its own, and the criterion's row is drawn from the stored
 * agent before it: choosing at once finds no option. Wait for the option, then choose it.
 */
export async function chooseCriterionKind(user: ReturnType<typeof userEvent.setup>, index: number, kind: string): Promise<void> {
  const select = (await screen.findByTestId(`loop-criterion-kind-${index}`)) as HTMLSelectElement;

  await waitFor(() => expect(Array.from(select.options).some((option) => option.value === kind)).toBe(true));
  await user.selectOptions(select, kind);
}

export function baseOverrides() {
  return [
    fixture('GET', 'api/tools', []),
    fixture('GET', 'api/skills', []),
    fixture('GET', 'api/agent-extensions', []),
    fixture('GET', 'api/agents', []),
    fixture('GET', 'api/models', providers),
  ];
}
