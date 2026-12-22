/**
 * The run's own records that become cards in a transcript: citations, hosted
 * content, the context breakdown, tool progress and the three answer notices.
 *
 * One reader for both paths: `foldRunEvents` reads them from
 * `GET /api/runs/{id}/events`, and the playground reads the very same events from
 * the `custom` frames of the live run stream.
 */
export const SIGNAL = {
  citation: 'tracon.citation',
  content: 'tracon.content',
  context: 'tracon.context',
  progress: 'tracon.tool.progress',
  truncated: 'tracon.output.truncated',
  filtered: 'tracon.output.filtered',
  quota: 'tracon.quota.threshold',
} as const;

/** What one source of messages added to the model's first request. */
export interface ContextSource {
  type: string;
  id: string | null;
  count: number;
}

/** The last progress an MCP server reported about a running tool call. */
export interface ToolProgress {
  progress: number;
  total: number | null;
  message: string | null;
}

/** The hosted tools a content event or a live content block can name. */
export type HostedTool = 'web_search' | 'code_interpreter' | 'image_generation' | 'mcp_server' | 'file_search';

const HOSTED_TOOLS: readonly string[] = ['web_search', 'code_interpreter', 'image_generation', 'mcp_server', 'file_search'];

export function isHostedTool(value: unknown): value is HostedTool {
  return typeof value === 'string' && HOSTED_TOOLS.includes(value);
}

/**
 * The JSON payload of a signal, or `null` when the run recorded none (payload
 * recording off) or it cannot be read.
 */
export function readPayload(payload: string | null | undefined): Record<string, unknown> | null {
  if (typeof payload !== 'string') {
    return null;
  }

  try {
    const value: unknown = JSON.parse(payload);

    return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as Record<string, unknown>) : null;
  } catch {
    return null;
  }
}

export function text(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null;
}

export function finite(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

export function progressOf(payload: Record<string, unknown> | null): ToolProgress | null {
  const progress = finite(payload?.['progress']);

  if (progress === null) {
    return null;
  }

  return { progress, total: finite(payload?.['total']), message: text(payload?.['message']) };
}

export function contextSources(payload: Record<string, unknown> | null): ContextSource[] {
  const sources = payload?.['sources'];

  if (!Array.isArray(sources)) {
    return [];
  }

  return sources.flatMap((source: unknown) => {
    const entry = (typeof source === 'object' && source !== null ? source : {}) as Record<string, unknown>;
    const type = text(entry['type']);
    const count = finite(entry['count']);

    return type === null || count === null ? [] : [{ type, id: text(entry['id']), count }];
  });
}

/**
 * The text of the code a hosted code interpreter ran, from the content blocks of
 * its call: a text block, or a `data:` block of a text media type (the OpenAI
 * adapter sends Python code that way, one piece per streamed delta).
 */
export function codeOf(inputs: unknown): string {
  if (!Array.isArray(inputs)) {
    return '';
  }

  return inputs
    .map((input: unknown) => {
      const block = (typeof input === 'object' && input !== null ? input : {}) as Record<string, unknown>;

      return typeof block['text'] === 'string' ? block['text'] : decodeTextData(block['uri']);
    })
    .join('');
}

function decodeTextData(uri: unknown): string {
  if (typeof uri !== 'string') {
    return '';
  }

  const match = /^data:text\/[^;,]*;base64,(.*)$/s.exec(uri);

  if (match === null) {
    return '';
  }

  try {
    const bytes = Uint8Array.from(atob(match[1] ?? ''), (character) => character.charCodeAt(0));

    return new TextDecoder().decode(bytes);
  } catch {
    return '';
  }
}
