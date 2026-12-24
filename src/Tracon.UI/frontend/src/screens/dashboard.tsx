import { type ReactNode, useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { TraconError, client, unwrapAs } from '../lib/api';
import { count, money, percent, relativeTime } from '../lib/format';
import { usePlural, useT } from '../lib/i18n';
import {
  ModelBreakdownChart,
  ScoreTrendChart,
  StatusDistributionChart,
  TimeSeriesChart,
  TokenBreakdownChart,
} from '../components/charts';
import { Badge, Button, ErrorNote, Loading, PageHeader, Panel, cx } from '../components/ui';
import { MixedCurrencies } from '../components/mixed-currencies';
import { StatusDot } from '../components/status-dot';
import { Link } from '../lib/router';
import { runsPath } from '../lib/run-filters';
import type { PendingApproval, TraconMetaResponse as Meta, TimeSeriesBucket } from '@tracon/client';
import type {
  ModelProviderHealth,
  OnlineEvaluationSummary,
  RunCostRecalculationResult,
  RunErrorStatistics,
  RunScoreSummary,
  RunStatistics,
  TimeSeriesPoint,
  WorkflowPendingRequest,
} from '../lib/server-types';

type Range = '1h' | '24h' | '7d' | '30d';

/**
 * 30d at an hourly bucket would ask for 720 buckets — over the server's
 * 500-bucket cap (`RunTimeSeriesBucketing.MaxBuckets`) — so that range alone
 * switches to daily buckets.
 */
const RANGE_CONFIG: Record<Range, { hours: number; bucket: TimeSeriesBucket; label: string }> = {
  '1h': { hours: 1, bucket: 'Hour', label: '1h' },
  '24h': { hours: 24, bucket: 'Hour', label: '24h' },
  '7d': { hours: 24 * 7, bucket: 'Hour', label: '7d' },
  '30d': { hours: 24 * 30, bucket: 'Day', label: '30d' },
};

export function DashboardScreen({ meta }: { meta: Meta }): ReactNode {
  const t = useT();
  const [range, setRange] = useState<Range>('24h');
  const config = RANGE_CONFIG[range];

  // The panels below the chart count the selected range. The start travels with the answer, so an error row links
  // to the same window its number was counted over.
  const stats = useQuery({
    queryKey: ['stats', 'window', range],
    queryFn: async () => {
      const startedAfter = windowStart(config.hours);
      const statistics = await unwrapAs<RunStatistics>()(
        client.GET('/api/stats', { params: { query: { maxAgents: 10, startedAfter } } }),
      );

      return { startedAfter, statistics };
    },
  });

  // The alert strip reads every run: an approval that has waited longer than the range must not disappear from it.
  const alertStats = useQuery({
    queryKey: ['stats', 10],
    queryFn: () =>
      unwrapAs<RunStatistics>()(client.GET('/api/stats', { params: { query: { maxAgents: 10 } } })),
  });

  const timeseries = useQuery({
    queryKey: ['timeseries', range],
    queryFn: () => {
      const to = new Date();
      const from = new Date(to.getTime() - config.hours * 3_600_000);

      return unwrapAs<TimeSeriesPoint[]>()(
        client.GET('/api/stats/timeseries', {
          params: { query: { from: from.toISOString(), to: to.toISOString(), bucket: config.bucket } },
        }),
      );
    },
  });

  const topStrip = useQuery({
    queryKey: ['dashboard-top-strip'],
    queryFn: () => {
      const to = new Date();
      const from = startOfDay(new Date(to.getTime() - 24 * 3_600_000));

      return unwrapAs<TimeSeriesPoint[]>()(
        client.GET('/api/stats/timeseries', {
          params: { query: { from: from.toISOString(), to: to.toISOString(), bucket: 'Day' } },
        }),
      );
    },
  });

  const health = useQuery({
    queryKey: ['models-health-summary'],
    queryFn: () =>
      unwrapAs<ModelProviderHealth[]>()(
        client.GET('/api/models/health', { params: { query: { refresh: false } } }),
      ),
  });

  // The requests that still wait, not the runs: a run that asked for an approval keeps its status after the answer, so
  // a count of the runs would never go back to zero. The server lists them to an operator only. The key is the
  // approvals screen's, so a decision taken there is counted here.
  const countsApprovals = meta.roles.canOperate;
  const approvals = useQuery({
    queryKey: ['approvals-pending'],
    queryFn: () => unwrapAs<PendingApproval[]>()(client.GET('/api/approvals/pending')),
    enabled: countsApprovals,
  });
  // Counted the same way: an answered workflow run stays `AwaitingInput` too, and its answer continues on a new run.
  const requests = useQuery({
    queryKey: ['workflow-inbox', 'dashboard'],
    queryFn: readWaitingRequests,
  });
  const alertSources = [alertStats, health, requests, ...(countsApprovals ? [approvals] : [])];

  return (
    <>
      <PageHeader
        title={t('nav.dashboard')}
        description={t('dashboard.description')}
      />

      <TopStrip points={topStrip.data} isLoading={topStrip.isPending} />

      <div className="mt-4 grid gap-4 lg:grid-cols-2">
        <Panel
          className="lg:col-span-2"
          title={t('dashboard.runsOverTime')}
          actions={
            <div
              role="group"
              aria-label={t('dashboard.range')}
              className="flex gap-0.5 rounded-control border border-line p-0.5"
            >
              {(Object.keys(RANGE_CONFIG) as Range[]).map((key) => (
                <button
                  key={key}
                  type="button"
                  aria-pressed={key === range}
                  onClick={() => setRange(key)}
                  className={cx(
                    'rounded-control px-2.5 py-0.5 font-mono text-sm font-medium transition-colors',
                    key === range ? 'bg-accent text-accent-fg' : 'text-muted hover:bg-raised hover:text-fg',
                  )}
                >
                  {RANGE_CONFIG[key].label}
                </button>
              ))}
            </div>
          }
        >
          {timeseries.isPending && <Loading rows={6} />}
          {timeseries.isError && (
            <div className="p-4">
              <ErrorNote error={timeseries.error} onRetry={() => void timeseries.refetch()} />
            </div>
          )}
          {timeseries.isSuccess && (
            <>
              <TimeSeriesChart points={timeseries.data} />
              <div className="border-t border-line px-4 py-2">
                <StatusDistributionChart points={timeseries.data} height={48} />
              </div>
            </>
          )}
        </Panel>

        <Panel title={t('dashboard.modelBreakdown')}>
          {stats.isPending && <Loading rows={4} />}
          {stats.isError && (
            <div className="p-4">
              <ErrorNote error={stats.error} onRetry={() => void stats.refetch()} />
            </div>
          )}
          {stats.isSuccess && stats.data.statistics.currencyCount > 1 && (
            <div className="px-4 pt-3">
              <MixedCurrencies count={stats.data.statistics.currencyCount} />
            </div>
          )}
          {stats.isSuccess && (
            <ModelBreakdownChart models={stats.data.statistics.byModel} currency={stats.data.statistics.currency} />
          )}
        </Panel>

        <Panel title={t('dashboard.tokens.title')}>
          {stats.isPending && <Loading rows={4} />}
          {stats.isError && (
            <div className="p-4">
              <ErrorNote error={stats.error} onRetry={() => void stats.refetch()} />
            </div>
          )}
          {stats.isSuccess && <TokenBreakdownChart stats={stats.data.statistics} />}
        </Panel>

        <Panel className="lg:col-span-2" title={t('dashboard.topAgents')}>
          {stats.isPending && <Loading rows={5} />}
          {stats.isError && (
            <div className="p-4">
              <ErrorNote error={stats.error} onRetry={() => void stats.refetch()} />
            </div>
          )}
          {stats.isSuccess && (
            <dl className="divide-y divide-line">
              {stats.data.statistics.byAgent.length === 0 && (
                <p className="px-4 py-4 text-sm text-subtle">{t('dashboard.noRunsInWindow')}</p>
              )}
              {stats.data.statistics.byAgent.map((agent) => (
                <div key={agent.agentName} className="flex items-center gap-4 px-4 py-2">
                  <dt className="min-w-0 flex-1 truncate text-base">{agent.agentName}</dt>
                  <dd className="shrink-0 text-sm text-subtle">
                    {t('dashboard.agentSummary', {
                      runs: count(agent.totalRuns),
                      tokens: count(agent.totalTokens),
                    })}
                    {agent.failedRuns > 0 && (
                      <span className="ml-2 text-danger">
                        {t('dashboard.agentFailed', { failed: count(agent.failedRuns) })}
                      </span>
                    )}
                  </dd>
                </div>
              ))}
            </dl>
          )}
        </Panel>

        <Panel className="lg:col-span-2" title={t('dashboard.errorBreakdown')}>
          {stats.isPending && <Loading rows={3} />}
          {stats.isError && (
            <div className="p-4">
              <ErrorNote error={stats.error} onRetry={() => void stats.refetch()} />
            </div>
          )}
          {stats.isSuccess && (
            <ErrorBreakdown classes={stats.data.statistics.byErrorClass} startedAfter={stats.data.startedAfter} />
          )}
        </Panel>

        <Panel className="lg:col-span-2" title={t('dashboard.alerts')}>
          {alertSources.some((source) => source.isPending) ? (
            <Loading rows={1} />
          ) : (
            <>
              {alertSources.map(
                (source, index) =>
                  source.isError && (
                    <div key={index} className="p-4">
                      <ErrorNote error={source.error} onRetry={() => void source.refetch()} />
                    </div>
                  ),
              )}
              <AlertsRow
                runsWithUnknownPricing={alertStats.data?.runsWithUnknownPricing}
                awaitingRequests={requests.data?.length}
                awaitingApprovals={approvals.data?.length}
                unhealthyProviders={health.data?.filter((p) => p.status === 'Unhealthy').length}
                canAdminister={meta.roles.canAdminister}
                countsApprovals={countsApprovals}
                canSayAllClear={alertSources.every((source) => source.isSuccess)}
              />
              {meta.roles.canAdminister && (
                <CostRecalculation hasUnpriced={(alertStats.data?.runsWithUnknownPricing ?? 0) > 0} />
              )}
            </>
          )}
        </Panel>

        <Panel className="lg:col-span-2" title={t('feedback.title')}>
          {stats.isError ? (
            <div className="p-4">
              <ErrorNote error={stats.error} onRetry={() => void stats.refetch()} />
            </div>
          ) : (
            <FeedbackSummary stats={stats.data?.statistics} isLoading={stats.isPending} />
          )}
        </Panel>

        <Panel className="lg:col-span-2" title={t('onlineEval.title')}>
          <OnlineEvaluationSummaryPanel />
          <PersistentScoreTrendPanel />
        </Panel>
      </div>
    </>
  );
}

/**
 * Rolling-window average judge score and sample count. The window
 * is in-memory on the server (`OnlineEvalSummaryService`) and resets on
 * restart — this panel is a live indicator, not a historical record.
 */
function OnlineEvaluationSummaryPanel(): ReactNode {
  const t = useT();
  const summary = useQuery({
    queryKey: ['online-evaluation-summary'],
    queryFn: () => unwrapAs<OnlineEvaluationSummary>()(client.GET('/api/evaluation/online')),
    refetchInterval: 30_000,
  });

  if (summary.isPending) {
    return <Loading rows={3} />;
  }

  if (summary.isError) {
    return <ErrorNote error={summary.error} onRetry={() => void summary.refetch()} />;
  }

  const data = summary.data;

  if (data.sampleCount === 0) {
    return <p className="px-4 py-4 text-sm text-subtle">{t('onlineEval.noneYet')}</p>;
  }

  return (
    <div className="flex items-center gap-6 px-4 py-3">
      <div>
        <div className="text-xs text-subtle">{t('onlineEval.sampleCount')}</div>
        <div className="text-metric font-semibold">{count(data.sampleCount)}</div>
      </div>
      {data.averageScore != null && (
        <div>
          <div className="text-xs text-subtle">{t('onlineEval.averageScore')}</div>
          <div className="flex items-center gap-2 text-metric font-semibold">
            {Math.round(data.averageScore)}
            {data.belowThreshold && <Badge tone="warn">{t('onlineEval.belowThreshold')}</Badge>}
          </div>
        </div>
      )}
      {data.judgeCost != null && (
        <div>
          <div className="text-xs text-subtle">{t('onlineEval.judgeCost')}</div>
          <div className="text-metric font-semibold">{money(data.judgeCost, data.judgeCostCurrency)}</div>
        </div>
      )}
      {data.judgeCostCurrencyCount > 1 && (
        <div>
          <div className="text-xs text-subtle">{t('onlineEval.judgeCost')}</div>
          <MixedCurrencies count={data.judgeCostCurrencyCount} />
        </div>
      )}
    </div>
  );
}

/**
 * The persistent counterpart to the live panel above: reads
 * `GET /api/evaluation/scores/summary`, which survives a server restart
 * (unlike `OnlineEvaluationSummaryPanel`'s in-memory window).
 */
function PersistentScoreTrendPanel(): ReactNode {
  const t = useT();
  const summary = useQuery({
    queryKey: ['score-summary-trend'],
    queryFn: () =>
      unwrapAs<RunScoreSummary>()(
        client.GET('/api/evaluation/scores/summary', { params: { query: { bucket: 'Day' } } }),
      ),
  });

  if (summary.isPending) {
    return <Loading rows={3} />;
  }

  if (summary.isError) {
    return <ErrorNote error={summary.error} onRetry={() => void summary.refetch()} />;
  }

  if (summary.data.series.length === 0) {
    return null;
  }

  return (
    <div className="border-t border-line px-4 py-3">
      <div className="mb-1 text-xs text-subtle">{t('onlineEval.trendTitle')}</div>
      <ScoreTrendChart series={summary.data.series} />
    </div>
  );
}

/**
 * Scored-run count and positive rate, straight off `/api/stats` (decision
 * Unlike `/api/stats/timeseries`, this endpoint does not exclude
 * anything the eval-run rule already excludes).
 */
function FeedbackSummary({
  stats,
  isLoading,
}: {
  stats: RunStatistics | undefined;
  isLoading: boolean;
}): ReactNode {
  const t = useT();

  if (isLoading) {
    return <Loading rows={3} />;
  }

  if (stats === undefined || stats.scoredRuns === 0) {
    return <p className="px-4 py-4 text-sm text-subtle">{t('feedback.noneYet')}</p>;
  }

  return (
    <div className="flex items-center gap-6 px-4 py-3">
      <div>
        <div className="text-xs text-subtle">{t('dashboard.scoredRuns')}</div>
        <div className="text-metric font-semibold">{count(stats.scoredRuns)}</div>
      </div>
      {stats.positiveRate != null && (
        <div>
          <div className="text-xs text-subtle">{t('dashboard.positiveRate')}</div>
          <div className="text-metric font-semibold">{percent(stats.positiveRate)}</div>
        </div>
      )}
    </div>
  );
}

/**
 * Failed-run breakdown by class. `Unknown` covers rows written
 * before error classification existed — a high share there means the
 * taxonomy is missing a rule, not that runs are actually unclassifiable.
 *
 * A class links to the run list filtered the way the count was taken (failed runs, child runs included, the same
 * start); the sample message links to its run. The count does not include eval runs and the list does, so the list
 * can be longer when eval runs failed in the window.
 */
function ErrorBreakdown({
  classes,
  startedAfter,
}: {
  classes: RunErrorStatistics[];
  /** The start of the window the classes were counted over. */
  startedAfter: string;
}): ReactNode {
  const t = useT();

  if (classes.length === 0) {
    return <p className="px-4 py-4 text-sm text-subtle">{t('dashboard.noErrorsInWindow')}</p>;
  }

  return (
    <dl className="divide-y divide-line">
      {classes.map((entry) => {
        const topCluster = entry.topClusters[0];

        return (
          <div key={entry.class} className="px-4 py-2">
            <div className="flex items-center gap-4">
              <dt className="min-w-0 flex-1 truncate text-base">
                <Link
                  to={runsPath({
                    status: 'Failed',
                    errorClass: entry.class,
                    startedAfter,
                    includeChildren: true,
                  })}
                >
                  {t(`dashboard.errorClass.${entry.class}`)}
                </Link>
              </dt>
              <dd className="shrink-0 text-sm text-subtle">
                {t('dashboard.errorClassRuns', { runs: count(entry.totalRuns) })}
              </dd>
            </div>
            {topCluster !== undefined && (
              <p className="mt-1 truncate text-xs text-subtle" title={topCluster.sampleMessage}>
                <Link
                  to={`runs/${encodeURIComponent(topCluster.sampleRunId)}`}
                  className="hover:text-fg hover:underline focus-visible:underline"
                >
                  {t('dashboard.errorClusterSample', {
                    count: count(topCluster.count),
                    message: topCluster.sampleMessage,
                  })}
                </Link>
                {' · '}
                {relativeTime(topCluster.lastSeenAt)}
              </p>
            )}
          </div>
        );
      })}
    </dl>
  );
}

function TopStrip({
  points,
  isLoading,
}: {
  points: TimeSeriesPoint[] | undefined;
  isLoading: boolean;
}): ReactNode {
  const t = useT();

  if (isLoading || points === undefined) {
    return (
      <Panel>
        <Loading rows={2} />
      </Panel>
    );
  }

  // Two Day buckets: yesterday (complete) and today (so far). A bucket that
  // never arrived (e.g. the instance started today) is treated as all-zero.
  const yesterday = points[0];
  const today = points[1] ?? points[0];

  const runsDelta = delta(today?.runs, yesterday?.runs);
  const errorRateToday = errorRate(today);
  const errorRateYesterday = errorRate(yesterday);

  return (
    <div className="grid grid-cols-2 gap-3 sm:grid-cols-4">
      <StripTile label={t('dashboard.runsToday')} value={count(today?.runs ?? 0)} delta={runsDelta} />
      <StripTile
        label={t('runs.stat.errorRate')}
        value={percent(errorRateToday)}
        delta={delta(errorRateToday, errorRateYesterday)}
        invertTone
      />
      <StripTile
        label={t('dashboard.tokensToday')}
        value={count((today?.inputTokens ?? 0) + (today?.outputTokens ?? 0))}
        delta={delta(
          (today?.inputTokens ?? 0) + (today?.outputTokens ?? 0),
          (yesterday?.inputTokens ?? 0) + (yesterday?.outputTokens ?? 0),
        )}
      />
      <StripTile
        label={t('dashboard.costToday')}
        value={
          (today?.currencyCount ?? 0) > 1
            ? t('cost.mixedCurrencies')
            : today?.cost === null || today?.cost === undefined
              ? '—'
              : money(today.cost, null)
        }
        delta={delta(today?.cost, yesterday?.cost)}
      />
    </div>
  );
}

function errorRate(point: TimeSeriesPoint | undefined): number | null {
  if (point === undefined || point.runs === 0) {
    return null;
  }

  return point.failedRuns / point.runs;
}

/** Percent change, or null when there is nothing to compare against. */
function delta(current: number | null | undefined, previous: number | null | undefined): number | null {
  if (current === null || current === undefined || previous === null || previous === undefined) {
    return null;
  }

  if (previous === 0) {
    return current === 0 ? 0 : null;
  }

  return (current - previous) / previous;
}

function StripTile({
  label,
  value,
  delta: deltaValue,
  invertTone = false,
}: {
  label: string;
  value: string;
  delta: number | null;
  /** A rising error rate is bad, unlike a rising run count — flip the colour rule. */
  invertTone?: boolean;
}): ReactNode {
  const t = useT();
  const rising = deltaValue !== null && deltaValue > 0;
  const falling = deltaValue !== null && deltaValue < 0;
  const good = invertTone ? falling : rising;
  const bad = invertTone ? rising : falling;

  return (
    <Panel className="px-3 py-2.5">
      <p className="text-2xs tracking-wider text-subtle uppercase">{label}</p>
      <p className="mt-0.5 font-mono text-title font-semibold tracking-tight">{value}</p>
      {deltaValue !== null && (
        <p className={cx('mt-0.5 text-xs', good && 'text-success', bad && 'text-danger')}>
          {deltaValue >= 0 ? '+' : ''}
          {percent(deltaValue)} {t('dashboard.vsYesterday')}
        </p>
      )}
    </Panel>
  );
}

/** The most requests one page of the inbox holds (`WorkflowRequestQuery.MaxTake`). */
const MAX_REQUESTS = 200;

/** The workflow requests nobody has answered. A host without the workflow engine answers `501`: nothing waits there. */
async function readWaitingRequests(): Promise<WorkflowPendingRequest[]> {
  try {
    return await unwrapAs<WorkflowPendingRequest[]>()(
      client.GET('/api/workflows/requests', { params: { query: { state: 'pending', take: MAX_REQUESTS } } }),
    );
  } catch (error) {
    if (error instanceof TraconError && error.status === 501) {
      return [];
    }

    throw error;
  }
}

function AlertsRow({
  runsWithUnknownPricing,
  awaitingRequests,
  awaitingApprovals,
  unhealthyProviders,
  canAdminister,
  countsApprovals,
  canSayAllClear,
}: {
  runsWithUnknownPricing: number | undefined;
  awaitingRequests: number | undefined;
  awaitingApprovals: number | undefined;
  unhealthyProviders: number | undefined;
  canAdminister: boolean;
  /** `false` for a role the server does not list the waiting approvals to: the strip then says that it cannot count them. */
  countsApprovals: boolean;
  /** `false` while any of the counts is unknown: a strip with nothing to report then says nothing. */
  canSayAllClear: boolean;
}): ReactNode {
  const t = useT();
  const plural = usePlural();
  const hasUnpriced = (runsWithUnknownPricing ?? 0) > 0;
  const hasUnhealthy = (unhealthyProviders ?? 0) > 0;
  const waiting = awaitingRequests ?? 0;
  const hasApprovals = (awaitingApprovals ?? 0) > 0;

  if (!hasUnpriced && !hasUnhealthy && waiting === 0 && !hasApprovals) {
    if (!canSayAllClear) {
      return null;
    }

    return (
      <p className="flex items-center gap-2 px-4 py-3 text-sm text-muted">
        <StatusDot tone="success" />
        {t(countsApprovals ? 'dashboard.allClear' : 'dashboard.allClearWithoutApprovals')}
      </p>
    );
  }

  return (
    <div className="flex flex-wrap items-center gap-2 px-4 py-3">
      {hasUnpriced && (
        <Badge tone="warn" description={t('dashboard.unpricedTitle')}>
          {plural('dashboard.unpricedRuns', runsWithUnknownPricing ?? 0)}
        </Badge>
      )}
      {hasUnhealthy && (
        <Badge tone="danger">
          <Link to="models">{plural('dashboard.unhealthyProviders', unhealthyProviders ?? 0)}</Link>
        </Badge>
      )}
      {waiting > 0 && (
        <Badge tone="info">
          <Link to="approvals">
            {plural(
              'dashboard.awaitingRequests',
              waiting,
              // A full page can have more behind it.
              waiting === MAX_REQUESTS ? { n: `${count(waiting)}+` } : undefined,
            )}
          </Link>
        </Badge>
      )}
      {hasApprovals && (
        <Badge tone="info">
          <Link to="approvals">{plural('dashboard.awaitingApprovals', awaitingApprovals ?? 0)}</Link>
        </Badge>
      )}
      {hasUnpriced && canAdminister && (
        <Link to="settings" className="text-sm text-accent hover:underline">
          {t('dashboard.configurePricing')} →
        </Link>
      )}
    </div>
  );
}

/**
 * Prices the runs whose price was unknown when they finished, and says what it did.
 *
 * The result stays on screen after the unpriced count reaches zero: it is the only place that says how many runs were
 * priced. A run that already has a price keeps it.
 */
function CostRecalculation({ hasUnpriced }: { hasUnpriced: boolean }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  // A second click can land before the busy state is drawn; one request at a time.
  const sending = useRef(false);
  const recalculate = useMutation({
    mutationFn: () =>
      unwrapAs<RunCostRecalculationResult>()(client.POST('/api/stats/recalculate-costs')),
    // Every number on this screen that counts cost or unpriced runs is now old. Not awaited: returned, the reads would
    // hold the answer back until they finish.
    onSuccess: () => {
      for (const queryKey of [['stats'], ['timeseries'], ['dashboard-top-strip']]) {
        void queryClient.invalidateQueries({ queryKey });
      }
    },
    onSettled: () => {
      sending.current = false;
    },
  });

  if (!hasUnpriced && recalculate.data === undefined && !recalculate.isError) {
    return null;
  }

  const result = recalculate.data;

  return (
    <div className="flex flex-col gap-2 border-t border-line px-4 py-3">
      {hasUnpriced && (
        <div className="flex flex-wrap items-center gap-2">
          <Button
            busy={recalculate.isPending}
            onClick={() => {
              if (!sending.current) {
                sending.current = true;
                recalculate.mutate();
              }
            }}
          >
            {t('dashboard.recalculate')}
          </Button>
          <span className="text-xs text-subtle">{t('dashboard.recalculateHint')}</span>
        </div>
      )}
      {recalculate.isError && <ErrorNote error={recalculate.error} />}
      {result !== undefined && (
        <p role="status" className="text-sm text-muted" data-testid="cost-recalculation-result">
          {t('dashboard.recalculated', {
            considered: count(result.runsConsidered),
            updated: count(result.runsUpdated),
            unknown: count(result.runsStillUnknown),
            skipped: count(result.runsSkipped),
          })}
        </p>
      )}
    </div>
  );
}

/**
 * The start of a window of `hours`, on a whole minute: a start to the millisecond would differ on every load, and the
 * error links carry it into the address.
 */
function windowStart(hours: number): string {
  const minute = 60_000;

  return new Date(Math.floor((Date.now() - hours * 3_600_000) / minute) * minute).toISOString();
}

/**
 * UTC midnight on or before `value`. Matches the server's own bucket
 * truncation (`RunTimeSeriesBucketing.Truncate` always works in UTC), so the
 * two Day buckets this produces line up with what the server will return.
 */
function startOfDay(value: Date): Date {
  return new Date(Date.UTC(value.getUTCFullYear(), value.getUTCMonth(), value.getUTCDate()));
}
