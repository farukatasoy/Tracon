import type { ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { client, unwrap, unwrapAs } from '../lib/api';
import { Link } from '../lib/router';
import { absoluteTime, relativeTime, shortId } from '../lib/format';
import { useT, type MessageKey } from '../lib/i18n';
import { jobRetry, jobTargetPath, type JobRetry } from '../lib/job-target';
import {
  Badge,
  Button,
  Empty,
  ErrorNote,
  LinkButton,
  Loading,
  Mono,
  PageHeader,
  Panel,
  Stat,
  Table,
  Td,
  Th,
} from '../components/ui';
import { JobProgressBar, JobStatusBadge } from './jobs';
import type { JobItemStatus, TraconMetaResponse as Meta } from '@tracon/client';
import type { JobDetailResponse } from '../lib/server-types';

function ItemStatusBadge({ status }: { status: JobItemStatus }): ReactNode {
  const t = useT();

  switch (status) {
    case 'Completed':
      return <Badge tone="success">{t('runs.status.completed')}</Badge>;
    case 'Failed':
      return <Badge tone="danger">{t('runs.status.failed')}</Badge>;
    default:
      return <Badge>{t('jobs.status.pending')}</Badge>;
  }
}

/**
 * The ways that need an administrator: schedules are listed only for one (triggering takes an operator, but no other
 * role sees the list), and so are webhook deliveries and retention.
 */
const ADMINISTRATOR_ONLY: ReadonlySet<JobRetry['kind']> = new Set(['schedule', 'redeliver', 'retention']);

/** Whether the caller's role reaches the action the note points at. */
function reaches(meta: Meta, retry: JobRetry): boolean {
  return ADMINISTRATOR_ONLY.has(retry.kind) ? meta.roles.canAdminister : meta.roles.canOperate;
}

const RETRY_LABEL: Record<JobRetry['kind'], MessageKey> = {
  schedule: 'jobs.retry.schedule',
  replay: 'jobs.retry.replay',
  resume: 'jobs.retry.resume',
  replayItem: 'jobs.retry.replayItem',
  resumeItem: 'jobs.retry.resumeItem',
  evalRun: 'jobs.retry.evalRun',
  redeliver: 'jobs.retry.redeliver',
  retention: 'jobs.retry.retention',
};

/** Where the work of a failed job can be started again; the job itself never goes back to the queue. */
function RetryNote({ retry }: { retry: JobRetry }): ReactNode {
  const t = useT();

  return (
    <p className="border-t border-line px-4 py-2.5 text-sm text-muted" data-testid="job-retry">
      {t('jobs.retry.notice')}{' '}
      {'to' in retry ? (
        <Link to={retry.to} className="text-accent hover:underline">
          {t(RETRY_LABEL[retry.kind])}
        </Link>
      ) : (
        t(RETRY_LABEL[retry.kind])
      )}
    </p>
  );
}

export function JobDetailScreen({ id, meta }: { id: string; meta: Meta }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();

  const detail = useQuery({
    queryKey: ['job', id],
    queryFn: () =>
      unwrapAs<JobDetailResponse>()(client.GET('/api/jobs/{id}', { params: { path: { id } } })),
    refetchInterval: 5_000,
  });

  const cancel = useMutation({
    mutationFn: () => unwrap(client.POST('/api/jobs/{id}/cancel', { params: { path: { id } } })),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['job', id] }),
  });

  const title = t('jobs.jobTitle', { id: shortId(id, 13, 6) });

  if (detail.isPending) {
    return (
      <>
        <PageHeader title={title} />
        <Panel>
          <Loading rows={8} />
        </Panel>
      </>
    );
  }

  if (detail.isError) {
    return (
      <>
        <PageHeader title={title} />
        <Panel>
          <div className="p-4">
            <ErrorNote error={detail.error} onRetry={() => void detail.refetch()} />
          </div>
        </Panel>
      </>
    );
  }

  const { job, items } = detail.data;
  const cancellable = job.status === 'Pending' || job.status === 'Leased' || job.status === 'Running';
  const targetPath = jobTargetPath(job.handlerKey, job.targetName);
  const retry = jobRetry(job, items);

  return (
    <>
      <PageHeader
        title={title}
        description={
          <>
            <Mono copy={job.id}>{job.id}</Mono> — {job.handlerKey} ·{' '}
            {targetPath === null ? job.targetName : <Link to={targetPath}>{job.targetName}</Link>} · {job.lane}
          </>
        }
        actions={
          <>
            <LinkButton to="jobs" tone="ghost">
              {t('nav.jobs')}
            </LinkButton>
            {meta.roles.canOperate && cancellable && (
              <Button tone="danger" busy={cancel.isPending} onClick={() => cancel.mutate()}>
                {t('common.cancel')}
              </Button>
            )}
          </>
        }
      />

      {cancel.isError && (
        <div className="mb-4">
          <ErrorNote error={cancel.error} onRetry={() => cancel.mutate()} />
        </div>
      )}

      <Panel className="mb-4">
        <div className="grid grid-cols-2 gap-4 p-4 sm:grid-cols-4">
          <div>
            <span className="block text-2xs tracking-wider text-subtle uppercase">
              {t('common.status')}
            </span>
            <span className="mt-0.5 block">
              <JobStatusBadge status={job.status} />
            </span>
          </div>
          <div>
            <span className="block text-2xs tracking-wider text-subtle uppercase">
              {t('jobs.progress')}
            </span>
            <span className="mt-0.5 block">
              <JobProgressBar done={job.doneItems} failed={job.failedItems} total={job.totalItems} />
            </span>
          </div>
          <Stat label={t('jobs.attempt')} value={String(job.attempt)} />
          <Stat
            label={t('jobs.scheduledFor')}
            value={relativeTime(job.scheduledFor)}
            hint={absoluteTime(job.scheduledFor)}
          />
        </div>

        {job.errorMessage != null && job.errorMessage.length > 0 && (
          <div className="border-t border-line px-4 py-2.5">
            {/* Server text, never translated. No retry either: the
                failure is recorded history, not this screen's request. */}
            <ErrorNote error={new Error(job.errorMessage)} />
          </div>
        )}

        {retry !== null && reaches(meta, retry) && <RetryNote retry={retry} />}
      </Panel>

      <Panel title={t('jobs.items')}>
        {items.length === 0 ? (
          /* No action: a job's items are written when it is queued, so there is
             nothing a reader of this screen can create. */
          <Empty title={t('jobs.noItems')}>{t('jobs.noItemsBody')}</Empty>
        ) : (
          <Table label={t('jobs.items')}>
            <thead>
              <tr>
                <Th className="text-right">{t('jobs.seq')}</Th>
                <Th>{t('jobs.input')}</Th>
                <Th>{t('common.status')}</Th>
                <Th>{t('runs.column.run')}</Th>
                <Th>{t('common.error')}</Th>
              </tr>
            </thead>
            <tbody>
              {items.map((item) => (
                <tr key={item.id} className="focus-within:bg-raised hover:bg-raised">
                  <Td className="text-right font-mono text-id text-muted">{item.seq}</Td>
                  <Td className="max-w-sm truncate" title={item.input}>
                    {item.input}
                  </Td>
                  <Td><ItemStatusBadge status={item.status} /></Td>
                  <Td>
                    {item.runId != null ? (
                      <Link to={`runs/${encodeURIComponent(item.runId)}`}>
                        <Mono>{shortId(item.runId, 13, 6)}</Mono>
                      </Link>
                    ) : (
                      <span className="text-subtle">—</span>
                    )}
                  </Td>
                  <Td className="max-w-xs truncate text-danger" title={item.error ?? undefined}>
                    {item.error ?? ''}
                  </Td>
                </tr>
              ))}
            </tbody>
          </Table>
        )}
      </Panel>
    </>
  );
}
