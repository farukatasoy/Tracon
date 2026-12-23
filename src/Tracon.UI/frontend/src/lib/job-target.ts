/**
 * Where a job's target lives in the console, and where the same work can be started again.
 *
 * A finished job is never put back in the queue: a queued run, for one, takes its job's id, and that id cannot be used
 * twice. So the job screen links to the screen that already offers the action instead of repeating it. A key the table
 * does not know belongs to a host's own handler: its target stays plain text.
 */
import type { JobItemRecord, JobRecord } from './server-types';

/** What a job's target name names. */
type TargetKind = 'agent' | 'workflow' | 'webhook' | 'retention';

/** How the work of a finished job can be done again, when no schedule queued it. */
type AgainKind = 'replay' | 'resume' | 'replayItem' | 'resumeItem' | 'evalRun' | 'redeliver' | 'retention';

/** One entry for each built-in handler key; a test on the server side keeps the two lists equal. */
export const BUILT_IN_JOB_KEYS: Readonly<Record<string, { target: TargetKind; again: AgainKind | null }>> = {
  'tracon.agent-batch': { target: 'agent', again: 'replayItem' },
  'tracon.agent-run': { target: 'agent', again: 'replay' },
  'tracon.approval-resume': { target: 'agent', again: 'replay' },
  'tracon.run-continuation': { target: 'agent', again: 'replay' },
  // A score is taken from a sampled production run: nothing starts it by hand.
  'tracon.online-eval': { target: 'agent', again: null },
  'tracon.eval': { target: 'agent', again: 'evalRun' },
  'tracon.workflow': { target: 'workflow', again: 'resumeItem' },
  'tracon.workflow-run': { target: 'workflow', again: 'resume' },
  'tracon.webhook-delivery': { target: 'webhook', again: 'redeliver' },
  'tracon.retention': { target: 'retention', again: 'retention' },
  'tracon.retention.fanout': { target: 'retention', again: 'retention' },
};

export type JobRetry =
  | { kind: 'schedule' | 'replay' | 'resume' | 'evalRun' | 'redeliver' | 'retention'; to: string }
  | { kind: 'replayItem' | 'resumeItem' };

/** The screen that shows a job's target, or `null` when the console knows none. */
export function jobTargetPath(handlerKey: string, targetName: string): string | null {
  const name = encodeURIComponent(targetName);

  switch (BUILT_IN_JOB_KEYS[handlerKey]?.target) {
    case 'agent':
      return `agents/${name}`;
    case 'workflow':
      return `workflows/${name}`;
    case 'webhook':
      return `settings?webhook=${name}`;
    case 'retention':
      return 'settings?section=retention';
    default:
      return null;
  }
}

/**
 * The way to do a job's work again: `null` when the job did not fail, when no worker ever attempted it, or when no
 * screen can start it again.
 *
 * A job a schedule queued points at the schedule, whatever its key: a host's own handler can be scheduled too.
 */
export function jobRetry(job: JobRecord, items: readonly JobItemRecord[]): JobRetry | null {
  const failed =
    job.status === 'Failed' || job.status === 'Cancelled' || (job.status === 'Completed' && job.failedItems > 0);

  // A job canceled before any worker took it failed at nothing, and the screens have nothing for it: a queued run that
  // never started has no recorded input to replay.
  if (!failed || job.attempt === 0) {
    return null;
  }

  if (job.scheduleId != null) {
    return { kind: 'schedule', to: 'jobs' };
  }

  const again = BUILT_IN_JOB_KEYS[job.handlerKey]?.again ?? null;

  switch (again) {
    // The job of a queued run carries the run's own id.
    case 'replay':
    case 'resume':
      return { kind: again, to: `runs/${encodeURIComponent(job.id)}` };
    // A failed item's run is what gets replayed or resumed; without one there is nothing to open.
    case 'replayItem':
    case 'resumeItem':
      return items.some((item) => item.status === 'Failed' && item.runId != null) ? { kind: again } : null;
    case 'evalRun': {
      const suite = suiteNameOf(job.payload);

      return suite === null ? null : { kind: again, to: `evals/${encodeURIComponent(suite)}` };
    }
    // Only a failed job left a delivery that can be sent again: a canceled one leaves it pending, and the history
    // offers nothing for a pending delivery.
    case 'redeliver':
      return job.status === 'Failed' ? { kind: again, to: jobTargetPath(job.handlerKey, job.targetName) ?? 'settings' } : null;
    case 'retention':
      return { kind: again, to: jobTargetPath(job.handlerKey, job.targetName) ?? 'settings' };
    default:
      return null;
  }
}

function suiteNameOf(payload: unknown): string | null {
  if (typeof payload !== 'object' || payload === null || !('suiteName' in payload)) {
    return null;
  }

  return typeof payload.suiteName === 'string' ? payload.suiteName : null;
}
