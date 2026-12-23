import { useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { client, unwrap, unwrapAs } from '../lib/api';
import type { AttachmentDescriptor } from '../lib/server-types';
import { absoluteTime, bytes, relativeTime } from '../lib/format';
import { useT } from '../lib/i18n';
import { ConfirmDialog } from '../components/confirm-dialog';
import { Button, Empty, ErrorNote, Loading, Mono, Pager, Panel, Table, Td, Th } from '../components/ui';

const PAGE_SIZE = 50;

/**
 * The files attached to a session.
 *
 * A download fetches the bytes with the bearer token and the target tenant header and wraps them in an object URL: a
 * plain link to the endpoint would carry neither. A delete removes the bytes at once, so it is confirmed first.
 */
export function SessionAttachmentsTab({
  sessionId,
  canOperate,
}: {
  sessionId: string;
  canOperate: boolean;
}): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const [page, setPage] = useState(0);
  const [deleting, setDeleting] = useState<AttachmentDescriptor | null>(null);
  const [downloading, setDownloading] = useState<string | null>(null);
  const [downloadError, setDownloadError] = useState<{ id: string; error: unknown } | null>(null);

  const attachments = useQuery({
    queryKey: ['session', sessionId, 'attachments', page],
    queryFn: () =>
      unwrapAs<AttachmentDescriptor[]>()(
        client.GET('/api/attachments', {
          params: { query: { sessionId, skip: page * PAGE_SIZE, take: PAGE_SIZE } },
        }),
      ),
  });

  const remove = useMutation({
    mutationFn: (id: string) => unwrap(client.DELETE('/api/attachments/{id}', { params: { path: { id } } })),
    onSuccess: async () => {
      setDeleting(null);
      await queryClient.invalidateQueries({ queryKey: ['session', sessionId, 'attachments'] });
    },
  });

  const download = async (attachment: AttachmentDescriptor): Promise<void> => {
    setDownloadError(null);
    setDownloading(attachment.id);

    try {
      const blob = await unwrapAs<Blob>()(
        client.GET('/api/attachments/{id}', { params: { path: { id: attachment.id } }, parseAs: 'blob' }),
      );
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = attachment.fileName;
      document.body.appendChild(anchor);
      anchor.click();
      anchor.remove();
      URL.revokeObjectURL(url);
    } catch (error) {
      setDownloadError({ id: attachment.id, error });
    } finally {
      setDownloading(null);
    }
  };

  if (attachments.isPending) {
    return (
      <Panel>
        <Loading rows={4} />
      </Panel>
    );
  }

  if (attachments.isError) {
    return (
      <Panel>
        <div className="p-4">
          <ErrorNote error={attachments.error} onRetry={() => void attachments.refetch()} />
        </div>
      </Panel>
    );
  }

  const rows = attachments.data;

  return (
    <Panel>
      {rows.length === 0 && page === 0 ? (
        <Empty title={t('sessionDetail.attachments.emptyTitle')}>{t('sessionDetail.attachments.emptyBody')}</Empty>
      ) : (
        <Table label={t('sessionDetail.attachments')}>
          <thead>
            <tr>
              <Th>{t('sessionDetail.attachments.file')}</Th>
              <Th>{t('sessionDetail.attachments.type')}</Th>
              <Th className="text-right">{t('sessionDetail.attachments.size')}</Th>
              <Th>{t('sessionDetail.attachments.uploaded')}</Th>
              <Th />
            </tr>
          </thead>
          <tbody>
            {rows.map((attachment) => (
              <tr key={attachment.id} className="focus-within:bg-raised hover:bg-raised">
                <Td className="max-w-xs truncate" title={attachment.fileName}>
                  {attachment.fileName}
                  {downloadError?.id === attachment.id && (
                    <div className="mt-1 whitespace-normal">
                      <ErrorNote error={downloadError.error} onRetry={() => void download(attachment)} />
                    </div>
                  )}
                </Td>
                <Td>
                  <Mono className="text-xs text-muted">{attachment.mediaType}</Mono>
                </Td>
                <Td className="text-right font-mono text-id text-muted">{bytes(attachment.byteSize)}</Td>
                <Td className="text-muted" title={absoluteTime(attachment.createdAt)}>
                  {relativeTime(attachment.createdAt)}
                </Td>
                <Td className="text-right">
                  <div className="flex justify-end gap-1.5">
                    <Button
                      tone="ghost"
                      busy={downloading === attachment.id}
                      ariaLabel={t('sessionDetail.attachments.download', { name: attachment.fileName })}
                      onClick={() => void download(attachment)}
                    >
                      {t('sessionDetail.workspace.download')}
                    </Button>
                    {canOperate && (
                      <Button
                        tone="danger"
                        ariaLabel={t('sessionDetail.attachments.delete', { name: attachment.fileName })}
                        onClick={() => {
                          remove.reset();
                          setDeleting(attachment);
                        }}
                      >
                        {t('common.delete')}
                      </Button>
                    )}
                  </div>
                </Td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
      <Pager page={page} size={rows.length} pageSize={PAGE_SIZE} onChange={setPage} />

      <ConfirmDialog
        open={deleting !== null}
        onClose={() => setDeleting(null)}
        onConfirm={() => deleting !== null && remove.mutate(deleting.id)}
        title={t('sessionDetail.attachments.deleteTitle', { name: deleting?.fileName ?? '' })}
        consequence={t('sessionDetail.attachments.deleteEffect')}
        confirmLabel={t('common.delete')}
        busy={remove.isPending}
        error={remove.error}
      />
    </Panel>
  );
}
