import { describe, expect, it } from 'vitest';
import { routes } from '../app';
import { testMeta } from '../test/api-fixtures';
import { BUILT_IN_JOB_KEYS, jobRetry, jobTargetPath } from './job-target';
import { matchRoute } from './router';
import type { JobItemRecord, JobRecord } from './server-types';

const RUN_ITEM = '0199-item-run';

function job(overrides: Partial<JobRecord>): JobRecord {
  return {
    id: '0199-job',
    tenantId: 'default',
    handlerKey: 'tracon.agent-run',
    targetName: 'support',
    status: 'Failed',
    lane: 'default',
    payload: {},
    attempt: 1,
    maxAttempts: 1,
    totalItems: 0,
    doneItems: 0,
    failedItems: 0,
    scheduledFor: '2026-12-23T10:00:00Z',
    createdAt: '2026-12-23T10:00:00Z',
    ...overrides,
  } as JobRecord;
}

function items(runId: string | null, status = 'Failed'): JobItemRecord[] {
  return [{ id: 'i', jobId: '0199-job', seq: 1, input: 'x', status, runId }] as unknown as JobItemRecord[];
}

/** Whether the console has a screen for an address: the query string is not part of the route. */
function hasScreen(to: string): boolean {
  const path = to.split('?')[0] ?? '';

  return routes(testMeta).some((route) => matchRoute(route.pattern, path) !== null);
}

/** What each built-in key leads to: its target, and where the same work can be started again. */
const EXPECTED: [string, string, string, unknown, ReturnType<typeof jobRetry>, string][] = [
  ['tracon.agent-batch', 'support', 'agents/support', {}, { kind: 'replayItem' }, 'item'],
  ['tracon.agent-run', 'support', 'agents/support', {}, { kind: 'replay', to: 'runs/0199-job' }, ''],
  ['tracon.approval-resume', 'support', 'agents/support', {}, { kind: 'replay', to: 'runs/0199-job' }, ''],
  ['tracon.run-continuation', 'support', 'agents/support', {}, { kind: 'replay', to: 'runs/0199-job' }, ''],
  ['tracon.online-eval', 'support', 'agents/support', {}, null, 'item'],
  ['tracon.eval', 'support', 'agents/support', { suiteName: 'smoke test' }, { kind: 'evalRun', to: 'evals/smoke%20test' }, ''],
  ['tracon.workflow', 'triage', 'workflows/triage', {}, { kind: 'resumeItem' }, 'item'],
  ['tracon.workflow-run', 'triage', 'workflows/triage', {}, { kind: 'resume', to: 'runs/0199-job' }, ''],
  ['tracon.webhook-delivery', 'order service', 'settings?webhook=order%20service', {}, { kind: 'redeliver', to: 'settings?webhook=order%20service' }, ''],
  ['tracon.retention', 'runs', 'settings?section=retention', {}, { kind: 'retention', to: 'settings?section=retention' }, ''],
  ['tracon.retention.fanout', '*', 'settings?section=retention', {}, { kind: 'retention', to: 'settings?section=retention' }, ''],
];

describe('job targets', () => {
  it('maps every built-in key in the table', () => {
    expect(Object.keys(BUILT_IN_JOB_KEYS).sort()).toEqual(EXPECTED.map(([key]) => key).sort());
  });

  it.each(EXPECTED)('%s leads to its target and to the way to run it again', (handlerKey, targetName, path, payload, retry, item) => {
    const target = jobTargetPath(handlerKey, targetName);
    const again = jobRetry(job({ handlerKey, targetName, payload }), items(item === 'item' ? RUN_ITEM : null));

    expect(target).toBe(path);
    expect(hasScreen(path)).toBe(true);
    expect(again).toEqual(retry);

    if (again !== null && 'to' in again) {
      expect(hasScreen(again.to)).toBe(true);
    }
  });

  it('keeps a key a host registered as plain text', () => {
    expect(jobTargetPath('contoso.report', 'monthly')).toBeNull();
    expect(jobRetry(job({ handlerKey: 'contoso.report' }), items(RUN_ITEM))).toBeNull();
  });

  it('sends a scheduled job to its schedule, whatever its key', () => {
    for (const handlerKey of ['tracon.eval', 'tracon.agent-batch', 'contoso.report']) {
      expect(jobRetry(job({ handlerKey, scheduleId: 'schedule-1' }), items(null))).toEqual({ kind: 'schedule', to: 'jobs' });
    }
  });

  it('offers a way to run it again only when the job did not fully succeed', () => {
    expect(jobRetry(job({ status: 'Pending' }), items(null))).toBeNull();
    expect(jobRetry(job({ status: 'Running' }), items(null))).toBeNull();
    expect(jobRetry(job({ status: 'Leased' }), items(null))).toBeNull();
    expect(jobRetry(job({ status: 'Completed' }), items(null))).toBeNull();
    expect(jobRetry(job({ status: 'Completed', failedItems: 1 }), items(null))).not.toBeNull();
    expect(jobRetry(job({ status: 'Cancelled' }), items(null))).not.toBeNull();
  });

  it('names no item run or eval suite the job does not carry', () => {
    expect(jobRetry(job({ handlerKey: 'tracon.agent-batch' }), items(null))).toBeNull();
    expect(jobRetry(job({ handlerKey: 'tracon.eval', payload: [] }), items(null))).toBeNull();
    expect(jobRetry(job({ handlerKey: 'tracon.eval', payload: { suiteName: 3 } }), items(null))).toBeNull();
  });
});

describe('a way that does not exist is not named', () => {
  it('says nothing about a job no worker ever attempted', () => {
    // A queued run canceled before a worker took it has no recorded input, a canceled delivery job leaves its
    // delivery pending, and neither screen then offers anything.
    for (const overrides of [
      { handlerKey: 'tracon.agent-run' },
      { handlerKey: 'tracon.workflow-run' },
      { handlerKey: 'tracon.webhook-delivery' },
      { handlerKey: 'tracon.retention' },
      { handlerKey: 'tracon.eval', payload: { suiteName: 'smoke' } },
      { handlerKey: 'tracon.agent-run', scheduleId: 'schedule-1' },
    ]) {
      expect(jobRetry(job({ ...overrides, status: 'Cancelled', attempt: 0 }), items(RUN_ITEM))).toBeNull();
    }
  });

  it('offers redeliver only for a delivery job that failed: a canceled one leaves its delivery pending', () => {
    expect(jobRetry(job({ handlerKey: 'tracon.webhook-delivery', status: 'Cancelled', attempt: 2 }), items(null))).toBeNull();
    expect(jobRetry(job({ handlerKey: 'tracon.webhook-delivery', status: 'Completed', failedItems: 1 }), items(null))).toBeNull();
    expect(jobRetry(job({ handlerKey: 'tracon.webhook-delivery', status: 'Failed' }), items(null))).not.toBeNull();
  });

  it('points at an item run only when an item that ran failed', () => {
    const batch = job({ handlerKey: 'tracon.agent-batch', status: 'Cancelled', attempt: 1 });

    expect(jobRetry(batch, items(RUN_ITEM, 'Completed'))).toBeNull();
    expect(jobRetry(batch, items(null, 'Failed'))).toBeNull();
    expect(jobRetry(batch, items(RUN_ITEM, 'Failed'))).toEqual({ kind: 'replayItem' });
  });
});
