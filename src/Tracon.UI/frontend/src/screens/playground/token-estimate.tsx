import { useEffect, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { client, unwrap } from '../../lib/api';
import type { ContextWindowEstimate } from '../../lib/server-types';
import { count } from '../../lib/format';
import { useT } from '../../lib/i18n';
import { cx } from '../../components/ui';

/** A message this short is nowhere near any model's window: no request is made for it. */
const LONG_MESSAGE = 2_000;

/** How long the composer must be still before the estimate is asked for. */
const PAUSE_MS = 1_000;

/**
 * The token count the server estimates for a long message, under the composer.
 *
 * The count is an estimate, of the message alone: the history and the instructions are not in it. The estimate calls no
 * model provider. A new keystroke drops the request in flight, and an answer for an older text is never shown.
 */
export function TokenEstimate({
  agent,
  message,
  parameters,
}: {
  agent: string;
  message: string;
  /** The parameter values of the agent's schema; `undefined` when it declares none. */
  parameters: Record<string, string> | undefined;
}): ReactNode {
  const t = useT();
  const long = message.length > LONG_MESSAGE;
  const input = long ? JSON.stringify({ message, parameters }) : null;
  const [settled, setSettled] = useState<string | null>(null);

  useEffect(() => {
    if (input === null) {
      return;
    }

    const timer = setTimeout(() => setSettled(input), PAUSE_MS);

    return () => clearTimeout(timer);
  }, [input]);

  const asked = input !== null && input === settled && agent.length > 0 ? input : null;
  const estimate = useQuery({
    queryKey: ['token-estimate', agent, asked],
    queryFn: ({ signal }) =>
      unwrap(
        client.POST('/api/agents/{name}/estimate', {
          params: { path: { name: agent } },
          body: JSON.parse(asked ?? '{}') as { message: string; parameters?: Record<string, string> },
          signal,
        }),
      ) as Promise<ContextWindowEstimate>,
    enabled: asked !== null,
    retry: false,
    gcTime: 0,
  });

  if (asked === null || estimate.isPending) {
    return null;
  }

  const data = estimate.data;

  return (
    <p
      aria-live="polite"
      data-testid="token-estimate"
      className={cx('text-xs', data?.wouldBeRejected === true ? 'text-warn' : 'text-subtle')}
    >
      {data === undefined
        ? t('playground.estimate.unavailable', { reason: estimate.error?.message ?? '' })
        : data.allowedPromptTokens == null
          ? t('playground.estimate.tokens', { tokens: count(data.promptTokens) })
          : t(data.wouldBeRejected ? 'playground.estimate.over' : 'playground.estimate.within', {
              tokens: count(data.promptTokens),
              allowed: count(data.allowedPromptTokens),
            })}
    </p>
  );
}
