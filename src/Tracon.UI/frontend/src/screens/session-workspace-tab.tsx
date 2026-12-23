import { Fragment, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { client, unwrap, unwrapAs } from '../lib/api';
import type { SessionWorkspaceFile, SessionWorkspaceResponse } from '../lib/server-types';
import { absoluteTime, bytes, relativeTime } from '../lib/format';
import { useT } from '../lib/i18n';
import {
  Button,
  CodeBlock,
  Empty,
  ErrorNote,
  Loading,
  Mono,
  Pager,
  Panel,
  Stat,
  Table,
  Td,
  Th,
} from '../components/ui';

/** The page size of the file list; the server's own default. */
const PAGE_SIZE = 100;

type Selected = Pick<SessionWorkspaceFile, 'agent' | 'path'>;

/** Reads one file of the workspace, as text or as bytes for a download. */
function readFile<T extends 'text' | 'blob'>(sessionId: string, file: Selected, parseAs: T) {
  return unwrap(
    client.GET('/api/sessions/{sessionId}/workspace/file', {
      params: { path: { sessionId }, query: { agent: file.agent, path: file.path } },
      parseAs,
    }),
  );
}

/**
 * The files the agents of a session wrote with their file tools, the quota they use, and the text of one of them.
 *
 * 🚨 The text is model output and may hold HTML or a script: it is drawn as text in a `<pre>` (React escapes it), never
 * through `dangerouslySetInnerHTML`, a Markdown renderer or `JsonView`. A download fetches the bytes with the bearer
 * token and the target tenant header and wraps them in an object URL: a plain link would carry neither.
 */
export function SessionWorkspaceTab({ sessionId }: { sessionId: string }): ReactNode {
  const t = useT();
  const [page, setPage] = useState(0);
  const [selected, setSelected] = useState<Selected | null>(null);

  const workspace = useQuery({
    queryKey: ['session', sessionId, 'workspace', page],
    queryFn: () =>
      unwrapAs<SessionWorkspaceResponse>()(
        client.GET('/api/sessions/{sessionId}/workspace', {
          params: { path: { sessionId }, query: { skip: page * PAGE_SIZE, take: PAGE_SIZE } },
        }),
      ),
  });

  if (workspace.isPending) {
    return (
      <Panel>
        <Loading rows={6} />
      </Panel>
    );
  }

  if (workspace.isError) {
    return (
      <Panel>
        <div className="p-4">
          <ErrorNote error={workspace.error} onRetry={() => void workspace.refetch()} />
        </div>
      </Panel>
    );
  }

  const { files, totalFiles, usage } = workspace.data;

  return (
    <div className="flex flex-col gap-4">
      <div className="grid grid-cols-1 gap-2 sm:grid-cols-3">
        <Stat
          label={t('sessionDetail.workspace.sessionUsage')}
          value={bytes(usage.sessionBytes)}
          hint={t('sessionDetail.workspace.usageOf', {
            limit: bytes(usage.maxSessionBytes),
            files: usage.sessionFiles,
          })}
        />
        <Stat
          label={t('sessionDetail.workspace.tenantUsage')}
          value={usage.tenantBytes === null ? '—' : bytes(usage.tenantBytes)}
          hint={
            usage.tenantBytes === null
              ? t('sessionDetail.workspace.tenantHidden')
              : t('sessionDetail.workspace.limit', { limit: bytes(usage.maxTenantBytes) })
          }
        />
        <Stat
          label={t('sessionDetail.workspace.fileLimit')}
          value={bytes(usage.maxFileBytes)}
          hint={t('sessionDetail.workspace.fileLimitHint')}
        />
      </div>

      <Panel>
        {totalFiles === 0 ? (
          <Empty title={t('sessionDetail.workspace.empty.title')}>{t('sessionDetail.workspace.empty.body')}</Empty>
        ) : (
          <>
            <Table label={t('sessionDetail.workspace')}>
              <thead>
                <tr>
                  <Th>{t('sessionDetail.workspace.path')}</Th>
                  <Th className="text-right">{t('sessionDetail.workspace.size')}</Th>
                  <Th>{t('common.updated')}</Th>
                </tr>
              </thead>
              <tbody>
                {groupByAgent(files).map(([agent, agentFiles]) => (
                  <Fragment key={agent}>
                    <tr>
                      <Td className="bg-raised text-sm font-medium">
                        {t('common.agent')} <Mono>{agent}</Mono>
                      </Td>
                      <Td className="bg-raised" />
                      <Td className="bg-raised" />
                    </tr>
                    {agentFiles.map((file) => (
                      <tr key={`${file.agent}/${file.path}`}>
                        <Td className="min-w-0">
                          <Button
                            tone="ghost"
                            onClick={() => setSelected({ agent: file.agent, path: file.path })}
                            testId="workspace-file"
                          >
                            <span className="font-mono text-id">{file.path}</span>
                          </Button>
                        </Td>
                        <Td className="text-right font-mono text-sm">{bytes(file.bytes)}</Td>
                        <Td className="text-sm text-muted" title={absoluteTime(file.updatedAt)}>
                          {file.updatedAt == null ? '—' : relativeTime(file.updatedAt)}
                        </Td>
                      </tr>
                    ))}
                  </Fragment>
                ))}
              </tbody>
            </Table>
            {/* `Pager` reads a full page as "there is a next one"; the total says when a full page is the last. */}
            <Pager
              page={page}
              size={page * PAGE_SIZE + files.length < totalFiles ? PAGE_SIZE : Math.min(files.length, PAGE_SIZE - 1)}
              pageSize={PAGE_SIZE}
              onChange={setPage}
            />
          </>
        )}
      </Panel>

      {selected !== null && (
        <WorkspaceFileView key={`${selected.agent}/${selected.path}`} sessionId={sessionId} file={selected} onClose={() => setSelected(null)} />
      )}
    </div>
  );
}

function WorkspaceFileView({
  sessionId,
  file,
  onClose,
}: {
  sessionId: string;
  file: Selected;
  onClose: () => void;
}): ReactNode {
  const t = useT();
  const [downloadError, setDownloadError] = useState<unknown>(null);

  const content = useQuery({
    queryKey: ['session', sessionId, 'workspace-file', file.agent, file.path],
    queryFn: () => readFile(sessionId, file, 'text') as Promise<string>,
  });

  const download = async (): Promise<void> => {
    setDownloadError(null);

    try {
      const blob = (await readFile(sessionId, file, 'blob')) as Blob;
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = file.path.slice(file.path.lastIndexOf('/') + 1);
      document.body.appendChild(anchor);
      anchor.click();
      anchor.remove();
      URL.revokeObjectURL(url);
    } catch (error) {
      setDownloadError(error);
    }
  };

  return (
    <Panel
      title={`${file.agent}/${file.path}`}
      actions={
        <>
          <Button onClick={() => void download()} testId="workspace-download">
            {t('sessionDetail.workspace.download')}
          </Button>
          <Button tone="ghost" onClick={onClose}>
            {t('common.close')}
          </Button>
        </>
      }
    >
      <div className="flex flex-col gap-3 p-4">
        {downloadError !== null && <ErrorNote error={downloadError} />}
        {content.isPending ? (
          <Loading rows={4} />
        ) : content.isError ? (
          <ErrorNote error={content.error} onRetry={() => void content.refetch()} />
        ) : (
          <CodeBlock code={content.data} maxHeight="max-h-[40rem]" />
        )}
      </div>
    </Panel>
  );
}

/** Groups a page of files by agent, in the order the server sent them (agent, then path). */
function groupByAgent(files: SessionWorkspaceFile[]): [string, SessionWorkspaceFile[]][] {
  const groups = new Map<string, SessionWorkspaceFile[]>();

  for (const file of files) {
    const group = groups.get(file.agent);

    if (group === undefined) {
      groups.set(file.agent, [file]);
    } else {
      group.push(file);
    }
  }

  return [...groups];
}
