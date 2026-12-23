import { useEffect, useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { client, unwrap, unwrapAs } from '../lib/api';
import { Link } from '../lib/router';
import { absoluteTime, relativeTime, shortId } from '../lib/format';
import { useT } from '../lib/i18n';
import {
  Badge,
  Button,
  Empty,
  ErrorNote,
  Field,
  JsonView,
  LinkButton,
  Loading,
  Mono,
  PageHeader,
  Panel,
  Table,
  Td,
  TextArea,
  TextInput,
  Th,
} from '../components/ui';
import { Tooltip } from '../components/tooltip';
import { PassRateBar } from './evals';
import { EvalRunOptions } from './eval-run-options';
import type {
  EvalCaseInput,
  EvalRunStatus,
  EvalRunTriggerRequest,
  TraconMetaResponse as Meta,
} from '@tracon/client';
import type { EvalCase, EvalRun, EvalSuite } from '../lib/server-types';

/**
 * One expected tool call as the operator edits it. `arguments` is the JSON text
 * of an object, kept as text so a half-typed value is not thrown away; empty
 * means "check only that the tool was called".
 */
interface ToolCallDraft {
  name: string;
  arguments: string;
}

/** A follow-up turn as the screen edits it. */
interface TurnDraft {
  query: string;
  expectedOutput: string | null;
  toolCalls: ToolCallDraft[];
}

/**
 * A case as the screen edits it. It is a case input with the expected tool
 * calls held as text; `toInput` turns it back for the save.
 */
type CaseDraft = Omit<EvalCaseInput, 'expectedToolCalls' | 'followUpTurns'> & {
  toolCalls: ToolCallDraft[];
  turns: TurnDraft[];
};

/** The most turns a case may have, the case's own query included; the server refuses more. */
const maxTurns = 20;

function emptyCase(): CaseDraft {
  return { query: '', expectedOutput: null, toolCalls: [], turns: [], context: null };
}

function argumentsText(value: unknown): string {
  return value === null || value === undefined ? '' : JSON.stringify(value, null, 2);
}

/**
 * What an arguments text stands for. `unsafe` is a JSON object that holds a
 * number JavaScript cannot keep exact: an integer past 2^53, or one too large
 * to be finite. `JSON.parse` rounds it (`1234567890123456789` becomes
 * `1234567890123456800`) and `JSON.stringify` writes the rounded value back, so
 * a save would change what the case expects without a word.
 */
type ParsedArguments =
  | { state: 'empty' }
  | { state: 'object'; value: Record<string, unknown> }
  | { state: 'invalid' }
  | { state: 'unsafe' };

function holdsUnsafeNumber(value: unknown): boolean {
  if (typeof value === 'number') return !Number.isFinite(value) || (Number.isInteger(value) && !Number.isSafeInteger(value));
  if (Array.isArray(value)) return value.some(holdsUnsafeNumber);
  if (typeof value === 'object' && value !== null) return Object.values(value).some(holdsUnsafeNumber);

  return false;
}

function parseArguments(text: string): ParsedArguments {
  if (text.trim().length === 0) return { state: 'empty' };

  try {
    const parsed: unknown = JSON.parse(text);

    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      return { state: 'invalid' };
    }

    return holdsUnsafeNumber(parsed)
      ? { state: 'unsafe' }
      : { state: 'object', value: parsed as Record<string, unknown> };
  } catch {
    return { state: 'invalid' };
  }
}

function areSavableCalls(calls: ToolCallDraft[]): boolean {
  return calls.every((call) => {
    const { state } = parseArguments(call.arguments);

    return call.name.trim().length > 0 && (state === 'empty' || state === 'object');
  });
}

function isSavable(item: CaseDraft): boolean {
  return (
    item.query.trim().length > 0 &&
    areSavableCalls(item.toolCalls) &&
    item.turns.every((turn) => turn.query.trim().length > 0 && areSavableCalls(turn.toolCalls))
  );
}

function toCallDrafts(calls: EvalCase['expectedToolCalls'] | undefined): ToolCallDraft[] {
  return (calls ?? []).map((call) => ({ name: call.name, arguments: argumentsText(call.arguments) }));
}

function toDraft(item: EvalCase): CaseDraft {
  return {
    // The id and the parameter values travel back with every case that is
    // being kept. Dropping them here is not a cosmetic loss: the save
    // would read as "every case removed, every case added" in the
    // run-to-run diff, and a parameterized agent's cases would come back
    // with no values to run against.
    id: item.id,
    query: item.query,
    expectedOutput: item.expectedOutput ?? null,
    toolCalls: toCallDrafts(item.expectedToolCalls),
    turns: (item.followUpTurns ?? []).map((turn) => ({
      query: turn.query,
      expectedOutput: turn.expectedOutput ?? null,
      toolCalls: toCallDrafts(turn.expectedToolCalls),
    })),
    context: item.context ?? null,
    parameters: item.parameters ?? null,
  };
}

function toCalls(calls: ToolCallDraft[]): NonNullable<EvalCaseInput['expectedToolCalls']> {
  return calls.map((call) => {
    const parsed = parseArguments(call.arguments);

    return {
      name: call.name.trim(),
      ...(parsed.state === 'object' ? { arguments: parsed.value } : {}),
    };
  });
}

function toInput({ toolCalls, turns, ...rest }: CaseDraft): EvalCaseInput {
  return {
    ...rest,
    expectedToolCalls: toCalls(toolCalls),
    // Left out for a single-turn case, so its body is the one it always had.
    ...(turns.length > 0
      ? {
          followUpTurns: turns.map((turn) => ({
            query: turn.query,
            expectedOutput: turn.expectedOutput,
            expectedToolCalls: toCalls(turn.toolCalls),
          })),
        }
      : {}),
  };
}

function StatusBadge({ status }: { status: EvalRunStatus }): ReactNode {
  const t = useT();

  switch (status) {
    case 'Completed':
      return <Badge tone="success">{t('runs.status.completed')}</Badge>;
    case 'Failed':
      return <Badge tone="danger">{t('runs.status.failed')}</Badge>;
    case 'Cancelled':
      return <Badge tone="warn">{t('runs.status.canceled')}</Badge>;
    case 'Running':
      return <Badge tone="info">{t('runs.status.running')}</Badge>;
    default:
      return <Badge>{t('jobs.status.pending')}</Badge>;
  }
}

function ToolCallsEditor({
  calls,
  onChange,
}: {
  calls: ToolCallDraft[];
  onChange: (value: ToolCallDraft[]) => void;
}): ReactNode {
  const t = useT();

  const argumentsError = (text: string): string | undefined => {
    switch (parseArguments(text).state) {
      case 'invalid':
        return t('evals.toolCall.argumentsInvalid');
      case 'unsafe':
        return t('evals.toolCall.argumentsUnsafe');
      default:
        return undefined;
    }
  };

  const setToolCall = (index: number, value: ToolCallDraft): void =>
    onChange(calls.map((call, i) => (i === index ? value : call)));

  return (
    <fieldset className="grid gap-2 sm:col-span-2">
      <legend className="text-xs font-medium text-muted">{t('evals.expectedToolCalls')}</legend>
      <p className="text-xs text-subtle">{t('evals.expectedToolCallsHint')}</p>
      {calls.map((call, index) => (
        <div key={index} className="grid gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,2fr)_auto]">
          <Field label={t('evals.toolCall.name')} required>
            <TextInput
              value={call.name}
              onChange={(event) => setToolCall(index, { ...call, name: event.target.value })}
            />
          </Field>
          <Field
            label={t('evals.toolCall.arguments')}
            hint={t('evals.toolCall.argumentsHint')}
            error={argumentsError(call.arguments)}
          >
            <TextArea
              // Tall enough for the pretty-printed object a stored call loads as.
              rows={Math.min(8, Math.max(2, call.arguments.split('\n').length))}
              spellCheck={false}
              value={call.arguments}
              placeholder={'{"orderId": "ORD-1001"}'}
              onChange={(event) => setToolCall(index, { ...call, arguments: event.target.value })}
            />
          </Field>
          <div className="sm:self-end">
            <Button tone="danger" onClick={() => onChange(calls.filter((_, i) => i !== index))}>
              {t('evals.toolCall.remove')}
            </Button>
          </div>
        </div>
      ))}
      <div>
        <Button onClick={() => onChange([...calls, { name: '', arguments: '' }])}>{t('evals.toolCall.add')}</Button>
      </div>
    </fieldset>
  );
}

function FollowUpTurnsEditor({
  turns,
  onChange,
}: {
  turns: TurnDraft[];
  onChange: (value: TurnDraft[]) => void;
}): ReactNode {
  const t = useT();

  const setTurn = (index: number, value: TurnDraft): void =>
    onChange(turns.map((turn, i) => (i === index ? value : turn)));

  const swap = (from: number, to: number): void =>
    onChange(turns.map((turn, i) => (i === from ? turns[to]! : i === to ? turns[from]! : turn)));

  return (
    <fieldset className="grid gap-3 sm:col-span-2">
      <legend className="text-xs font-medium text-muted">{t('evals.turns.title')}</legend>
      <p className="text-xs text-subtle">{t('evals.turns.hint')}</p>
      {turns.map((turn, index) => (
        // Turn 1 is the case's own query above, so the first follow-up turn is turn 2.
        <fieldset key={index} className="grid gap-3 border-l-2 border-line pl-3 sm:grid-cols-2">
          <legend className="text-xs font-medium text-muted">{t('evals.turn', { number: index + 2 })}</legend>
          <div className="sm:col-span-2">
            <Field label={t('evals.query')} required>
              <TextArea
                rows={2}
                value={turn.query}
                onChange={(event) => setTurn(index, { ...turn, query: event.target.value })}
              />
            </Field>
          </div>
          <Field label={t('evals.expectedOutput')} hint={t('evals.expectedOutputHint')}>
            <TextInput
              value={turn.expectedOutput ?? ''}
              onChange={(event) => setTurn(index, { ...turn, expectedOutput: event.target.value || null })}
            />
          </Field>
          <ToolCallsEditor calls={turn.toolCalls} onChange={(toolCalls) => setTurn(index, { ...turn, toolCalls })} />
          <div className="flex flex-wrap gap-2 sm:col-span-2">
            <Button disabled={index === 0} onClick={() => swap(index, index - 1)}>
              {t('evals.turns.moveUp')}
            </Button>
            <Button disabled={index === turns.length - 1} onClick={() => swap(index, index + 1)}>
              {t('evals.turns.moveDown')}
            </Button>
            <Button tone="danger" onClick={() => onChange(turns.filter((_, i) => i !== index))}>
              {t('evals.turns.remove')}
            </Button>
          </div>
        </fieldset>
      ))}
      <div>
        <Button
          disabled={turns.length + 1 >= maxTurns}
          onClick={() => onChange([...turns, { query: '', expectedOutput: null, toolCalls: [] }])}
        >
          {t('evals.turns.add')}
        </Button>
      </div>
    </fieldset>
  );
}

function CaseEditor({
  evalCase,
  onChange,
  onRemove,
}: {
  evalCase: CaseDraft;
  onChange: (value: CaseDraft) => void;
  onRemove: () => void;
}): ReactNode {
  const t = useT();

  return (
    <div className="grid gap-3 border-t border-line pt-3 sm:grid-cols-2">
      <div className="sm:col-span-2">
        <Field label={t('evals.query')} required>
          <TextArea
            rows={2}
            value={evalCase.query}
            placeholder={t('evals.queryPlaceholder')}
            onChange={(event) => onChange({ ...evalCase, query: event.target.value })}
          />
        </Field>
      </div>
      <Field label={t('evals.expectedOutput')} hint={t('evals.expectedOutputHint')}>
        <TextInput
          value={evalCase.expectedOutput ?? ''}
          onChange={(event) => onChange({ ...evalCase, expectedOutput: event.target.value || null })}
        />
      </Field>
      <ToolCallsEditor calls={evalCase.toolCalls} onChange={(toolCalls) => onChange({ ...evalCase, toolCalls })} />
      <FollowUpTurnsEditor turns={evalCase.turns} onChange={(turns) => onChange({ ...evalCase, turns })} />
      <div className="sm:col-span-2">
        <Field label={t('agentEditor.context')} hint={t('evals.contextHint')}>
          {/* Multi-line on purpose: a promoted case keeps the run's documents
              here as line-based blocks, and a single-line input drops the line
              breaks on the first edit. */}
          <TextArea
            rows={3}
            value={evalCase.context ?? ''}
            onChange={(event) => onChange({ ...evalCase, context: event.target.value || null })}
          />
        </Field>
      </div>
      <div>
        <Button tone="danger" onClick={onRemove}>
          {t('evals.removeCase')}
        </Button>
      </div>
    </div>
  );
}

/**
 * What the run list's checkboxes lead to: with two runs picked, the newer one opens with the older as its baseline, so
 * the diff reads "what changed since".
 */
function CompareBar({ picked }: { picked: EvalRun[] }): ReactNode {
  const t = useT();
  const [baseline, candidate] = [...picked].sort((left, right) => Date.parse(left.startedAt) - Date.parse(right.startedAt));

  return (
    <div className="flex flex-wrap items-center gap-3 border-b border-line p-3">
      {baseline !== undefined && candidate !== undefined ? (
        <LinkButton
          to={`evals/runs/${encodeURIComponent(candidate.id)}?baseline=${encodeURIComponent(baseline.id)}`}
          tone="primary"
        >
          {t('evals.compare.action')}
        </LinkButton>
      ) : (
        <p className="text-sm text-subtle">{t('evals.compare.hint')}</p>
      )}
    </div>
  );
}

export function EvalSuiteDetailScreen({ name, meta }: { name: string; meta: Meta }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const [cases, setCases] = useState<CaseDraft[]>([]);
  const [optionsOpen, setOptionsOpen] = useState(false);
  // The ids of the runs ticked for comparison. Only the ones the list still shows count: see `picked` below.
  const [compared, setCompared] = useState<string[]>([]);

  const suite = useQuery({
    queryKey: ['evalSuite', name],
    queryFn: () =>
      unwrapAs<EvalSuite>()(client.GET('/api/evals/{name}', { params: { path: { name } } })),
  });
  const existingCases = useQuery({
    queryKey: ['evalCases', name],
    queryFn: () =>
      unwrapAs<EvalCase[]>()(
        client.GET('/api/evals/{name}/cases', { params: { path: { name } } }),
      ),
  });
  const runs = useQuery({
    queryKey: ['evalRuns', name],
    queryFn: () =>
      unwrapAs<EvalRun[]>()(
        client.GET('/api/evals/{name}/runs', { params: { path: { name }, query: { take: 20 } } }),
      ),
    refetchInterval: 5_000,
  });

  useEffect(() => {
    if (!existingCases.isSuccess) return;

    setCases(existingCases.data.map(toDraft));
  }, [existingCases.isSuccess, existingCases.data]);

  const saveCases = useMutation({
    mutationFn: () =>
      unwrap(
        client.PUT('/api/evals/{name}/cases', {
          params: { path: { name } },
          body: cases.map(toInput),
        }),
      ),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['evalCases', name] }),
  });

  const trigger = useMutation({
    mutationFn: (body: EvalRunTriggerRequest) =>
      unwrap(client.POST('/api/evals/{name}/run', { params: { path: { name } }, body })),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['evalRuns', name] }),
  });

  if (suite.isPending) {
    return (
      <>
        <PageHeader title={name} />
        <Panel>
          <Loading rows={8} />
        </Panel>
      </>
    );
  }

  if (suite.isError) {
    return (
      <>
        <PageHeader title={name} />
        <Panel>
          <div className="p-4">
            <ErrorNote error={suite.error} onRetry={() => void suite.refetch()} />
          </div>
        </Panel>
      </>
    );
  }

  // A newer run can push a ticked one off the list. It has no checkbox to untick, so it must not count.
  const picked = (runs.data ?? []).filter((run) => compared.includes(run.id));

  return (
    <>
      <PageHeader
        title={suite.data.name}
        description={suite.data.description ?? t('evals.measures', { agent: suite.data.agentName })}
        actions={
          meta.roles.canOperate && (
            <>
              <LinkButton to="evals" tone="ghost">
                {t('nav.evals')}
              </LinkButton>
              {/* 🚨 A decision surface: pressing this spends model calls. How
                  many, against which agent, is what the tooltip says. */}
              <Tooltip
                text={
                  existingCases.isPending
                    ? t('common.loading')
                    : t('evals.runNowEffect', { count: cases.length, agent: suite.data.agentName })
                }
              >
                <Button
                  tone="primary"
                  busy={trigger.isPending}
                  disabled={cases.length === 0}
                  onClick={() => trigger.mutate({})}
                >
                  {t('evals.runNow')}
                </Button>
              </Tooltip>
              <Button
                aria-expanded={optionsOpen}
                aria-controls="eval-run-options"
                onClick={() => setOptionsOpen((open) => !open)}
              >
                {t('evals.options.toggle')}
              </Button>
            </>
          )
        }
      />

      {trigger.isError && (
        <div className="mb-4">
          <ErrorNote error={trigger.error} onRetry={() => trigger.mutate(trigger.variables ?? {})} />
        </div>
      )}

      {optionsOpen && meta.roles.canOperate && (
        <div id="eval-run-options">
          <Panel title={t('evals.options.title')} className="mb-4">
            {existingCases.isError ? (
              <div className="p-4">
                <ErrorNote error={existingCases.error} onRetry={() => void existingCases.refetch()} />
              </div>
            ) : (
              <EvalRunOptions
                agentName={suite.data.agentName}
                cases={existingCases.data}
                busy={trigger.isPending}
                onRun={(body) => trigger.mutate(body)}
              />
            )}
          </Panel>
        </div>
      )}

      <Panel title={t('evals.checks')} className="mb-4">
        <div className="p-4">
          <JsonView value={suite.data.checks} maxHeight="10rem" />
        </div>
      </Panel>

      <Panel title={t('evals.cases')} className="mb-4">
        <div className="flex flex-col gap-3 p-4">
          {existingCases.isPending && <Loading rows={4} />}
          {/* 🚨 A separate path from the loading one: on failure `isPending`
              goes false and the case list used to render as EMPTY, which reads
              as "this suite has no cases" — and saving from that state would
              have replaced the stored cases with nothing. */}
          {existingCases.isError && (
            <ErrorNote
              error={existingCases.error}
              onRetry={() => void existingCases.refetch()}
            />
          )}
          {cases.length === 0 && !existingCases.isPending && !existingCases.isError && (
            <Empty
              title={t('evals.noCasesYet')}
              action={
                meta.roles.canAdminister ? (
                  <Button
                    tone="primary"
                    onClick={() => setCases((current) => [...current, emptyCase()])}
                  >
                    {t('evals.cases.empty.action')}
                  </Button>
                ) : undefined
              }
            >
              {t('evals.noCasesBody')}
            </Empty>
          )}
          {cases.map((item, index) => (
            <CaseEditor
              key={index}
              evalCase={item}
              onChange={(value) => setCases((current) => current.map((item, i) => (i === index ? value : item)))}
              onRemove={() => setCases((current) => current.filter((_, i) => i !== index))}
            />
          ))}

          {meta.roles.canAdminister && (
            <div className="flex items-center gap-2 border-t border-line pt-3">
              <Button
                disabled={existingCases.isPending}
                onClick={() => setCases((current) => [...current, emptyCase()])}
              >
                {t('evals.addCase')}
              </Button>
              <Button
                tone="primary"
                busy={saveCases.isPending}
                disabled={existingCases.isPending || !cases.every(isSavable)}
                onClick={() => saveCases.mutate()}
              >
                {t('evals.saveCases')}
              </Button>
              {saveCases.isError && (
                <ErrorNote error={saveCases.error} onRetry={() => saveCases.mutate()} />
              )}
            </div>
          )}
        </div>
      </Panel>

      <Panel title={t('nav.runs')}>
        {runs.isPending && <Loading rows={5} />}
        {runs.isError && (
          <div className="p-4">
            <ErrorNote error={runs.error} onRetry={() => void runs.refetch()} />
          </div>
        )}

        {runs.isSuccess &&
          (runs.data.length === 0 ? (
            <Empty
              title={t('evals.noRuns.title')}
              action={
                meta.roles.canOperate && cases.length > 0 ? (
                  <Button tone="primary" busy={trigger.isPending} onClick={() => trigger.mutate({})}>
                    {t('evals.noRuns.action')}
                  </Button>
                ) : undefined
              }
            >
              {t('evals.noRuns.body')}
            </Empty>
          ) : (
            <>
            <CompareBar picked={picked} />
            <Table label={t('nav.runs')}>
              <thead>
                <tr>
                  <Th>{t('evals.compare.column')}</Th>
                  <Th>{t('runs.column.run')}</Th>
                  <Th>{t('common.status')}</Th>
                  <Th>{t('evals.passRate')}</Th>
                  <Th className="text-right">{t('agentDetail.version')}</Th>
                  <Th>{t('common.model')}</Th>
                  <Th>{t('common.started')}</Th>
                </tr>
              </thead>
              <tbody>
                {runs.data.map((run) => (
                  <tr key={run.id} className="focus-within:bg-raised hover:bg-raised">
                    <Td>
                      {/* The comparison reads case results, so only a completed run can be on either side. */}
                      <input
                        type="checkbox"
                        aria-label={t('evals.compare.select', { id: shortId(run.id, 13, 6) })}
                        className="accent-[var(--tracon-accent)]"
                        checked={compared.includes(run.id)}
                        disabled={!compared.includes(run.id) && (run.status !== 'Completed' || picked.length >= 2)}
                        onChange={(event) => {
                          const others = picked.map((item) => item.id).filter((id) => id !== run.id);

                          setCompared(event.target.checked ? [...others, run.id] : others);
                        }}
                      />
                    </Td>
                    <Td>
                      <Link to={`evals/runs/${encodeURIComponent(run.id)}`}>
                        <Mono title={run.id}>{shortId(run.id, 13, 6)}</Mono>
                      </Link>
                    </Td>
                    <Td>
                      <StatusBadge status={run.status} />
                    </Td>
                    <Td>
                      <PassRateBar passed={run.passed} failed={run.failed} total={run.total} />
                    </Td>
                    <Td className="text-right font-mono text-id text-muted">
                      {run.agentVersion ?? '—'}
                    </Td>
                    <Td className="text-muted">{run.modelId ?? '—'}</Td>
                    <Td className="text-muted" title={absoluteTime(run.startedAt)}>
                      {relativeTime(run.startedAt)}
                    </Td>
                  </tr>
                ))}
              </tbody>
            </Table>
            </>
          ))}
      </Panel>
    </>
  );
}
