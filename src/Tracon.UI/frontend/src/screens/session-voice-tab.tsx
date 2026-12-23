import { useState, type ReactNode } from 'react';
import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { client, unwrap } from '../lib/api';
import type { VoiceSessionRecord } from '../lib/server-types';
import { absoluteTime, count, duration, relativeTime } from '../lib/format';
import { useT } from '../lib/i18n';
import { Badge, ErrorNote, Loading, Pager, Panel, Table, Td, Th } from '../components/ui';

const PAGE_SIZE = 50;

/**
 * The voice connections of a session, one page of them.
 *
 * The screen reads the first page to decide whether to draw the tab, and the tab reads the same key: opening it asks the
 * server nothing more. A host without the voice layer answers with an empty list, so the tab is not drawn there.
 */
export function useSessionVoice(sessionId: string, page: number): UseQueryResult<VoiceSessionRecord[]> {
  return useQuery({
    queryKey: ['session', sessionId, 'voice', page],
    queryFn: () =>
      unwrap(
        client.GET('/api/voice/sessions', {
          params: { query: { sessionId, skip: page * PAGE_SIZE, take: PAGE_SIZE } },
        }),
      ) as Promise<VoiceSessionRecord[]>,
  });
}

/** The records of a session's voice connections. They hold no audio: only duration, turns and metering. */
export function SessionVoiceTab({ sessionId }: { sessionId: string }): ReactNode {
  const t = useT();
  const [page, setPage] = useState(0);
  const voice = useSessionVoice(sessionId, page);

  if (voice.isPending) {
    return (
      <Panel>
        <Loading rows={4} />
      </Panel>
    );
  }

  if (voice.isError) {
    return (
      <Panel>
        <div className="p-4">
          <ErrorNote error={voice.error} onRetry={() => void voice.refetch()} />
        </div>
      </Panel>
    );
  }

  const rows = voice.data;

  return (
    <Panel>
      <Table label={t('sessionDetail.voice')}>
        <thead>
          <tr>
            <Th>{t('common.agent')}</Th>
            <Th>{t('common.started')}</Th>
            <Th className="text-right">{t('sessionDetail.voice.duration')}</Th>
            <Th className="text-right">{t('sessionDetail.voice.turns')}</Th>
            <Th className="text-right">{t('sessionDetail.voice.heard')}</Th>
            <Th className="text-right">{t('sessionDetail.voice.spoken')}</Th>
            <Th>{t('sessionDetail.voice.ended')}</Th>
          </tr>
        </thead>
        <tbody>
          {rows.map((record) => (
            <tr key={record.id} className="focus-within:bg-raised hover:bg-raised">
              <Td>{record.agentName}</Td>
              <Td className="text-muted" title={absoluteTime(record.startedAt)}>
                {relativeTime(record.startedAt)}
              </Td>
              <Td className="text-right font-mono text-id text-muted">
                {duration(record.startedAt, record.endedAt)}
              </Td>
              <Td className="text-right font-mono text-id">
                <span>{count(record.turns)}</span>
                {Number(record.failedTurns ?? 0) > 0 && (
                  <span className="ml-2 text-danger">
                    {t('sessionDetail.voice.failedTurns', { count: count(Number(record.failedTurns)) })}
                  </span>
                )}
              </Td>
              <Td className="text-right font-mono text-id text-muted">
                {record.inputSeconds == null ? '—' : `${count(record.inputSeconds)}s`}
              </Td>
              <Td className="text-right font-mono text-id text-muted">{count(record.outputChars)}</Td>
              <Td>
                {record.endedAt == null ? (
                  <Badge tone="info">{t('sessionDetail.voice.open')}</Badge>
                ) : (
                  <Badge>{record.endReason ?? '—'}</Badge>
                )}
              </Td>
            </tr>
          ))}
        </tbody>
      </Table>
      <Pager page={page} size={rows.length} pageSize={PAGE_SIZE} onChange={setPage} />
      <p className="border-t border-line px-4 py-2.5 text-xs text-subtle">{t('sessionDetail.voice.notice')}</p>
    </Panel>
  );
}
