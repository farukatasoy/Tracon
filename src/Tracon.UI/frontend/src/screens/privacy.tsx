import { useState, type ReactNode } from 'react';
import { useMutation } from '@tanstack/react-query';
import type { DataSubjectErasureResult, TraconMetaResponse as Meta } from '@tracon/client';
import { TraconError, client, unwrap } from '../lib/api';
import { absoluteTime, count } from '../lib/format';
import { useT } from '../lib/i18n';
import { getProtocol } from '../lib/protocol';
import { uiUrl } from '../lib/base';
import { Link } from '../lib/router';
import { useTargetTenant } from '../lib/tenant';
import { ConfirmDialog } from '../components/confirm-dialog';
import { useReadOnlyTarget } from '../components/tenant-switcher';
import {
  Button,
  ErrorNote,
  Field,
  Mono,
  PageHeader,
  Panel,
  Table,
  Td,
  TextInput,
  Th,
  Unauthorized,
} from '../components/ui';

/** Where the documentation shows how to register the resolver both endpoints need. */
const RESOLVER_GUIDE = 'https://tracon.dev/concepts/governance/#data-subject-rights';

/** Where the documentation says what an erasure does not reach: the memory an agent keeps for all its users. */
const MEMORY_GUIDE = 'https://tracon.dev/guides/context-and-memory/';

/**
 * Export and erasure of one data subject's content.
 *
 * Erasure is three steps: type the id, preview, delete. The delete button opens only for the id that was previewed, the
 * confirmation asks for that id again, and the answer stays on the screen: a second erasure finds nothing and counts 0.
 * Both operations act on the tenant the console shows. The server is the enforcement; this screen only orders the steps.
 */
export function PrivacyScreen({ meta }: { meta: Meta }): ReactNode {
  const t = useT();

  return (
    <>
      <PageHeader title={t('nav.privacy')} description={t('privacy.description')} />
      {meta.roles.canAdminister ? (
        <DataSubjectWorkbench />
      ) : (
        <Panel>
          <Unauthorized requires="administrator" />
        </Panel>
      )}
    </>
  );
}

interface Preview {
  subjectId: string;
  result: DataSubjectErasureResult;
}

interface Erasure {
  subjectId: string;
  /** The visited tenant, or `null` for the operator's own. */
  tenant: string | null;
  receivedAt: string;
  result: DataSubjectErasureResult;
}

function DataSubjectWorkbench(): ReactNode {
  const t = useT();
  const tenant = useTargetTenant();
  const readOnly = useReadOnlyTarget();
  const [text, setText] = useState('');
  const [previewed, setPreviewed] = useState<Preview | null>(null);
  const [erasures, setErasures] = useState<Erasure[]>([]);
  const [confirming, setConfirming] = useState(false);

  const subjectId = text.trim();
  // The id travels as one path segment. A browser resolves '.' and '..' out of the path, even percent-encoded, and the
  // server keeps an encoded slash encoded, so the resolver would be asked about another id.
  const unsendable = subjectId === '.' || subjectId === '..' || subjectId.includes('/');
  const usable = subjectId.length > 0 && !unsendable;

  const preview = useMutation({
    mutationFn: (id: string) =>
      unwrap(client.DELETE('/api/data-subjects/{id}', { params: { path: { id }, query: { dryRun: true } } })),
    onSuccess: (result, id) => setPreviewed({ subjectId: id, result }),
  });

  const download = useMutation({
    mutationFn: async (id: string) => {
      const { data, response } = await client.GET('/api/data-subjects/{id}/export', {
        params: { path: { id } },
        // The document is written as the server sent it; parsing it would rewrite it.
        parseAs: 'blob',
      });

      saveFile(data as Blob, `data-subject-export-${fileName(id)}.json`);

      return { subjectId: id, unresolved: response.headers.get(getProtocol().unresolvedConversationsHeader) };
    },
  });

  // A preview belongs to the id it was made for.
  const current = previewed !== null && previewed.subjectId === subjectId ? previewed : null;

  const changeSubject = (value: string): void => {
    setText(value);
    setPreviewed(null);
    preview.reset();
    download.reset();
  };

  const failure = preview.error ?? download.error;

  return (
    <div className="flex flex-col gap-4">
      <Panel title={t('privacy.subject.title')}>
        <div className="flex flex-col gap-3 p-4">
          <Field label={t('privacy.subject.label')} hint={t('privacy.subject.hint')}>
            {(ids) => (
              <TextInput
                {...ids}
                value={text}
                autoComplete="off"
                spellCheck={false}
                data-testid="privacy-subject"
                onChange={(event) => changeSubject(event.target.value)}
              />
            )}
          </Field>

          {unsendable && (
            <p className="text-sm text-warn" data-testid="privacy-subject-invalid">
              {t('privacy.subject.invalid')}
            </p>
          )}

          {readOnly && (
            <p className="text-sm text-warn" data-testid="privacy-read-only">
              {t('privacy.readOnly', { tenant: tenant ?? '' })}
            </p>
          )}

          <div className="flex flex-wrap items-center gap-2">
            <Button
              testId="privacy-export"
              busy={download.isPending}
              disabled={!usable}
              onClick={() => download.mutate(subjectId)}
            >
              {t('privacy.export')}
            </Button>
            <Button
              testId="privacy-preview"
              busy={preview.isPending}
              disabled={!usable || readOnly}
              onClick={() => preview.mutate(subjectId)}
            >
              {t('privacy.preview')}
            </Button>
            <Button
              tone="danger"
              testId="privacy-delete"
              disabled={current === null || readOnly}
              onClick={() => setConfirming(true)}
            >
              {t('privacy.delete')}
            </Button>
          </div>

          <p className="text-sm text-muted">{t('privacy.order')}</p>

          {download.data !== undefined && (
            <p className="text-sm text-muted" data-testid="privacy-export-result">
              {t('privacy.export.done', { id: download.data.subjectId })}{' '}
              {download.data.unresolved === null
                ? t('privacy.export.unresolvedUnknown')
                : t('privacy.export.unresolved', { count: download.data.unresolved })}
            </p>
          )}

          {failure !== null && failure !== undefined && (
            <>
              <ErrorNote error={failure} />
              {/* Only one refusal of these two endpoints is a 409: no resolver is registered. */}
              {failure instanceof TraconError && failure.status === 409 && (
                <p className="text-sm text-muted">
                  <a
                    href={RESOLVER_GUIDE}
                    target="_blank"
                    rel="noreferrer noopener"
                    className="text-accent hover:underline focus-visible:underline"
                    data-testid="privacy-resolver-help"
                  >
                    {t('privacy.resolverHelp')}
                  </a>
                </p>
              )}
            </>
          )}
        </div>

        <p className="border-t border-line px-4 py-2.5 text-xs text-subtle">
          {t('privacy.notReached')}{' '}
          <a
            href={MEMORY_GUIDE}
            target="_blank"
            rel="noreferrer noopener"
            className="text-accent hover:underline focus-visible:underline"
          >
            {t('privacy.notReached.link')}
          </a>
        </p>
      </Panel>

      {current !== null && (
        <Panel title={t('privacy.preview.title', { id: current.subjectId })}>
          <div data-testid="privacy-preview-result">
            {/* Without a SQL provider the server has no target at all: a bare total of 0 would read as "already clean". */}
            {Object.keys(current.result.rowsByTarget).length === 0 && (
              <p className="px-4 pt-3 text-sm text-warn" data-testid="privacy-no-storage">
                {t('privacy.rows.none')}
              </p>
            )}
            <RowsTable rows={current.result.rowsByTarget} />
            <Warnings result={current.result} />
          </div>
        </Panel>
      )}

      {erasures.map((erasure) => (
        <ErasureRecord key={erasure.receivedAt} erasure={erasure} />
      ))}

      {confirming && current !== null && (
        <EraseDialog
          preview={current}
          tenant={tenant}
          onClose={() => setConfirming(false)}
          onRefused={() => preview.mutate(current.subjectId)}
          onErased={(result) => {
            setErasures((earlier) => [
              { subjectId: current.subjectId, tenant, receivedAt: new Date().toISOString(), result },
              ...earlier,
            ]);
            // The preview described what is now gone: a new one is needed before anything is erased again.
            setPreviewed(null);
            setConfirming(false);
          }}
        />
      )}
    </div>
  );
}

/**
 * The confirmation: the operator types the id again. When the server refuses because runs of the subject are still in
 * progress, a separate box asks whether to erase anyway.
 */
function EraseDialog({
  preview,
  tenant,
  onClose,
  onRefused,
  onErased,
}: {
  preview: Preview;
  tenant: string | null;
  onClose: () => void;
  onRefused: () => void;
  onErased: (result: DataSubjectErasureResult) => void;
}): ReactNode {
  const t = useT();
  const [typed, setTyped] = useState('');
  const [refused, setRefused] = useState(false);
  const [force, setForce] = useState(false);

  const erase = useMutation({
    mutationFn: () =>
      unwrap(
        client.DELETE('/api/data-subjects/{id}', {
          params: { path: { id: preview.subjectId }, query: { dryRun: false, ...(force ? { force: true } : {}) } },
        }),
      ),
    onSuccess: onErased,
    onError: (error) => {
      // The preview worked, so a resolver is registered and a 409 here is the runs in progress.
      if (error instanceof TraconError && error.status === 409) {
        setRefused(true);
        onRefused();
      }
    },
  });

  const rows = total(preview.result.rowsByTarget);

  return (
    <ConfirmDialog
      open
      testId="privacy-confirm"
      title={t('privacy.confirm.title')}
      consequence={
        tenant === null
          ? t('privacy.confirm.body', { id: preview.subjectId, rows: count(rows) })
          : t('privacy.confirm.bodyTenant', { id: preview.subjectId, rows: count(rows), tenant })
      }
      confirmLabel={t('privacy.confirm.accept')}
      confirmDisabled={typed.trim() !== preview.subjectId}
      busy={erase.isPending}
      error={erase.error}
      // While the erasure runs, the dialog stays: its answer is the only one that counts the rows.
      onClose={() => {
        if (!erase.isPending) {
          onClose();
        }
      }}
      onConfirm={() => erase.mutate()}
    >
      <Field label={t('privacy.confirm.type', { id: preview.subjectId })}>
        {(ids) => (
          <TextInput
            {...ids}
            value={typed}
            autoComplete="off"
            spellCheck={false}
            data-testid="privacy-confirm-id"
            onChange={(event) => setTyped(event.target.value)}
          />
        )}
      </Field>

      {refused && (
        <div className="flex flex-col gap-1.5">
          <label className="flex items-center gap-2 text-base">
            <input
              type="checkbox"
              checked={force}
              data-testid="privacy-force"
              onChange={(event) => setForce(event.target.checked)}
            />
            {t('privacy.force')}
          </label>
          <p className="text-sm text-muted">{t('privacy.force.hint')}</p>
        </div>
      )}
    </ConfirmDialog>
  );
}

function RowsTable({ rows }: { rows: DataSubjectErasureResult['rowsByTarget'] }): ReactNode {
  const t = useT();
  const targets = Object.keys(rows).sort();

  return (
    <Table label={t('privacy.rows')}>
      <thead>
        <tr>
          <Th>{t('privacy.rows.target')}</Th>
          <Th className="text-right">{t('privacy.rows')}</Th>
        </tr>
      </thead>
      <tbody>
        {targets.map((target) => (
          <tr key={target}>
            <Td>
              <Mono>{target}</Mono>
            </Td>
            <Td className="text-right tabular-nums">{count(Number(rows[target]))}</Td>
          </tr>
        ))}
        <tr>
          <Td className="font-medium">{t('privacy.rows.total')}</Td>
          <Td className="text-right font-medium tabular-nums">{count(total(rows))}</Td>
        </tr>
      </tbody>
    </Table>
  );
}

/**
 * What the counts do not cover: runs still in progress and conversations the server could not read. With `newTab` a
 * run opens in a new tab, because leaving the screen would lose the answer.
 */
function Warnings({ result, newTab = false }: { result: DataSubjectErasureResult; newTab?: boolean }): ReactNode {
  const t = useT();
  const active = result.activeRunIds ?? [];
  const unresolved = Number(result.unresolvedConversations);

  if (active.length === 0 && unresolved === 0) {
    return null;
  }

  return (
    <div className="flex flex-col gap-2 px-4 py-3">
      {active.length > 0 && (
        <div className="text-sm">
          <p className="text-warn">{result.dryRun ? t('privacy.activeRuns') : t('privacy.activeRuns.forced')}</p>
          <ul className="mt-1 flex flex-col gap-0.5">
            {active.map((runId) => (
              <li key={runId}>
                {newTab ? (
                  <a
                    href={uiUrl(`runs/${encodeURIComponent(runId)}`)}
                    target="_blank"
                    // An opener, on a link to the console itself: the new tab then starts with a copy of this tab's
                    // session storage, so it keeps the token and the visited tenant.
                    rel="opener"
                    className="font-mono text-id text-accent hover:underline"
                  >
                    {runId}
                  </a>
                ) : (
                  <Link to={`runs/${encodeURIComponent(runId)}`} className="font-mono text-id text-accent hover:underline">
                    {runId}
                  </Link>
                )}
              </li>
            ))}
          </ul>
        </div>
      )}
      {unresolved > 0 && (
        <p className="text-sm text-warn" data-testid="privacy-unresolved">
          {result.dryRun
            ? t('privacy.unresolved', { count: count(unresolved) })
            : t('privacy.unresolved.erased', { count: count(unresolved) })}
        </p>
      )}
    </div>
  );
}

/** The answer of one erasure. It is not stored anywhere the console can read it back from, so it can be saved. */
function ErasureRecord({ erasure }: { erasure: Erasure }): ReactNode {
  const t = useT();

  return (
    <div data-testid="privacy-result">
      <Panel
        title={t('privacy.result.title', { id: erasure.subjectId })}
        actions={
          <Button
            testId="privacy-result-download"
            onClick={() =>
              saveFile(
                new Blob(
                  [
                    JSON.stringify(
                      {
                        subjectId: erasure.subjectId,
                        tenantId: erasure.tenant ?? undefined,
                        receivedAt: erasure.receivedAt,
                        ...erasure.result,
                      },
                      null,
                      2,
                    ),
                  ],
                  { type: 'application/json' },
                ),
                `data-subject-erasure-${fileName(erasure.subjectId)}.json`,
              )
            }
          >
            {t('privacy.result.download')}
          </Button>
        }
      >
        <p className="px-4 py-3 text-sm">{t('privacy.result.keep', { time: absoluteTime(erasure.receivedAt) })}</p>
        <RowsTable rows={erasure.result.rowsByTarget} />
        <Warnings result={erasure.result} newTab />
      </Panel>
    </div>
  );
}

function total(rows: DataSubjectErasureResult['rowsByTarget']): number {
  return Object.values(rows).reduce<number>((sum, value) => sum + Number(value), 0);
}

/** An id made safe for a file name: it can hold any character, a path separator too. */
function fileName(subjectId: string): string {
  return subjectId.replace(/[^A-Za-z0-9._-]+/g, '_').slice(0, 64);
}

function saveFile(content: Blob, name: string): void {
  const url = URL.createObjectURL(content);
  const link = document.createElement('a');

  link.href = url;
  link.download = name;
  link.click();
  URL.revokeObjectURL(url);
}
