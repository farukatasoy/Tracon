import { useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { client, unwrap } from '../lib/api';
import type { AgentFileMemoryResponse } from '../lib/server-types';
import { absoluteTime, bytes, relativeTime } from '../lib/format';
import { useT } from '../lib/i18n';
import { ConfirmDialog } from '../components/confirm-dialog';
import { TrashIcon } from '../components/icons';
import { Tooltip } from '../components/tooltip';
import { Button, Empty, ErrorNote, Loading, Mono, Pager, Panel, Table, Td, Th } from '../components/ui';

/** The page size of the file list; the server's own default. */
const PAGE_SIZE = 100;

/**
 * The file memory of one agent: what every session and user of the agent shares, listed, and erased as a whole.
 *
 * 🚨 Only for an administrator: the content comes from many users' conversations. There is no delete of one file,
 * because the memory index the framework keeps would go on naming it.
 */
export function AgentFileMemoryPanel({ name }: { name: string }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const [page, setPage] = useState(0);
  const [confirming, setConfirming] = useState(false);

  const memory = useQuery({
    queryKey: ['agent-file-memory', name, page],
    queryFn: () =>
      unwrap(
        client.GET('/api/agents/{name}/file-memory', {
          params: { path: { name }, query: { skip: page * PAGE_SIZE, take: PAGE_SIZE } },
        }),
      ) as Promise<AgentFileMemoryResponse>,
  });

  const erase = useMutation({
    mutationFn: () => unwrap(client.DELETE('/api/agents/{name}/file-memory', { params: { path: { name } } })),
    onSuccess: async () => {
      setConfirming(false);
      setPage(0);
      await queryClient.invalidateQueries({ queryKey: ['agent-file-memory', name] });
    },
  });

  const totalFiles = memory.data?.totalFiles ?? 0;
  const effect = t('agentDetail.fileMemory.eraseEffect', { files: totalFiles });

  return (
    <Panel
      title={t('agentDetail.fileMemory')}
      actions={
        totalFiles > 0 ? (
          <Tooltip text={effect}>
            <Button tone="danger" busy={erase.isPending} testId="file-memory-erase" onClick={() => setConfirming(true)}>
              <TrashIcon className="size-3.5" />
              {t('agentDetail.fileMemory.erase')}
            </Button>
          </Tooltip>
        ) : undefined
      }
    >
      <p className="px-4 py-2 text-sm text-muted">{t('agentDetail.fileMemory.shared')}</p>

      {memory.isPending ? (
        <Loading rows={3} />
      ) : memory.isError ? (
        <div className="p-4">
          <ErrorNote error={memory.error} onRetry={() => void memory.refetch()} />
        </div>
      ) : totalFiles === 0 ? (
        <Empty title={t('agentDetail.fileMemory.empty.title')}>{t('agentDetail.fileMemory.empty.body')}</Empty>
      ) : (
        <>
          <Table label={t('agentDetail.fileMemory')}>
            <thead>
              <tr>
                <Th>{t('agentDetail.fileMemory.path')}</Th>
                <Th className="text-right">{t('agentDetail.fileMemory.size')}</Th>
                <Th>{t('common.updated')}</Th>
              </tr>
            </thead>
            <tbody>
              {memory.data.files.map((file) => (
                <tr key={file.path} data-testid="file-memory-file">
                  <Td className="min-w-0 break-all">
                    <Mono>{file.path}</Mono>
                  </Td>
                  <Td className="text-right font-mono text-sm">{bytes(file.bytes)}</Td>
                  <Td className="text-sm text-muted" title={absoluteTime(file.updatedAt)}>
                    {file.updatedAt == null ? '—' : relativeTime(file.updatedAt)}
                  </Td>
                </tr>
              ))}
            </tbody>
          </Table>
          <p className="px-4 py-2 text-sm text-subtle" data-testid="file-memory-total">
            {t('agentDetail.fileMemory.total', { files: totalFiles, size: bytes(memory.data.totalBytes) })}
          </p>
          {/* `Pager` reads a full page as "there is a next one"; the total says when a full page is the last. */}
          <Pager
            page={page}
            size={
              page * PAGE_SIZE + memory.data.files.length < totalFiles
                ? PAGE_SIZE
                : Math.min(memory.data.files.length, PAGE_SIZE - 1)
            }
            pageSize={PAGE_SIZE}
            onChange={setPage}
          />
        </>
      )}

      <ConfirmDialog
        open={confirming}
        onClose={() => setConfirming(false)}
        onConfirm={() => erase.mutate()}
        title={t('agentDetail.fileMemory.eraseTitle', { name })}
        consequence={effect}
        confirmLabel={t('agentDetail.fileMemory.erase')}
        busy={erase.isPending}
        error={erase.error}
        testId="confirm-erase-file-memory"
      />
    </Panel>
  );
}
