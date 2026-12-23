import { useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { RunInjectionResponse } from '@tracon/client';
import { client, TraconError, unwrapAs } from '../lib/api';
import { formatDateTime, useT } from '../lib/i18n';
import { Badge, Button, Panel, TextArea } from './ui';
import type { StatusTone } from './status-dot';

function statusTone(status: string): StatusTone {
  switch (status) {
    case 'delivered':
      return 'success';
    case 'pending':
      return 'accent';
    case 'expired':
      return 'warn';
    default:
      return 'neutral';
  }
}

function conflictMessage(t: ReturnType<typeof useT>, error: unknown): string {
  if (error instanceof TraconError && error.status === 409) {
    const title = error.title.toLowerCase();

    if (title.includes('queue is full')) {
      return t('runDetail.inject.queueFull');
    }

    if (title.includes('not enabled')) {
      return t('runDetail.inject.notEnabled');
    }

    if (title.includes('not running')) {
      return t('runDetail.inject.notRunning');
    }

    return error.detail ?? error.title;
  }

  return error instanceof Error ? error.message : String(error);
}

function statusLabel(t: ReturnType<typeof useT>, status: string): string {
  switch (status) {
    case 'pending':
      return t('runDetail.inject.status.pending');
    case 'delivered':
      return t('runDetail.inject.status.delivered');
    case 'expired':
      return t('runDetail.inject.status.expired');
    default:
      return status;
  }
}

/**
 * Steering message panel on the run detail screen.
 *
 * Lists all injections recorded for the run (pending, delivered, expired) and
 * shows the input box only while the run is active and its agent definition
 * enables message injection.
 */
export function RunInjectionBox({
  runId,
  active,
  canInject,
}: {
  runId: string;
  active: boolean;
  canInject: boolean;
}): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const [text, setText] = useState('');

  const injections = useQuery({
    queryKey: ['run-injections', runId],
    queryFn: async () =>
      await unwrapAs<RunInjectionResponse[]>()(
        client.GET('/api/runs/{runId}/injections', {
          params: { path: { runId } },
        }),
      ),
    refetchInterval: active ? 2000 : false,
  });

  const submit = useMutation({
    mutationFn: async (message: string) =>
      await unwrapAs<RunInjectionResponse>()(
        client.POST('/api/runs/{runId}/inject', {
          params: { path: { runId } },
          body: { text: message },
        }),
      ),
    onSuccess: () => {
      setText('');
      void queryClient.invalidateQueries({ queryKey: ['run-injections', runId] });
    },
  });

  const items = injections.data ?? [];

  if (!canInject && items.length === 0 && !injections.isError) {
    return null;
  }

  return (
    <div className="mb-4">
      <Panel title={t('runDetail.inject.title')}>
        <div className="p-4">
          {canInject && (
            <form
              className="flex flex-col gap-2"
              onSubmit={(event) => {
                event.preventDefault();
                const trimmed = text.trim();

                if (trimmed.length === 0 || submit.isPending) {
                  return;
                }

                submit.mutate(trimmed);
              }}
            >
              <TextArea
                rows={2}
                data-testid="run-injection-input"
                placeholder={t('runDetail.inject.placeholder')}
                value={text}
                onChange={(event) => setText(event.target.value)}
              />
              <div className="flex items-center justify-between gap-2">
                <span className="text-xs text-muted">{t('runDetail.inject.hint')}</span>
                <Button
                  type="submit"
                  tone="primary"
                  busy={submit.isPending}
                  disabled={text.trim().length === 0}
                  testId="run-injection-submit"
                >
                  {t('runDetail.inject.send')}
                </Button>
              </div>
              {submit.isError && (
                <p className="text-xs text-danger" role="alert" data-testid="run-injection-error">
                  {conflictMessage(t, submit.error)}
                </p>
              )}
            </form>
          )}

          {injections.isError && (
            <p className={canInject ? 'mt-3 text-xs text-danger' : 'text-xs text-danger'} role="alert" data-testid="run-injection-list-error">
              {conflictMessage(t, injections.error)}
            </p>
          )}

          {items.length > 0 && (
            <ul
              className={canInject ? 'mt-4 space-y-2 border-t border-line pt-3' : 'space-y-2'}
              data-testid="run-injection-list"
            >
              {items.map((item) => (
                <li
                  key={item.id}
                  className="flex flex-wrap items-center justify-between gap-2 text-sm"
                >
                  <div className="flex items-center gap-2">
                    <Badge tone={statusTone(item.status)}>
                      {statusLabel(t, item.status)}
                    </Badge>
                    <span className="text-xs text-muted">
                      {formatDateTime(new Date(item.createdAt))}
                    </span>
                    {item.userId != null && (
                      <span className="text-xs text-subtle">{item.userId}</span>
                    )}
                  </div>
                  {item.deliveredAt != null && (
                    <span className="text-xs text-muted">
                      {t('runDetail.inject.deliveredAt', { time: formatDateTime(new Date(item.deliveredAt)) })}
                    </span>
                  )}
                </li>
              ))}
            </ul>
          )}
        </div>
      </Panel>
    </div>
  );
}
