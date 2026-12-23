import { useEffect, useRef, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { client, unwrap, unwrapAs, openStream, STREAM_IDLE_TIMEOUT_MS, TraconError } from '../lib/api';
import { formatDateTime, useT } from '../lib/i18n';
import { readSse, SseIdleTimeoutError } from '@tracon/client';
import { foldRunEvents } from '../lib/transcript';
import { Link, useNavigate } from '../lib/router';
import { absoluteTime, count, duration, money, prettyJson, relativeTime, shortId } from '../lib/format';
import {
  Badge,
  CodeBlock,
  Empty,
  ErrorNote,
  Loading,
  Mono,
  PageHeader,
  Panel,
  Stat,
  cx,
} from '../components/ui';
import { StatusDot, STATUS_TEXT, type StatusTone } from '../components/status-dot';
import { Menu, type MenuItem } from '../components/menu';
import { CancelRunButton } from '../components/cancel-run-button';
import { RunInjectionBox } from '../components/run-injection-box';
import { FeedbackControl } from '../components/feedback-control';
import { NonTokenUsagePanel, hasNonTokenUsage } from '../components/non-token-usage-panel';
import { PromoteToEvalCase } from '../components/promote-to-eval-case';
import { ReplayPanel } from '../components/replay-panel';
import { RunComparison } from '../components/run-comparison';
import { TranscriptView } from '../components/transcript';
import { UsageLine } from '../components/usage-line';
import { Waterfall, formatMs } from '../components/waterfall';
import { WorkflowResumePanel } from '../components/workflow-resume-panel';
import { StatusBadge } from './runs';
import type { RunEvent, RunEventType } from '../lib/run-event';
import type { NonTokenUsageRecord, RunRecord, RunTrace, ToolInvocationRecord } from '../lib/server-types';

/**
 * Formats an applied unit price, or an em dash when it was never priced —
 * never `0`, which would read as "free" (same rule as `money`).
 */
function unitPrice(
  t: ReturnType<typeof useT>,
  value: number | null | undefined,
  currency: string | null | undefined,
): string {
  return value == null ? '—' : t('runDetail.unitPrice.perMillionTokens', { price: money(value, currency) });
}

/**
 * Event name and status tone per event type.
 *
 * The console has ONE accent and a fixed status vocabulary (styles.css); an
 * event row is coloured by what KIND of thing happened, not by which subsystem
 * emitted it:
 *
 *   accent   the model is producing — a delta on the wire
 *   info     lifecycle — something started, attached, or was invoked
 *   success  cleared — something finished the way it was supposed to
 *   warn     holding — degraded, waiting, truncated, retried
 *   danger   denied — the run is ending Failed because of this
 *   neutral  structural — a marker that reports progress, not an outcome
 *
 * The label and the row's own shape carry the meaning too, so the timeline
 * still reads with no colour at all.
 */
const EVENT_STYLE: Record<RunEventType, { label: string; tone: StatusTone }> = {
  RunStarted: { label: 'run.started', tone: 'info' },
  MessageDelta: { label: 'message.delta', tone: 'accent' },
  MessageCompleted: { label: 'message.completed', tone: 'success' },
  ToolInvoking: { label: 'tool.invoking', tone: 'info' },
  ToolInvoked: { label: 'tool.invoked', tone: 'success' },
  ToolFailed: { label: 'tool.failed', tone: 'danger' },
  RunCompleted: { label: 'run.completed', tone: 'success' },
  RunFailed: { label: 'run.failed', tone: 'danger' },
  ChildRunStarted: { label: 'child.started', tone: 'info' },
  ChildRunCompleted: { label: 'child.completed', tone: 'success' },
  HistoryCompacted: { label: 'history.compacted', tone: 'neutral' },
  WorkflowStarted: { label: 'workflow.started', tone: 'info' },
  SuperStepStarted: { label: 'superstep.started', tone: 'neutral' },
  SuperStepCompleted: { label: 'superstep.completed', tone: 'neutral' },
  ExecutorInvoked: { label: 'executor.invoked', tone: 'info' },
  ExecutorCompleted: { label: 'executor.completed', tone: 'success' },
  ExecutorFailed: { label: 'executor.failed', tone: 'danger' },
  WorkflowOutput: { label: 'workflow.output', tone: 'success' },
  WorkflowRequest: { label: 'workflow.request', tone: 'warn' },
  RunAwaitingInput: { label: 'run.awaiting-input', tone: 'warn' },
  // A guard decision is a policy event: masking rewrote the prompt
  // and the run carried on (warn), a block ended it (danger).
  ContentMasked: { label: 'content.masked', tone: 'warn' },
  ContentBlocked: { label: 'content.blocked', tone: 'danger' },
  // A fallback is a mitigation the operator should notice.
  ModelFallbackUsed: { label: 'model.fallback-used', tone: 'warn' },
  // The model's reasoning, not its answer — but still the model
  // producing, so it shares the live accent with MessageDelta.
  ReasoningDelta: { label: 'reasoning.delta', tone: 'accent' },
  // A document joining the run is part of its setup, not an outcome.
  DocumentAttached: { label: 'document.attached', tone: 'info' },
  // A tool that keeps getting truncated is a sign its own output
  // bound is missing.
  ToolOutputTruncated: { label: 'tool.output-truncated', tone: 'warn' },
  // Written on a run that is ALREADY Failed, to explain why
  // orphaned-run reconciliation declined to continue it automatically — not
  // a new failure of its own.
  RunContinuationBlocked: { label: 'run.continuation-blocked', tone: 'warn' },
  // The run is ending Failed, same as ContentBlocked/RunFailed.
  StructuredResponseRejected: { label: 'structured-response.rejected', tone: 'danger' },
  // The run is not over yet, a repair turn is about to try again.
  StructuredResponseRepairAttempted: { label: 'structured-response.repair-attempted', tone: 'warn' },
  // The label here is only a fallback: EventRow shows the event's
  // OWN CustomType instead whenever one is present, which it always is by
  // the time it reaches the wire (RunEventWriter rejects a Custom event
  // without one).
  Custom: { label: 'custom', tone: 'neutral' },
  // A sub-agent call ran past its wait limit — the tree kept going,
  // but an operator should notice which layer cut it (payload's hardCutoff).
  ChildRunTimedOut: { label: 'child.timed-out', tone: 'warn' },
  // One harness loop iteration finished. It reports progress, not a
  // problem — the payload's continuedBy names the criterion that asked for
  // another turn.
  LoopIterationCompleted: { label: 'loop.iteration-completed', tone: 'neutral' },
  SessionWriteConflicted: { label: 'session.write-conflicted', tone: 'warn' },
  // This run continues a workflow by answering one of its requests;
  // the row links back to the run that waited (sourceRunId in the payload).
  WorkflowResponseApplied: { label: 'workflow.response-applied', tone: 'info' },
};

/**
 * The run a `WorkflowResponseApplied` event answers, read from its payload.
 * Null for any other event, and for a payload that does not carry the id.
 */
function answeredSourceRunId(event: RunEvent): string | null {
  if (event.type !== 'WorkflowResponseApplied' || event.payload == null) {
    return null;
  }

  try {
    const parsed = JSON.parse(event.payload) as { sourceRunId?: unknown };

    return typeof parsed.sourceRunId === 'string' ? parsed.sourceRunId : null;
  } catch {
    return null;
  }
}

/**
 * A single run: summary, folded transcript and the raw event timeline.
 *
 * The event stream is read with Server-Sent Events. Live tailing and historical
 * replay are the same endpoint and the same code path, because run events are
 * append-only — a finished run simply ends its stream.
 */
export function RunDetailScreen({ id, canOperate = false }: { id: string; canOperate?: boolean }): ReactNode {
  const t = useT();
  const navigate = useNavigate();
  const [events, setEvents] = useState<RunEvent[]>([]);
  const [streaming, setStreaming] = useState(true);
  const [error, setError] = useState<unknown>(null);
  const abort = useRef<AbortController | null>(null);

  const run = useQuery({
    queryKey: ['run', id],
    queryFn: () => unwrapAs<RunRecord>()(client.GET('/api/runs/{runId}', { params: { path: { runId: id } } })),
    // 'Queued' polls too: the worker has not picked the job up yet,
    // and the row transitions on its own once it does.
    refetchInterval: (query) =>
      query.state.data?.status === 'Running' || query.state.data?.status === 'Queued' ? 2_000 : false,
  });

  const finished =
    run.data != null && run.data.status !== 'Running' && run.data.status !== 'Queued';

  // Spans and tool rows are written when the run closes, so both are fetched
  // only after it has settled. A 404 on the trace is expected: successful runs
  // are sampled, so most of them carry no spans at all.
  // Child runs NEVER request a trace: every run in the tree shares the same
  // trace, and the buffer's owner is the root run, so the response would
  // always be 404.
  const trace = useQuery({
    queryKey: ['run-trace', id],
    queryFn: () =>
      unwrapAs<RunTrace>()(client.GET('/api/runs/{runId}/trace', { params: { path: { runId: id } } })),
    enabled: finished && run.data?.parentRunId == null,
  });

  const toolCalls = useQuery({
    queryKey: ['run-tools', id],
    queryFn: () =>
      unwrapAs<ToolInvocationRecord[]>()(
        client.GET('/api/runs/{runId}/tools', { params: { path: { runId: id } } }),
      ),
    enabled: finished,
  });

  // What the run's function nodes reported beyond tokens. Items are written the
  // moment a node reports them, but a node that is still running can report more,
  // so like the tool rows this is read once the run has settled.
  const nonTokenUsage = useQuery({
    queryKey: ['run-usage', id],
    queryFn: () =>
      unwrapAs<NonTokenUsageRecord[]>()(
        client.GET('/api/runs/{runId}/usage', { params: { path: { runId: id } } }),
      ),
    enabled: finished,
  });

  // The tree is fetched whenever this run is part of one — either it has
  // children of its own, or it is itself a child. A run with neither has no
  // tree to draw and the request is skipped.
  const partOfTree = run.data != null && (run.data.childRunCount > 0 || run.data.parentRunId != null);

  const activeAgent = run.data != null && run.data.kind === 'Agent' && (run.data.status === 'Running' || run.data.status === 'Queued');
  const agentDefinition = useQuery({
    queryKey: ['agent-injection-flag', run.data?.agentName],
    queryFn: () =>
      unwrap(
        client.GET('/api/agents/{name}', { params: { path: { name: run.data!.agentName } } }),
      ),
    enabled: activeAgent,
    retry: false,
  });
  const agentAllowsInjection = agentDefinition.data?.definition?.allowMessageInjection === true;

  const tree = useQuery({
    queryKey: ['run-tree', id],
    queryFn: () =>
      unwrapAs<RunRecord[]>()(client.GET('/api/runs/{runId}/tree', { params: { path: { runId: id } } })),
    enabled: partOfTree,
    refetchInterval: (query) =>
      (query.state.data ?? []).some((entry) => entry.status === 'Running') ? 2_000 : false,
  });

  useEffect(() => {
    const controller = new AbortController();

    abort.current = controller;
    setEvents([]);
    setStreaming(true);
    setError(null);

    void (async () => {
      try {
        const response = await openStream(`api/runs/${encodeURIComponent(id)}/events`, {
          signal: controller.signal,
        });

        for await (const frame of readSse(response, { idleTimeoutMs: STREAM_IDLE_TIMEOUT_MS })) {
          const event = JSON.parse(frame.data) as RunEvent;

          setEvents((current) => [...current, event]);
        }
      } catch (caught) {
        if (caught instanceof SseIdleTimeoutError) {
          // The console recognises this one, so it says it in the reader's
          // language — unlike a server message, which ErrorNote shows as-is.
          setError(new Error(t('common.streamLost')));
        } else if (!(caught instanceof DOMException && caught.name === 'AbortError')) {
          setError(caught);
        }
      } finally {
        setStreaming(false);
      }
    })();

    return () => controller.abort();
  }, [id]);

  if (run.isPending) {
    return <Loading rows={6} />;
  }

  if (run.isError) {
    return <ErrorNote error={run.error} onRetry={() => void run.refetch()} />;
  }

  const record = run.data;
  const transcript = foldRunEvents(events);

  // Where this run came from and what it belongs to. Each entry is a real
  // record; an absent relation is simply not offered rather than shown disabled.
  const related: (MenuItem | null)[] = [
    record.sessionId == null
      ? null
      : {
          id: 'session',
          label: `${t('runDetail.forSession')} ${shortId(record.sessionId, 12, 5)}`,
          onSelect: () => navigate(`sessions/${encodeURIComponent(record.sessionId ?? '')}`),
        },
    record.parentRunId == null
      ? null
      : {
          id: 'parent',
          label: `${t('runDetail.calledBy')} ${shortId(record.parentRunId, 12, 5)}`,
          onSelect: () => navigate(`runs/${encodeURIComponent(record.parentRunId ?? '')}`),
        },
    record.replayOfRunId == null
      ? null
      : {
          id: 'replay-source',
          label: `${t('replay.sourceLink')} ${shortId(record.replayOfRunId, 12, 5)}`,
          onSelect: () => navigate(`runs/${encodeURIComponent(record.replayOfRunId ?? '')}`),
        },
    record.continuedFromRunId == null
      ? null
      : {
          id: 'continued-from',
          label: `${t('runDetail.continuationOf')} ${shortId(record.continuedFromRunId, 12, 5)}`,
          onSelect: () => navigate(`runs/${encodeURIComponent(record.continuedFromRunId ?? '')}`),
        },
  ];
  const relatedItems = related.filter((item): item is MenuItem => item !== null);

  // The workflow screen opens on THIS run, so its pending request shows there
  // even though that screen did not start it. Without the run id the
  // screen showed only a run it had started itself, and the link sent the
  // operator to a page with nothing to answer.
  const workflowScreen =
    `workflows/${encodeURIComponent(record.workflowName ?? record.agentName)}` +
    `?runId=${encodeURIComponent(record.id)}`;

  return (
    <>
      <PageHeader
        title={t('runs.column.run')}
        description={
          // The identity line. A run is identified by its id, which is a thing
          // an operator copies into a query or a ticket — so it is monospace and
          // copyable — and by the agent or workflow that owns it. Everything
          // else it is RELATED to moved into the menu below: seven inline links
          // in one sentence read as a paragraph, not as an instrument.
          <span className="flex flex-wrap items-center gap-x-2 gap-y-1">
            <Mono copy={record.id}>{record.id}</Mono>
            <span className="text-subtle">·</span>
            {record.kind === 'Workflow' ? (
              <>
                {t('runDetail.forWorkflow')}{' '}
                <Link to={workflowScreen} className="text-accent underline">
                  {record.workflowName ?? record.agentName}
                </Link>
              </>
            ) : record.kind === 'Step' ? (
              <>
                {t('runDetail.forStep')} <span>{record.agentName}</span>
              </>
            ) : (
              <>
                {t('runDetail.forAgent')}{' '}
                <Link to={`agents/${encodeURIComponent(record.agentName)}`} className="text-accent underline">
                  {record.agentName}
                </Link>
              </>
            )}
            {record.userId != null && (
              <>
                <span className="text-subtle">·</span>
                {t('runDetail.forUser')} <Mono>{record.userId}</Mono>
              </>
            )}
            {record.culture != null && (
              <>
                <span className="text-subtle">·</span>
                <span data-testid="run-culture">
                  {t('runDetail.culture')} <Mono>{record.culture}</Mono>
                </span>
              </>
            )}
            {record.labels != null &&
              Object.entries(record.labels).map(([key, value]) => (
                <Badge key={key} tone="neutral">
                  {key}: {value}
                </Badge>
              ))}
          </span>
        }
        actions={
          <div className="flex items-center gap-2">
            {relatedItems.length > 0 && (
              <Menu label={t('runDetail.related')} items={relatedItems} testId="run-related" />
            )}
            {(record.status === 'Running' || record.status === 'Queued') && (
              <CancelRunButton runId={record.id} />
            )}
            <StatusBadge status={record.status} />
          </div>
        }
      />

      {/* Seven figures: two columns on a phone, four on a tablet, one row on a
          desktop. A six-column grid left `Events` alone on a second row. */}
      <div className="mb-3 grid grid-cols-2 gap-2 sm:grid-cols-4 xl:grid-cols-7">
        <Stat label={t('common.duration')} value={duration(record.startedAt, record.completedAt)} />
        <Stat label={t('common.model')} value={record.modelId ?? '—'} />
        <Stat label={t('common.provider')} value={record.modelProvider ?? '—'} />
        <Stat label={t('runDetail.inputTokens')} value={count(record.usage?.inputTokens)} />
        <Stat label={t('runDetail.outputTokens')} value={count(record.usage?.outputTokens)} />
        <Stat
          label={t('runs.column.treeTokens')}
          value={count(record.treeUsage?.totalTokens)}
          hint={t('runs.treeTokensTitle')}
        />
        <Stat label={t('runs.column.events')} value={count(record.eventCount)} />
      </div>

      {record.cost != null && (
        <div className="mb-3 grid grid-cols-2 gap-2 sm:grid-cols-3">
          <Stat
            label={t('runDetail.unitPrice.input')}
            value={unitPrice(t, record.cost.inputPricePerMillionTokens, record.cost.currency)}
            hint={t('runDetail.unitPrice.hint')}
          />
          <Stat
            label={t('runDetail.unitPrice.output')}
            value={unitPrice(t, record.cost.outputPricePerMillionTokens, record.cost.currency)}
            hint={t('runDetail.unitPrice.hint')}
          />
          <Stat
            label={t('runDetail.unitPrice.cached')}
            value={unitPrice(t, record.cost.cachedInputPricePerMillionTokens, record.cost.currency)}
            hint={t('runDetail.unitPrice.hint')}
          />
          {/* The write prices appear only when the run priced a cache write: most runs never
              write, and two permanent "—" cells would be noise on every one of them. */}
          {record.cost.cacheWritePricePerMillionTokens != null && (
            <Stat
              label={t('runDetail.unitPrice.cacheWrite')}
              value={unitPrice(t, record.cost.cacheWritePricePerMillionTokens, record.cost.currency)}
              hint={t('runDetail.unitPrice.hint')}
            />
          )}
          {record.cost.cacheWriteLongPricePerMillionTokens != null && (
            <Stat
              label={t('runDetail.unitPrice.cacheWriteLong')}
              value={unitPrice(t, record.cost.cacheWriteLongPricePerMillionTokens, record.cost.currency)}
              hint={t('runDetail.unitPrice.hint')}
            />
          )}
        </div>
      )}

      {record.status === 'AwaitingInput' && (
        <div className="mb-4">
          <Panel title={t('runDetail.awaiting.title')}>
            <div className="p-4 text-base">
              {t('runDetail.awaiting.before')}{' '}
              <Link to={workflowScreen} className="text-accent underline">
                {t('runDetail.awaiting.link')}
              </Link>
              . {t('runDetail.awaiting.after')}
            </div>
          </Panel>
        </div>
      )}

      {record.error != null && (
        <div className="mb-4">
          <Panel title={t('runDetail.failure')}>
            <div className="p-4">
              <Badge tone="danger">{record.error.type}</Badge>
              <p className="mt-2 text-base text-danger">{record.error.message}</p>
            </div>
          </Panel>
        </div>
      )}

      {/* This screen's own action failures — a cancel, a branch. No retry: the
          action is the button that produced it, and re-running a cancel from an
          error note would hide which run it applies to. */}
      {error !== null && (
        <div className="mb-4">
          <ErrorNote error={error} />
        </div>
      )}

      {record.kind === 'Agent' && (
        <RunInjectionBox
          runId={record.id}
          active={record.status === 'Running' || record.status === 'Queued'}
          canInject={
            (record.status === 'Running' || record.status === 'Queued')
            && agentAllowsInjection === true
          }
        />
      )}

      {finished && (
        <div className="mb-4">
          <FeedbackControl runId={record.id} />
        </div>
      )}

      {/* A step run has no recorded input to turn into a case. */}
      {record.kind !== 'Step' && (record.status === 'Completed' || record.status === 'Failed') && (
        <div className="mb-4">
          <PromoteToEvalCase runId={record.id} />
        </div>
      )}

      {/*
        A replay is offered only for a settled agent run: a workflow keeps its
        own resume path (checkpoints), and a run still in flight has no result
        worth reproducing yet.
      */}
      {finished && record.kind === 'Agent' && (
        <div className="mb-4">
          <ReplayPanel runId={record.id} agentName={record.agentName} />
        </div>
      )}

      <WorkflowResumePanel key={record.id} run={record} canOperate={canOperate} />

      {record.replayOfRunId != null && (
        <div className="mb-4">
          <RunComparison left={record.replayOfRunId} right={record.id} />
        </div>
      )}

      <div className="grid gap-4 lg:grid-cols-2">
        <Panel
          title={
            <span className="flex items-center gap-1.5">
              {t('runDetail.transcript')}
              {streaming && <StatusDot tone="accent" live label={t('runDetail.waiting')} />}
            </span>
          }
        >
          <div className="p-4" aria-live="polite" aria-busy={streaming}>
            {transcript.items.length === 0 ? (
              <p className="text-base text-subtle">
                {streaming ? t('runDetail.waiting') : t('runDetail.noContent')}
              </p>
            ) : (
              <TranscriptView items={transcript.items} streaming={streaming} />
            )}
          </div>
        </Panel>

        <Panel title={t('runDetail.timeline', { count: events.length })}>
          {events.length === 0 ? (
            /* None of this screen's empty states carries an action, and the
               reason is what a run IS: a record. Events, spans, tool calls and
               the child tree are written while it executes; nothing pressed here
               afterwards can add one. */
            <Empty title={streaming ? t('runDetail.waiting') : t('runDetail.noEvents')} />
          ) : (
            <ol className="max-h-[40rem] overflow-y-auto p-4">
              {events.map((event) => (
                <EventRow key={event.sequence} event={event} />
              ))}
            </ol>
          )}
        </Panel>
      </div>

      {partOfTree && (
        <div className="mt-4">
          <Panel title={t('runDetail.callTree')}>
            {tree.isPending ? (
              <Loading rows={3} />
            ) : tree.isError ? (
              <div className="p-4"><ErrorNote error={tree.error} onRetry={() => void tree.refetch()} /></div>
            ) : (
              <RunTree runs={tree.data ?? []} current={record.id} />
            )}
          </Panel>
        </div>
      )}

      {finished && (
        <div className="mt-4 grid gap-4 lg:grid-cols-2">
          <Panel title={t('runDetail.trace')}>
            {record.parentRunId != null ? (
              // `trace` is `enabled: finished && parentRunId == null` (a
              // sub-run shares its root's trace, so its own request would
              // always 404) — checked first because a disabled query's
              // `isPending` never leaves `true` (React Query v5), which would
              // otherwise show a permanent spinner instead of this link.
              /* Recorded structure: spans live on the root run, and the link
                 below goes there rather than offering to create anything. */
              <Empty title={t('runDetail.spansOnRoot.title')}>
                {t('runDetail.spansOnRoot.before')}{' '}
                <Link
                  to={`runs/${encodeURIComponent(record.rootRunId ?? record.parentRunId)}`}
                >
                  {t('runDetail.spansOnRoot.link')}
                </Link>{' '}
                {t('runDetail.spansOnRoot.after')}
              </Empty>
            ) : trace.isPending ? (
              <Loading rows={5} />
            ) : trace.isSuccess ? (
              <Waterfall trace={trace.data} />
            ) : !(trace.error instanceof TraconError && trace.error.status === 404) ? (
              <div className="p-4">
                <ErrorNote error={trace.error} onRetry={() => void trace.refetch()} />
              </div>
            ) : (
              /* Sampling decided this, not the operator; the body names the
                 setting that changes it. */
              <Empty title={t('runDetail.noSpans.title')}>
                {t('runDetail.noSpans.body')}{' '}
                <Mono>Tracon:Observability:SuccessSampleRatio</Mono>.
              </Empty>
            )}
          </Panel>

          <Panel title={t('runDetail.toolCalls', { count: toolCalls.data?.length ?? 0 })}>
            {toolCalls.isPending ? (
              <Loading rows={3} />
            ) : toolCalls.isError ? (
              <div className="p-4">
                <ErrorNote error={toolCalls.error} onRetry={() => void toolCalls.refetch()} />
              </div>
            ) : toolCalls.data.length === 0 ? (
              /* Recorded: the agent either called a tool or it did not. */
              <Empty title={t('runDetail.noToolCalls.title')}>{t('runDetail.noToolCalls.body')}</Empty>
            ) : (
              <ul className="divide-y divide-line">
                {toolCalls.data.map((call) => (
                  <ToolCallRow key={call.id} call={call} />
                ))}
              </ul>
            )}
          </Panel>
        </div>
      )}

      {/* Not drawn for a run that reported nothing: an empty panel on every run would
          say the console expected something. */}
      {finished && nonTokenUsage.isSuccess && hasNonTokenUsage(nonTokenUsage.data, record) && (
        <div className="mt-4">
          <NonTokenUsagePanel items={nonTokenUsage.data} record={record} />
        </div>
      )}

      <p className="mt-3 text-xs text-subtle">
        {t('common.started')}{' '}
        <span title={absoluteTime(record.startedAt)}>{relativeTime(record.startedAt)}</span>
        {record.isStreaming ? ` · ${t('runDetail.streamed')}` : ` · ${t('runDetail.nonStreaming')}`}
      </p>
    </>
  );
}

/**
 * One recorded tool call.
 *
 * Duration is measured for every call that went through the tool chain, whether
 * the run streams or not. A call outside the chain (a hosted tool, for example)
 * has one only in a streaming run: in a non-streaming run every message arrives
 * at once, so the real time between the call and its result cannot be read.
 * Writing a near-zero number would be worse than writing none.
 */
function ToolCallRow({ call }: { call: ToolInvocationRecord }): ReactNode {
  const t = useT();

  return (
    <li className="px-4 py-2.5">
      <div className="flex flex-wrap items-center gap-2">
        <Mono className="text-sm font-semibold">{call.toolName}</Mono>
        {call.source != null && (
          <Badge tone="warn" description={t('runDetail.mcpSource', { server: call.source })}>
            mcp: {call.source}
          </Badge>
        )}
        {call.succeeded ? (
          <Badge tone="accent">{t('runDetail.ok')}</Badge>
        ) : (
          <Badge tone="danger">{t('runs.status.failed')}</Badge>
        )}
        {/*
          Without this badge the row reads as a plain failure while showing the
          call's REAL duration -- 34s on a tool bounded at 30s -- which is the
          one combination an operator cannot explain. The model was told it
          timed out; the call finished anyway and its cost is on this record.
        */}
        {call.lateCompletedAt != null && (
          <Badge
            tone="warn"
            description={t('runDetail.finishedLateHint', {
              at: absoluteTime(call.lateCompletedAt),
            })}
          >
            {t('runDetail.finishedLate')}
          </Badge>
        )}
        <span className="ml-auto text-xs text-subtle">
          {call.duration != null ? formatMs(parseDuration(call.duration)) : t('runDetail.notMeasured')}
        </span>
      </div>

      {/* The measurement the tool itself reported — characters spoken, seconds
          transcribed, images made — and what it cost. The same line a function
          node's item gets in the usage panel. */}
      {call.usage != null && <UsageLine usage={call.usage} />}

      {call.arguments != null && call.arguments.length > 0 && (
        <div className="mt-1.5">
          <CodeBlock code={call.arguments} maxHeight="max-h-28" />
        </div>
      )}

      {call.error != null && <p className="mt-1.5 text-sm text-danger">{call.error}</p>}
    </li>
  );
}

/** Parses a .NET TimeSpan ("hh:mm:ss.fffffff") into milliseconds. */
export function parseDuration(value: string): number {
  const match = /^(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)$/.exec(value);

  if (match === null) {
    return 0;
  }

  const days = Number(match[1] ?? '0');
  const hours = Number(match[2]);
  const minutes = Number(match[3]);
  const seconds = Number(match[4]);

  return ((days * 24 + hours) * 60 + minutes) * 60_000 + seconds * 1_000;
}

function EventRow({ event }: { event: RunEvent }): ReactNode {
  const t = useT();
  const style: { label: string; tone: StatusTone } =
    EVENT_STYLE[event.type] ?? { label: event.type, tone: 'neutral' };
  const sourceRunId = answeredSourceRunId(event);
  // A Custom event's own name IS its CustomType, not the generic
  // fallback label -- a consumer's contoso.preview-ready must read as
  // that, not as an unstyled "Custom" row.
  const label = event.type === 'Custom' && event.customType != null ? event.customType : style.label;
  const body = event.payload ?? event.text ?? null;

  return (
    <li className="relative flex gap-3 pb-3 pl-1 last:pb-0">
      <div className="flex flex-col items-center">
        <StatusDot tone={style.tone} className="mt-1" />
        <span aria-hidden="true" className="mt-1 w-px flex-1 bg-line" />
      </div>

      <div className="min-w-0 flex-1">
        <div className="flex items-baseline gap-2">
          <Mono className="text-subtle">{event.sequence}</Mono>
          <span className={cx('font-mono text-id font-medium', STATUS_TEXT[style.tone])}>{label}</span>
          {event.toolName != null && <Badge>{event.toolName}</Badge>}
          <span className="ml-auto text-xs text-subtle" title={absoluteTime(event.timestamp)}>
            {formatDateTime(new Date(event.timestamp), { timeStyle: 'medium' })}
          </span>
        </div>

        {sourceRunId !== null && (
          <div className="mt-1 text-sm">
            <Link to={`runs/${encodeURIComponent(sourceRunId)}`} className="text-accent underline">
              {t('runDetail.answersRequestOf', { id: shortId(sourceRunId, 12, 5) })}
            </Link>
          </div>
        )}

        {body !== null && body.length > 0 && (
          <div className={cx('mt-1', event.type === 'MessageDelta' && 'text-sm')}>
            {event.type === 'MessageDelta' ? (
              <span className="font-mono break-all text-muted">{body}</span>
            ) : (
              <CodeBlock code={prettyJson(body)} maxHeight="max-h-40" />
            )}
          </div>
        )}
      </div>
    </li>
  );
}

/**
 * The whole call tree this run belongs to, nested by parent.
 *
 * Rows are laid out from `parentRunId`, not from `depth`: depth alone cannot say
 * *which* parent a run hangs off when a branch fans out. Orphans — a child whose
 * parent row is missing, which the schema deliberately allows since there is no
 * foreign key — are rendered at the top level rather than dropped.
 */
function RunTree({ runs, current }: { runs: RunRecord[]; current: string }): ReactNode {
  const t = useT();

  if (runs.length === 0) {
    // Recorded structure, so no action — see the timeline above.
    return <Empty title={t('runDetail.noTree')} />;
  }

  const present = new Set(runs.map((run) => run.id));
  const children = new Map<string, RunRecord[]>();
  const roots: RunRecord[] = [];

  for (const run of runs) {
    const parent = run.parentRunId;

    if (parent == null || !present.has(parent)) {
      roots.push(run);
      continue;
    }

    const bucket = children.get(parent);

    if (bucket === undefined) {
      children.set(parent, [run]);
    } else {
      bucket.push(run);
    }
  }

  const rows: ReactNode[] = [];

  const push = (run: RunRecord, indent: number): void => {
    rows.push(<RunTreeRow key={run.id} run={run} indent={indent} isCurrent={run.id === current} />);

    for (const child of children.get(run.id) ?? []) {
      push(child, indent + 1);
    }
  };

  for (const root of roots) {
    push(root, 0);
  }

  return <ul className="divide-y divide-line">{rows}</ul>;
}

function RunTreeRow({
  run,
  indent,
  isCurrent,
}: {
  run: RunRecord;
  indent: number;
  isCurrent: boolean;
}): ReactNode {
  const t = useT();

  return (
    <li className={cx('flex flex-wrap items-center gap-2 px-4 py-2', isCurrent && 'bg-raised')}>
      <span style={{ paddingLeft: `${indent * 1.25}rem` }} className="flex items-center gap-2">
        {indent > 0 && <span aria-hidden="true" className="text-subtle">└</span>}
        {isCurrent ? (
          <Mono className="text-sm font-semibold">{shortId(run.id, 12, 5)}</Mono>
        ) : (
          <Link to={`runs/${encodeURIComponent(run.id)}`}>
            <Mono className="text-sm" title={run.id}>{shortId(run.id, 12, 5)}</Mono>
          </Link>
        )}
      </span>

      {run.kind === 'Step' ? (
        <span className="text-sm text-muted">{run.agentName}</span>
      ) : (
        <Link to={`agents/${encodeURIComponent(run.agentName)}`} className="text-sm text-muted hover:text-fg">
          {run.agentName}
        </Link>
      )}

      <StatusBadge status={run.status} />
      {isCurrent && <Badge tone="accent">{t('runDetail.thisRun')}</Badge>}

      <span className="ml-auto flex items-center gap-3 text-xs text-subtle">
        <span>
          {count(run.usage?.totalTokens)} {t('common.tokens').toLocaleLowerCase()}
        </span>
        <span>{duration(run.startedAt, run.completedAt)}</span>
      </span>
    </li>
  );
}
