import type { ReactNode } from 'react';
import { count, prettyJson } from '../lib/format';
import { usePlural, useT, type MessageKey } from '../lib/i18n';
import { safeUrl } from '../lib/safe-url';
import type { ContextSource, HostedTool, ToolProgress } from '../lib/signals';
import { finite, stepName, text } from '../lib/signals';
import type { TranscriptItem } from '../lib/transcript';
import { Badge, CodeBlock, cx, Surface } from './ui';
import { CheckIcon } from './icons';

/**
 * Cards for the run's own records: a cited source, a hosted tool the provider ran, the context breakdown of the
 * first model request, and the notices about the answer. All of it comes from a model, a tool or a remote server,
 * so it is shown as text; only a citation's address becomes a link, and only when `safeUrl` accepts it.
 */
export function CitationCard({ item }: { item: Extract<TranscriptItem, { kind: 'citation' }> }): ReactNode {
  const t = useT();
  const link = safeUrl(item.url);

  return (
    <Surface testId="citation-card" tone="panel" className="px-3 py-2">
      <div className="flex flex-wrap items-baseline gap-x-2 gap-y-1">
        <Badge>{t('transcript.citation')}</Badge>
        {link === null ? (
          <span className="text-sm font-medium break-all">{item.title ?? item.url ?? item.summary}</span>
        ) : (
          <a
            href={link.href}
            target="_blank"
            rel="noopener noreferrer"
            referrerPolicy="no-referrer"
            className="text-sm font-medium break-all text-accent underline"
          >
            {item.title ?? link.href}
          </a>
        )}
        {/* The host, visible next to a title the source chose. */}
        {link !== null && (
          <span data-testid="citation-host" className="font-mono text-2xs text-subtle">
            {link.host}
          </span>
        )}
      </div>
      {link === null && item.url !== null && item.title !== null && (
        <p className="mt-1 font-mono text-2xs break-all text-subtle">{item.url}</p>
      )}
      {item.snippet !== null && <p className="mt-1 text-sm whitespace-pre-wrap text-muted">{item.snippet}</p>}
      {item.toolName !== null && <p className="mt-1 font-mono text-2xs text-subtle">{item.toolName}</p>}
      {item.payloadOff && <PayloadOff />}
    </Surface>
  );
}

const HOSTED_LABEL: Record<HostedTool, MessageKey> = {
  web_search: 'transcript.hostedWebSearch',
  code_interpreter: 'transcript.hostedCodeInterpreter',
  image_generation: 'transcript.hostedImageGeneration',
  mcp_server: 'transcript.hostedMcpServer',
  file_search: 'transcript.hostedFileSearch',
};

export function HostedCard({ item }: { item: Extract<TranscriptItem, { kind: 'hosted' }> }): ReactNode {
  const t = useT();
  const empty = item.queries.length === 0 && item.code.length === 0 && item.args === null;

  return (
    <Surface testId="hosted-card" tone="panel" className="px-3 py-2">
      <div className="flex flex-wrap items-center gap-2">
        <Badge tone="info">{item.tool === null ? t('transcript.hostedTool') : t(HOSTED_LABEL[item.tool])}</Badge>
        {item.name !== null && <span className="font-mono text-sm font-medium">{item.name}</span>}
        {item.done && (
          <Badge tone="success">
            <CheckIcon className="size-3" />
            {t('transcript.done')}
          </Badge>
        )}
      </div>

      {item.queries.length > 0 && (
        <ul className="mt-1.5 flex flex-col gap-0.5">
          {item.queries.map((query, index) => (
            <li key={index} className="text-sm break-words text-muted">
              {query}
            </li>
          ))}
        </ul>
      )}
      {item.code.length > 0 && <CodeBlock code={item.code} maxHeight="max-h-64" className="mt-1.5" />}
      {item.args !== null && <CodeBlock code={prettyJson(item.args)} maxHeight="max-h-64" className="mt-1.5" />}
      {empty && item.payloadOff && (
        <>
          <p className="mt-1 text-sm text-muted">{item.summary}</p>
          <PayloadOff />
        </>
      )}
    </Surface>
  );
}

const CONTEXT_SOURCE: Record<string, MessageKey> = {
  External: 'transcript.contextExternal',
  ChatHistory: 'transcript.contextHistory',
  AIContextProvider: 'transcript.contextProvider',
};

export function ContextNote({ item }: { item: Extract<TranscriptItem, { kind: 'context' }> }): ReactNode {
  const t = useT();
  const plural = usePlural();
  const total = item.sources.reduce((sum, source) => sum + source.count, 0);
  const label = (source: ContextSource): string => {
    const key = CONTEXT_SOURCE[source.type];
    const name = key === undefined ? source.type : t(key);

    return `${source.id === null ? name : `${name} (${source.id})`}: ${count(source.count)}`;
  };

  return (
    <div data-testid="context-note" className="rounded-md border border-line bg-accent-soft px-3 py-2 text-sm text-accent">
      {item.sources.length === 0
        ? item.summary
        : [plural('transcript.context', total), ...item.sources.map(label)].join(' · ')}
    </div>
  );
}

const NOTICE_LABEL = {
  truncated: 'transcript.noticeTruncated',
  contextWindow: 'transcript.noticeContextWindow',
  filtered: 'transcript.noticeFiltered',
  quota: 'transcript.noticeQuota',
  content: 'transcript.noticeContent',
} as const;

export function Notice({ item }: { item: Extract<TranscriptItem, { kind: 'notice' }> }): ReactNode {
  const t = useT();
  const error = item.notice === 'content' && item.payload?.['type'] === 'error';
  const step = text(item.payload?.['executorId']);
  const detail = step === null ? noticeDetail(item) : t('transcript.noticeStep', { step: stepName(step) });

  return (
    <div data-testid="transcript-notice" data-notice={item.notice} className="flex flex-wrap items-center gap-2 text-sm">
      <Badge tone={error ? 'danger' : item.notice === 'content' ? 'neutral' : 'warn'}>{t(NOTICE_LABEL[item.notice])}</Badge>
      {detail !== null && <span className={cx('break-words text-subtle', error && 'text-danger')}>{detail}</span>}
    </div>
  );
}

function noticeDetail(item: Extract<TranscriptItem, { kind: 'notice' }>): string | null {
  if (item.notice === 'content') {
    const message = text(item.payload?.['message']);

    return message === null ? item.summary : `${item.summary} · ${message}`;
  }

  if (item.notice === 'quota') {
    const metric = text(item.payload?.['metric']);
    const percent = finite(item.payload?.['thresholdPercent']);
    const used = finite(item.payload?.['used']);
    const limit = finite(item.payload?.['limit']);

    return metric === null || percent === null || used === null || limit === null
      ? null
      : `${metric} · ${percent}% · ${count(used)} / ${count(limit)}`;
  }

  return null;
}

/** A running tool call's progress: a bar when the server gave a total, and its last message or numbers. */
export function ToolProgressLine({ progress }: { progress: ToolProgress }): ReactNode {
  const t = useT();
  const total = progress.total !== null && progress.total > 0 ? progress.total : null;
  const current = total === null ? progress.progress : Math.min(progress.progress, total);
  const numbers = total === null ? count(progress.progress) : `${count(current)} / ${count(total)}`;

  return (
    <div data-testid="tool-progress" className="flex min-w-0 items-center gap-2 px-3 pb-2 text-xs text-subtle">
      {total !== null && (
        <span
          role="progressbar"
          aria-label={t('transcript.progress')}
          aria-valuemin={0}
          aria-valuemax={total}
          aria-valuenow={current}
          className="h-1.5 w-24 shrink-0 overflow-hidden rounded-full bg-line"
        >
          <span className="block h-full bg-accent" style={{ width: `${(current / total) * 100}%` }} />
        </span>
      )}
      <span className="truncate">{progress.message ?? numbers}</span>
    </div>
  );
}

function PayloadOff(): ReactNode {
  const t = useT();

  return <p className="mt-1 text-xs text-subtle">{t('transcript.payloadOff')}</p>;
}
