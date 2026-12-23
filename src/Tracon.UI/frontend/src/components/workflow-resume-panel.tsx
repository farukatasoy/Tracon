import { useState, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { client, unwrap } from '../lib/api';
import { absoluteTime } from '../lib/format';
import { useT } from '../lib/i18n';
import { Link, useNavigate } from '../lib/router';
import { ConfirmDialog } from './confirm-dialog';
import { Badge, Button, ErrorNote, Field, Loading, Panel, Select } from './ui';
import type { AcceptedRunResponse, WorkflowCheckpointSummary, WorkflowDefinition } from '@tracon/client';
import type { RunRecord } from '../lib/server-types';

/**
 * Resumes a workflow run that failed or was canceled, from one of its checkpoints.
 *
 * Nothing is drawn, and nothing is asked of the server, for any other run or for a caller that cannot operate: a waiting
 * run is continued by answering its request, and a completed one has nothing left to do.
 */
export function WorkflowResumePanel({ run, canOperate }: { run: RunRecord; canOperate: boolean }): ReactNode {
  if (!canOperate || run.kind !== 'Workflow' || (run.status !== 'Failed' && run.status !== 'Canceled')) {
    return null;
  }

  return <ResumeControls run={run} />;
}

/**
 * The resume is queued (`Prefer: respond-async`): the answer names the new run, and the screen goes there, which is
 * where its events are followed. This panel reads no stream of its own.
 */
function ResumeControls({ run }: { run: RunRecord }): ReactNode {
  const t = useT();
  const navigate = useNavigate();
  const [choosing, setChoosing] = useState(false);
  // Null is the server's own default: the latest checkpoint, and the definition version the run recorded.
  const [checkpointId, setCheckpointId] = useState<string | null>(null);
  const [definitionVersion, setDefinitionVersion] = useState<number | null>(null);
  // Non-null while the confirmation is open. One key for one dialog: a second click, or a retry after a refusal or a
  // lost answer, is the same request to the server and starts no second run.
  const [idempotencyKey, setIdempotencyKey] = useState<string | null>(null);

  const checkpoints = useQuery({
    queryKey: ['workflow-checkpoints', run.id],
    queryFn: () =>
      unwrap(
        client.GET('/api/workflows/runs/{runId}/checkpoints', { params: { path: { runId: run.id } } }),
      ) as Promise<WorkflowCheckpointSummary[]>,
  });

  const resume = useMutation({
    mutationFn: (key: string) =>
      unwrap(
        client.POST('/api/workflows/runs/{runId}/resume', {
          params: { path: { runId: run.id } },
          headers: { Prefer: 'respond-async', 'Idempotency-Key': key },
          body: { checkpointId, definitionVersion },
        }),
      ) as Promise<AcceptedRunResponse>,
    onSuccess: (accepted) => navigate(`runs/${encodeURIComponent(accepted.runId)}`),
  });

  const list = checkpoints.data ?? [];

  const toggleChoosing = (): void => {
    // A choice that is closed is dropped: nothing the operator cannot see is sent.
    setCheckpointId(null);
    setDefinitionVersion(null);
    setChoosing((open) => !open);
  };

  return (
    <div className="mb-4" data-testid="resume-panel">
      <Panel title={t('runDetail.resume.title')}>
        <div className="flex flex-col gap-3 p-4">
          {checkpoints.isPending ? (
            <Loading rows={1} />
          ) : checkpoints.isError ? (
            <ErrorNote error={checkpoints.error} onRetry={() => void checkpoints.refetch()} />
          ) : list.length === 0 ? (
            <NoCheckpoint source={run.continuedFromRunId} />
          ) : (
            <>
              <p className="text-xs text-subtle">{t('runDetail.resume.hint')}</p>

              <div>
                <Button tone="ghost" onClick={toggleChoosing} aria-expanded={choosing} testId="resume-choose">
                  {t('runDetail.resume.choose')}
                </Button>
              </div>

              {choosing && (
                <>
                  <CheckpointChoice checkpoints={list} selected={checkpointId} onSelect={setCheckpointId} />
                  {run.agentVersion != null && run.workflowName != null && (
                    <VersionChoice
                      name={run.workflowName}
                      recorded={run.agentVersion}
                      selected={definitionVersion}
                      onSelect={setDefinitionVersion}
                    />
                  )}
                </>
              )}

              <div>
                <Button tone="primary" onClick={() => setIdempotencyKey(newIdempotencyKey())} testId="resume-run">
                  {t('runDetail.resume.button')}
                </Button>
              </div>
            </>
          )}
        </div>
      </Panel>

      <ConfirmDialog
        open={idempotencyKey !== null}
        tone="default"
        title={t('runDetail.resume.confirm.title')}
        consequence={t('runDetail.resume.confirm.consequence')}
        confirmLabel={t('runDetail.resume.button')}
        busy={resume.isPending}
        error={resume.error}
        onConfirm={() => {
          if (idempotencyKey !== null) {
            resume.mutate(idempotencyKey);
          }
        }}
        onClose={() => {
          // Closing while the request is in flight would offer a second one under a new key.
          if (!resume.isPending) {
            setIdempotencyKey(null);
            resume.reset();
          }
        }}
      />
    </div>
  );
}

/**
 * Why there is nothing to resume from. A resumed run writes a checkpoint only once it finishes a step of its own, so
 * one that failed again before that is resumed from the run it continued.
 */
function NoCheckpoint({ source }: { source: string | null | undefined }): ReactNode {
  const t = useT();

  return (
    <p className="text-base text-muted" data-testid="resume-none">
      {source == null ? (
        t('runDetail.resume.noCheckpoint')
      ) : (
        <>
          {t('runDetail.resume.noCheckpointContinued')}{' '}
          <Link to={`runs/${encodeURIComponent(source)}`} className="text-accent underline">
            {t('runDetail.resume.noCheckpointSource')}
          </Link>
        </>
      )}
    </p>
  );
}

/** Newest first, each numbered in the order the run wrote them. */
function CheckpointChoice({
  checkpoints,
  selected,
  onSelect,
}: {
  checkpoints: WorkflowCheckpointSummary[];
  /** Null stands for the latest. */
  selected: string | null;
  onSelect: (checkpointId: string | null) => void;
}): ReactNode {
  const t = useT();

  return (
    <fieldset>
      <legend className="text-xs text-muted">{t('runDetail.resume.checkpoint')}</legend>
      <ol className="mt-1 flex max-h-48 flex-col gap-1 overflow-y-auto">
        {checkpoints
          .map((checkpoint, index) => ({ checkpoint, number: index + 1, latest: index === checkpoints.length - 1 }))
          .reverse()
          .map(({ checkpoint, number, latest }) => (
            <li key={checkpoint.checkpointId}>
              <label className="flex flex-wrap items-center gap-2 text-base">
                <input
                  type="radio"
                  name="resume-checkpoint"
                  checked={selected === null ? latest : selected === checkpoint.checkpointId}
                  onChange={() => onSelect(latest ? null : checkpoint.checkpointId)}
                />
                <span>{t('runDetail.resume.checkpointNumber', { number })}</span>
                <span className="text-subtle">{absoluteTime(checkpoint.createdAt)}</span>
                {latest && <Badge>{t('runDetail.resume.latest')}</Badge>}
              </label>
            </li>
          ))}
      </ol>
    </fieldset>
  );
}

/**
 * The stored workflow's versions. Only a run that recorded one has any: a workflow defined in code keeps no history.
 * The recorded version is the default and is not listed a second time.
 */
function VersionChoice({
  name,
  recorded,
  selected,
  onSelect,
}: {
  name: string;
  recorded: number;
  selected: number | null;
  onSelect: (version: number | null) => void;
}): ReactNode {
  const t = useT();
  const versions = useQuery({
    queryKey: ['workflow-versions', name],
    queryFn: () =>
      unwrap(
        client.GET('/api/workflows/{name}/versions', { params: { path: { name } } }),
      ) as Promise<WorkflowDefinition[]>,
  });

  return (
    <div className="flex max-w-xs flex-col gap-1">
      <Field label={t('runDetail.resume.version')} hint={t('runDetail.resume.versionWarning')}>
        {(ids) => (
          <Select
            {...ids}
            testId="resume-version"
            value={selected === null ? '' : String(selected)}
            onChange={(value) => onSelect(value === '' ? null : Number(value))}
          >
            <option value="">{t('runDetail.resume.versionRecorded', { version: recorded })}</option>
            {(versions.data ?? [])
              .map((definition) => Number(definition.version))
              .filter((version) => version !== recorded)
              .map((version) => (
                <option key={version} value={String(version)}>
                  v{version}
                </option>
              ))}
          </Select>
        )}
      </Field>
      {versions.isError && <ErrorNote error={versions.error} onRetry={() => void versions.refetch()} />}
    </div>
  );
}

/**
 * `crypto.randomUUID` exists only in a secure context, and a console served over plain HTTP on a host name is not one.
 * `getRandomValues` is available everywhere.
 */
function newIdempotencyKey(): string {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), (byte) => byte.toString(16).padStart(2, '0')).join('');
}
