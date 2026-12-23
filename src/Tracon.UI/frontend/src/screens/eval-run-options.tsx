import { useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { EvalRunTriggerRequest } from '@tracon/client';
import { client, unwrapAs } from '../lib/api';
import { useT } from '../lib/i18n';
import type { AgentDefinition, AgentDetailResponse, EvalCase, ModelProviderDescriptor } from '../lib/server-types';
import { AgentVersionSelect } from '../components/agent-version-select';
import { Button, ErrorNote, Field, Loading, TextInput } from '../components/ui';

/** The most repetitions the server accepts. */
const maxRepetitions = 100;

/** The options of one eval run as the operator edits them. */
export interface RunOptionsDraft {
  model: string;
  version: number | null;
  repetitions: string;
}

/**
 * How many times each case runs: `undefined` for an empty field (the server's default, once), `null` for a value the
 * server would refuse.
 */
function parseRepetitions(text: string): number | undefined | null {
  const trimmed = text.trim();

  if (trimmed.length === 0) return undefined;

  const value = /^\d+$/.test(trimmed) ? Number(trimmed) : Number.NaN;

  return value >= 1 && value <= maxRepetitions ? value : null;
}

/**
 * The body of the run: an empty field is left out, so it means the server's own default. `null` when the repetition
 * count is one the server refuses; nothing is sent then.
 */
export function runTriggerBody(draft: RunOptionsDraft): EvalRunTriggerRequest | null {
  const repetitions = parseRepetitions(draft.repetitions);

  if (repetitions === null) return null;

  const model = draft.model.trim();

  return {
    ...(model.length > 0 ? { modelId: model } : {}),
    ...(draft.version === null ? {} : { agentVersion: draft.version }),
    ...(repetitions === undefined ? {} : { numRepetitions: repetitions }),
  };
}

/**
 * The run with options: another model of the agent's provider, a definition version and a repetition count. It states how
 * many times the agent is called, because every call is billed.
 */
export function EvalRunOptions({
  agentName,
  cases,
  busy,
  onRun,
}: {
  agentName: string;
  /** The stored cases: the ones a run calls the agent for. `undefined` until they are read: no number is stated then. */
  cases: readonly EvalCase[] | undefined;
  busy: boolean;
  onRun: (body: EvalRunTriggerRequest) => void;
}): ReactNode {
  const t = useT();
  const [draft, setDraft] = useState<RunOptionsDraft>({ model: '', version: null, repetitions: '' });
  const agent = useQuery({
    queryKey: ['agent', agentName],
    queryFn: () =>
      unwrapAs<AgentDetailResponse>()(client.GET('/api/agents/{name}', { params: { path: { name: agentName } } })),
  });
  const providers = useQuery({
    queryKey: ['models'],
    queryFn: () => unwrapAs<ModelProviderDescriptor[]>()(client.GET('/api/models')),
  });
  // The version select reads the same list; a chosen version is what the run compiles, so its model is read from it.
  const versions = useQuery({
    queryKey: ['agent-versions', agentName],
    enabled: draft.version !== null,
    queryFn: () =>
      unwrapAs<AgentDefinition[]>()(client.GET('/api/agents/{name}/versions', { params: { path: { name: agentName } } })),
  });

  if (agent.isPending) {
    return <Loading rows={3} />;
  }

  if (agent.isError) {
    return (
      <div className="p-4">
        <ErrorNote error={agent.error} onRetry={() => void agent.refetch()} />
      </div>
    );
  }

  const { definition, descriptor } = agent.data;
  // A factory agent has no definition, so the server refuses a model for it. An agent source's agent is different: the
  // detail returns no definition for one of a definition source, whose model the server does change. The field stays
  // there, and the server's answer says when a source built its agent itself.
  const modelRefused = descriptor.origin === 'Code' && definition === null;
  const binding =
    draft.version === null
      ? (definition?.model ?? descriptor.model)
      : (versions.data?.find((item) => item.version === draft.version)?.model ?? null);
  const models = providers.data?.find((provider) => provider.name === binding?.provider)?.models ?? [];
  const repetitions = parseRepetitions(draft.repetitions);
  const body = runTriggerBody(draft);
  const canRun = body !== null && cases !== undefined && cases.length > 0;
  // A multi-turn case calls the agent once for each turn.
  const turns = (cases ?? []).reduce((total, item) => total + 1 + (item.followUpTurns?.length ?? 0), 0);

  return (
    <form
      className="grid gap-3 p-4 sm:grid-cols-3"
      onSubmit={(event) => {
        event.preventDefault();

        if (canRun) onRun(body);
      }}
    >
      {modelRefused ? (
        <p className="text-sm text-muted sm:col-span-3">{t('evals.options.modelUnavailable')}</p>
      ) : (
        <div>
          <Field
            label={t('common.model')}
            hint={
              binding === null
                ? t('evals.options.modelHintUnknown')
                : t('evals.options.modelHint', { provider: binding.provider, model: binding.model })
            }
          >
            {(ids) => (
              <>
                {/* Free text with suggestions: the catalog is what the provider is known to have, not an allow list. */}
                <TextInput
                  {...ids}
                  data-testid="eval-options-model"
                  list="eval-options-models"
                  autoComplete="off"
                  spellCheck={false}
                  placeholder={binding?.model}
                  value={draft.model}
                  onChange={(event) => setDraft({ ...draft, model: event.target.value })}
                />
                <datalist id="eval-options-models">
                  {models.map((model) => (
                    <option key={model.name} value={model.name} />
                  ))}
                </datalist>
              </>
            )}
          </Field>
          {providers.isError && <ErrorNote error={providers.error} onRetry={() => void providers.refetch()} />}
        </div>
      )}
      {/* Only a stored agent has a version history; a code agent and an agent source's own have none. */}
      {descriptor.origin === 'Database' && (
        <AgentVersionSelect
          name={agentName}
          pinned={draft.version}
          onChange={(version) => setDraft({ ...draft, version })}
          label={t('evals.options.version')}
          hint={t('evals.options.versionHint')}
          testId="eval-options-version"
        />
      )}
      <Field
        label={t('evals.options.repetitions')}
        hint={t('evals.options.repetitionsHint')}
        error={repetitions === null ? t('evals.options.repetitionsInvalid') : undefined}
      >
        {(ids) => (
          <TextInput
            {...ids}
            data-testid="eval-options-repetitions"
            inputMode="numeric"
            placeholder="1"
            value={draft.repetitions}
            onChange={(event) => setDraft({ ...draft, repetitions: event.target.value })}
          />
        )}
      </Field>
      <div className="flex flex-wrap items-center gap-3 sm:col-span-3">
        <Button type="submit" tone="primary" busy={busy} disabled={!canRun}>
          {t('evals.options.run')}
        </Button>
        {repetitions !== null && cases !== undefined && (
          <p className="text-sm text-muted" data-testid="eval-options-calls">
            {t('evals.options.calls', {
              count: turns * (repetitions ?? 1),
              cases: cases.length,
              repetitions: repetitions ?? 1,
            })}
          </p>
        )}
      </div>
    </form>
  );
}
