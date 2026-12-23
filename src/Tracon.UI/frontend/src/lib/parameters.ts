import type { AgentParameter, AgentParameterKind } from '@tracon/client';

export const PARAMETER_KINDS: readonly AgentParameterKind[] = ['Text', 'Number', 'Boolean'];

/** What a row can say at once about its name. The identifier rules are the server's answer. */
export type ParameterNameProblem = 'empty' | 'duplicate';

export function parameterNameProblems(parameters: readonly AgentParameter[]): (ParameterNameProblem | null)[] {
  return parameters.map((parameter, index) => {
    if (parameter.name.trim().length === 0) {
      return 'empty';
    }

    // Case sensitive, as the server compares names.
    return parameters.some((other, position) => position !== index && other.name === parameter.name) ? 'duplicate' : null;
  });
}

export function hasParameterNameProblems(parameters: readonly AgentParameter[]): boolean {
  return parameterNameProblems(parameters).some((problem) => problem !== null);
}

export function newParameter(): AgentParameter {
  return { name: '', kind: 'Text', required: false, defaultValue: null, description: null };
}
