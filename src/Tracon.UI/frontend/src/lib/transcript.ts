import type { ChatMessage } from '@tracon/client';
import type { RunEvent } from './run-event';
import {
  codeOf,
  contextSources,
  HOSTED_TOOLS,
  isHostedTool,
  progressOf,
  readPayload,
  SIGNAL,
  text,
  type ContextSource,
  type HostedTool,
  type ToolProgress,
} from './signals';

/**
 * A loosely-typed view of one Microsoft.Extensions.AI content block.
 *
 * Deliberately NOT the generated `AiContent` union (`@tracon/client`):
 * MAF has renamed discriminators between releases, and `classify()` below
 * falls back to shape-sniffing so a rename does not silently blank the
 * transcript. Typing this strictly would fight that fallback, not support
 * it — the cast at each entry point (`foldMessages`, `foldUpdate`'s caller)
 * is the honest boundary between "the server's real contract" and "this
 * folder's deliberately defensive view of it".
 */
interface ChatContent {
  $type?: string;
  text?: string;
  name?: string;
  callId?: string;
  arguments?: Record<string, unknown> | null;
  result?: unknown;
  exception?: unknown;
  details?: {
    inputTokenCount?: number | null;
    outputTokenCount?: number | null;
    totalTokenCount?: number | null;
  };
  [key: string]: unknown;
}

/**
 * One rendered block of a conversation.
 *
 * Both live playground updates and recorded run events fold into this shape, so
 * a tool call looks the same whether it is streaming now or was replayed from
 * the database an hour later.
 */
export type TranscriptItem =
  | { kind: 'text'; id: string; text: string; speaker?: string }
  | { kind: 'reasoning'; id: string; text: string }
  | { kind: 'error'; id: string; message: string }
  /** Context compaction ran. Not an error — a visible note that history was rewritten. */
  | { kind: 'compaction'; id: string; message: string; detail: string | null }
  | {
      /**
       * A tool call waiting for the operator's decision.
       *
       * Microsoft Agent Framework raises this instead of running a tool marked
       * `RequiresApproval`. The run ends here; the decision is the input of the
       * next turn.
       */
      kind: 'approval';
      id: string;
      requestId: string;
      name: string;
      args: string | null;
      /**
       * `approved`/`rejected`: the operator's decision, or the one a recorded history holds. `answered`: the session
       * says the request no longer waits though the history holds no answer to it (a run applied the answer and its
       * caller left before the run ended), so the decision is not known. `null`: the request waits.
       */
      decided: 'approved' | 'rejected' | 'answered' | null;
      /**
       * The `IToolApprovalPresenter` result for this request, if any — arrives
       * separately from the `approvals` SSE frame, never
       * inline with the raw `ToolApprovalRequestContent`, so it starts `null`
       * and is filled in by `applyApprovalPresentations` once the frame lands.
       */
      entityType: string | null;
      entityId: string | null;
      entityName: string | null;
      message: string | null;
    }
  | {
      /**
       * A tool call an MCP server suspended to ask the user for input (elicitation).
       *
       * The run ended here, like it does for an approval: the answer is the input of
       * the next turn, and the tool call then runs again with it. The card exists only
       * on a live turn — the server announces the request in an `inputs` SSE frame
       * right before `done`, and a recorded run has no turn to answer on.
       */
      kind: 'input';
      id: string;
      requestId: string;
      toolName: string;
      serverName: string;
      message: string;
      fields: InputField[];
      answered: 'accepted' | 'declined' | 'cancelled' | null;
    }
  | {
      kind: 'tool';
      id: string;
      callId: string;
      name: string;
      args: string | null;
      result: string | null;
      error: string | null;
      state: 'running' | 'ok' | 'failed';
      /** The last progress the tool's server reported; absent when it reported none. */
      progress?: ToolProgress;
    }
  | {
      /** A source the model or a retrieval tool cited. */
      kind: 'citation';
      id: string;
      title: string | null;
      /** As recorded. Linked only when `safeUrl` accepts it. */
      url: string | null;
      snippet: string | null;
      toolName: string | null;
      /** The record's own summary, shown when the run recorded no payload. */
      summary: string;
      payloadOff: boolean;
    }
  | {
      /**
       * A tool the provider ran itself (web search, code interpreter): one card per call, whether it was read from the
       * record's `tracon.content` event, from the live `update` content, or both.
       */
      kind: 'hosted';
      id: string;
      callId: string | null;
      tool: HostedTool | null;
      /** The server tool's name, for a hosted MCP call. */
      name: string | null;
      /** Only on a live turn: the record holds no query, code or argument. */
      queries: string[];
      code: string;
      args: string | null;
      done: boolean;
      summary: string;
      payloadOff: boolean;
    }
  | {
      /** How many messages of the first model request came from each source. */
      kind: 'context';
      id: string;
      sources: ContextSource[];
      summary: string;
    }
  | {
      /** Something the run noticed about its own answer, or content no other card covers. */
      kind: 'notice';
      id: string;
      notice: 'truncated' | 'contextWindow' | 'filtered' | 'quota' | 'content';
      summary: string;
      payload: Record<string, unknown> | null;
    }
  | {
      /**
       * A harness loop iteration ended. A divider, not content: the
       * streaming reply carries every iteration, and nothing in the `update` frames
       * says where one ends.
       *
       * It exists only on a live turn, where the `loop.iteration-completed` frame
       * arrives between the last update of this iteration and the first of the next.
       */
      kind: 'iteration';
      id: string;
      iteration: number;
      outcome: LoopIterationOutcome;
      /** The criterion that asked for another iteration, or the one that failed to evaluate. */
      criterion: string | null;
    }
  | {
      /**
       * What a harness loop told the model after an iteration, so that it tries again. A note, not
       * the answer: the loop hands it to the model as a message of its own, between the iteration that
       * ended and the one that follows.
       *
       * It is told from the answer by the role `user` of its `update` on a live turn. A recorded run
       * keeps no role, so there it is the first message delta after an iteration that gave feedback
       * (`foldRunEvents`).
       */
      kind: 'feedback';
      id: string;
      text: string;
    };

/**
 * What the loop decided after an iteration. A criterion that failed to evaluate wins over the
 * ceiling, and the ceiling over a plain continuation — the order the server words its own text.
 */
export type LoopIterationOutcome = 'continued' | 'ceiling' | 'failed' | 'stopped';

/**
 * One field of a tool input request, read from the flat JSON schema the MCP
 * server sent.
 *
 * MCP elicitation schemas are flat on purpose: a string, a number, an integer, a
 * boolean, a single choice (`enum`, or `oneOf`/`anyOf` of `const`) or a multiple
 * choice (an array of those). Nothing nested ever reaches this type.
 */
export interface InputField {
  name: string;
  label: string;
  description: string | null;
  required: boolean;
  kind: 'string' | 'number' | 'integer' | 'boolean' | 'choice' | 'choices';
  /** The values a `choice` or `choices` field allows, with the text to show for each. */
  options: { value: string; label: string }[];
  minLength: number | null;
  maxLength: number | null;
  minimum: number | null;
  maximum: number | null;
}

/** Token counts observed while folding. */
export interface TranscriptUsage {
  inputTokens: number | null;
  outputTokens: number | null;
  totalTokens: number | null;
}

export interface TranscriptState {
  items: TranscriptItem[];
  usage: TranscriptUsage | null;
  /** Progress that arrived before its tool card: a run that does not stream records the call after it ends. */
  pendingProgress?: Record<string, ToolProgress>;
}

export const emptyTranscript: TranscriptState = { items: [], usage: null };

const HOSTED_CONTENT = /^(websearch|codeinterpreter|imagegeneration|mcpserver)tool(call|result)$/;

/**
 * Classifies a Microsoft.Extensions.AI content block.
 *
 * The `$type` discriminator is checked first, then the shape. MAF has renamed
 * discriminators between releases; falling back to the shape keeps a rename
 * from silently blanking the transcript.
 */
function classify(
  content: ChatContent,
): 'text' | 'reasoning' | 'call' | 'result' | 'usage' | 'approval' | 'approvalAnswer' | 'hosted' | 'other' {
  const type = typeof content.$type === 'string' ? content.$type.toLowerCase() : '';

  if (type === 'text') {
    return 'text';
  }

  // The answer to a request carries the request's own `requestId` and `toolCall`, so the shape check below would read it as
  // a second request. It is told apart by the discriminator, and by `approved`, which only an answer has.
  if (type.includes('approvalresponse') || (typeof content['requestId'] === 'string' && typeof content['approved'] === 'boolean')) {
    return 'approvalAnswer';
  }

  // Shape check comes first for approvals: the discriminator name is the part
  // most likely to be renamed between MAF releases, while `requestId` plus a
  // nested `toolCall` is what the content actually is.
  if (type.includes('approvalrequest') || (typeof content['requestId'] === 'string' && content['toolCall'] !== undefined)) {
    return 'approval';
  }

  if (type === 'reasoning' || type === 'textreasoning') {
    return 'reasoning';
  }

  // A hosted tool's call and result, before the shape checks below: a web search call has a `callId` and no name,
  // which reads as a result, and a hosted MCP call has a name, which reads as a tool Tracon runs.
  if (HOSTED_CONTENT.test(type)) {
    return 'hosted';
  }

  if (type === 'functioncall') {
    return 'call';
  }

  if (type === 'functionresult') {
    return 'result';
  }

  if (type === 'usage') {
    return 'usage';
  }

  if (typeof content.callId === 'string') {
    return typeof content.name === 'string' ? 'call' : 'result';
  }

  if (content.details !== undefined) {
    return 'usage';
  }

  return typeof content.text === 'string' ? 'text' : 'other';
}

function stringify(value: unknown): string | null {
  if (value === null || value === undefined) {
    return null;
  }

  if (typeof value === 'string') {
    return value;
  }

  try {
    return JSON.stringify(value, null, 2);
  } catch {
    return String(value);
  }
}

/**
 * `boundary` stops a run of text from merging into an item that was written
 * before it — `foldMessages` sets it to the first item index OF the message
 * being folded, so this message's own text still extends within itself
 * (streaming deltas do) but never absorbs the previous message's last line.
 * `foldUpdate`/`foldRunEvents` fold one continuous stream and never pass it,
 * so their merging is unrestricted as before.
 */
function appendText(
  items: TranscriptItem[],
  kind: 'text' | 'reasoning',
  text: string,
  boundary = 0,
  speaker?: string,
): void {
  // A citation is recorded as the model attaches it, often in the middle of the text it supports: the cards stay
  // below the text, and the text keeps growing above them.
  let end = items.length;

  while (end > boundary && items[end - 1]?.kind === 'citation') {
    end--;
  }

  const last = items[end - 1];

  if (
    last !== undefined &&
    last.kind === kind &&
    end - 1 >= boundary &&
    (last.kind !== 'text' || last.speaker === speaker)
  ) {
    last.text += text;

    return;
  }

  const id = `${kind}-${items.length}`;

  items.splice(
    end,
    0,
    kind === 'text' && speaker !== undefined ? { kind, id, text, speaker } : { kind, id, text },
  );
}

function applyContent(state: TranscriptState, content: ChatContent, boundary = 0): void {
  switch (classify(content)) {
    case 'text': {
      if (typeof content.text === 'string' && content.text.length > 0) {
        appendText(state.items, 'text', content.text, boundary);
      }

      break;
    }

    case 'reasoning': {
      if (typeof content.text === 'string' && content.text.length > 0) {
        appendText(state.items, 'reasoning', content.text, boundary);
      }

      break;
    }

    case 'call': {
      const callId = typeof content.callId === 'string' ? content.callId : `call-${state.items.length}`;

      addTool(state, {
        kind: 'tool',
        id: `tool-${callId}`,
        callId,
        name: typeof content.name === 'string' ? content.name : 'unknown',
        args: stringify(content.arguments ?? null),
        result: null,
        error: null,
        state: 'running',
      });

      break;
    }

    case 'hosted': {
      applyHostedContent(state, content);

      break;
    }

    case 'result': {
      const callId = typeof content.callId === 'string' ? content.callId : null;
      const card = findTool(state.items, callId);

      if (card === null) {
        break;
      }

      const failure = stringify(content.exception ?? null);

      if (failure === null) {
        card.result = stringify(content.result ?? null);
        card.state = 'ok';
      } else {
        card.error = failure;
        card.state = 'failed';
      }

      break;
    }

    case 'approval': {
      const requestId = typeof content['requestId'] === 'string' ? content['requestId'] : null;

      if (requestId === null) {
        break;
      }

      const call = content['toolCall'] as ChatContent | undefined;

      state.items.push({
        kind: 'approval',
        id: `approval-${requestId}`,
        requestId,
        name: typeof call?.name === 'string' ? call.name : 'unknown',
        args: stringify(call?.arguments ?? null),
        decided: null,
        entityType: null,
        entityId: null,
        entityName: null,
        message: null,
      });

      break;
    }

    case 'approvalAnswer': {
      // The answer settles the card of its request. An answer whose request is not in the fold (an older history that was
      // trimmed) has nothing to settle and adds nothing.
      const requestId = typeof content['requestId'] === 'string' ? content['requestId'] : null;
      const card = state.items.find((item) => item.kind === 'approval' && item.requestId === requestId);

      if (card !== undefined && card.kind === 'approval') {
        card.decided = content['approved'] === true ? 'approved' : 'rejected';
      }

      break;
    }

    case 'usage': {
      const details = content.details;

      if (details !== undefined) {
        state.usage = {
          inputTokens: details.inputTokenCount ?? null,
          outputTokens: details.outputTokenCount ?? null,
          totalTokens: details.totalTokenCount ?? null,
        };
      }

      break;
    }

    default:
      break;
  }
}

/**
 * One entry of the `approvals` SSE frame — the shape
 * `AgentEndpoints.PendingApprovalAnnouncement` serializes.
 */
export interface ApprovalPresentationAnnouncement {
  requestId: string;
  toolName: string;
  entityType: string | null;
  entityId: string | null;
  entityName: string | null;
  message: string | null;
}

/**
 * Merges resolved presentations into the matching `approval` items, by
 * `requestId`. The `approvals` frame always arrives after the `update` frame
 * that created the card (the server resolves it only once the whole response
 * is known), so this never needs to create an item, only fill one in.
 */
export function applyApprovalPresentations(
  state: TranscriptState,
  announcements: readonly ApprovalPresentationAnnouncement[],
): TranscriptState {
  if (announcements.length === 0) {
    return state;
  }

  const byRequestId = new Map(announcements.map((announcement) => [announcement.requestId, announcement]));

  return {
    ...state,
    items: state.items.map((item) => {
      if (item.kind !== 'approval') {
        return item;
      }

      const announcement = byRequestId.get(item.requestId);

      return announcement === undefined
        ? item
        : {
            ...item,
            entityType: announcement.entityType,
            entityId: announcement.entityId,
            entityName: announcement.entityName,
            message: announcement.message,
          };
    }),
  };
}

/**
 * Appends the divider for a `loop.iteration-completed` SSE frame.
 *
 * The frame is the recorded `LoopIterationCompleted` event, the one `GET /api/runs/{id}/events`
 * serves; its `payload` is a JSON string. A frame whose payload cannot be read leaves the
 * transcript as it was: a divider is a note, and a broken note must not break the reply.
 */
export function applyLoopIteration(state: TranscriptState, event: Pick<RunEvent, 'payload'>): TranscriptState {
  let payload: {
    iteration?: unknown;
    continued?: unknown;
    continuedBy?: unknown;
    failedCriterion?: unknown;
    ceilingReached?: unknown;
  };

  try {
    payload = JSON.parse(event.payload ?? '') as typeof payload;
  } catch {
    return state;
  }

  if (typeof payload !== 'object' || payload === null || typeof payload.iteration !== 'number') {
    return state;
  }

  const failedCriterion = typeof payload.failedCriterion === 'string' ? payload.failedCriterion : null;
  const continuedBy = typeof payload.continuedBy === 'string' ? payload.continuedBy : null;

  const [outcome, criterion]: [LoopIterationOutcome, string | null] =
    failedCriterion !== null
      ? ['failed', failedCriterion]
      : payload.ceilingReached === true
        ? ['ceiling', continuedBy]
        : payload.continued === true
          ? ['continued', continuedBy]
          : ['stopped', null];

  return {
    ...state,
    items: [
      ...state.items,
      { kind: 'iteration', id: `iteration-${payload.iteration}`, iteration: payload.iteration, outcome, criterion },
    ],
  };
}

/**
 * Whether the loop went on and gave the model feedback after the iteration a `LoopIterationCompleted` event
 * describes. A payload that cannot be read says no: the event keeps no payload when the option that records
 * them is off, and the deltas then fold as they always did.
 */
function loopGaveFeedback(payload: string | null | undefined): boolean {
  try {
    const read = JSON.parse(payload ?? '') as { continued?: unknown; hasFeedback?: unknown } | null;

    return typeof read === 'object' && read !== null && read.continued === true && read.hasFeedback === true;
  } catch {
    return false;
  }
}

/**
 * One entry of the `inputs` SSE frame — the shape
 * `AgentEndpoints.PendingToolInputAnnouncement` serializes.
 */
export interface ToolInputAnnouncement {
  requestId: string;
  toolName: string;
  serverName: string;
  message: string;
  requestedSchema: unknown;
}

/**
 * Appends a card for every announced tool input request that has none yet.
 *
 * Unlike an approval, nothing in the `update` frames carries the request: the
 * suspended call's result is plain JSON text. The `inputs` frame is the only
 * source, so this CREATES items instead of filling them in.
 */
export function applyToolInputs(
  state: TranscriptState,
  announcements: readonly ToolInputAnnouncement[],
): TranscriptState {
  const known = new Set(state.items.filter((item) => item.kind === 'input').map((item) => item.requestId));
  const added = announcements
    .filter((announcement) => !known.has(announcement.requestId))
    .map(
      (announcement): TranscriptItem => ({
        kind: 'input',
        id: `input-${announcement.requestId}`,
        requestId: announcement.requestId,
        toolName: announcement.toolName,
        serverName: announcement.serverName,
        message: announcement.message,
        fields: inputFields(announcement.requestedSchema),
        answered: null,
      }),
    );

  return added.length === 0 ? state : { ...state, items: [...state.items, ...added] };
}

/** Reads the fields out of a flat elicitation schema; anything it does not understand is a text field. */
export function inputFields(schema: unknown): InputField[] {
  if (typeof schema !== 'object' || schema === null) {
    return [];
  }

  const root = schema as { properties?: unknown; required?: unknown };

  if (typeof root.properties !== 'object' || root.properties === null) {
    return [];
  }

  const required = new Set(Array.isArray(root.required) ? root.required.filter((name) => typeof name === 'string') : []);

  return Object.entries(root.properties as Record<string, unknown>).map(([name, declaration]) => {
    const property = (typeof declaration === 'object' && declaration !== null ? declaration : {}) as Record<string, unknown>;
    const type = typeof property['type'] === 'string' ? property['type'] : 'string';
    const items =
      typeof property['items'] === 'object' && property['items'] !== null
        ? (property['items'] as Record<string, unknown>)
        : null;
    const options = type === 'array' ? choiceOptions(items ?? {}) : choiceOptions(property);

    const kind: InputField['kind'] =
      type === 'array'
        ? 'choices'
        : type === 'boolean'
          ? 'boolean'
          : type === 'number'
            ? 'number'
            : type === 'integer'
              ? 'integer'
              : options.length > 0
                ? 'choice'
                : 'string';

    return {
      name,
      label: typeof property['title'] === 'string' && property['title'].length > 0 ? property['title'] : name,
      description: typeof property['description'] === 'string' ? property['description'] : null,
      required: required.has(name),
      kind,
      options,
      minLength: numberOrNull(property['minLength']),
      maxLength: numberOrNull(property['maxLength']),
      minimum: numberOrNull(property['minimum']),
      maximum: numberOrNull(property['maximum']),
    };
  });
}

function numberOrNull(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}

/** The values a choice allows, from an `enum` (with optional `enumNames`) or from `oneOf`/`anyOf` of `const`. */
function choiceOptions(declaration: Record<string, unknown>): { value: string; label: string }[] {
  if (Array.isArray(declaration['enum'])) {
    const names = Array.isArray(declaration['enumNames']) ? declaration['enumNames'] : [];

    return declaration['enum']
      .filter((value): value is string => typeof value === 'string')
      .map((value, index) => ({ value, label: typeof names[index] === 'string' ? names[index] : value }));
  }

  for (const key of ['oneOf', 'anyOf']) {
    const choices = declaration[key];

    if (Array.isArray(choices)) {
      return choices
        .filter(
          (choice): choice is { const: string; title?: unknown } =>
            typeof choice === 'object' && choice !== null && typeof (choice as { const?: unknown }).const === 'string',
        )
        .map((choice) => ({ value: choice.const, label: typeof choice.title === 'string' ? choice.title : choice.const }));
    }
  }

  return [];
}

function findTool(items: TranscriptItem[], callId: string | null): Extract<TranscriptItem, { kind: 'tool' }> | null {
  for (let index = items.length - 1; index >= 0; index--) {
    const item = items[index];

    if (item === undefined || item.kind !== 'tool') {
      continue;
    }

    if (callId === null || item.callId === callId) {
      return item;
    }
  }

  return null;
}

function clone(state: TranscriptState): TranscriptState {
  return {
    items: state.items.map((item) => ({ ...item })),
    usage: state.usage === null ? null : { ...state.usage },
    ...(state.pendingProgress === undefined ? {} : { pendingProgress: { ...state.pendingProgress } }),
  };
}

/** Adds a tool card, with the progress that arrived before it. */
function addTool(state: TranscriptState, card: Extract<TranscriptItem, { kind: 'tool' }>): void {
  const waiting = state.pendingProgress?.[card.callId];

  if (waiting !== undefined) {
    card.progress = waiting;
    delete state.pendingProgress?.[card.callId];
  }

  state.items.push(card);
}

type HostedItem = Extract<TranscriptItem, { kind: 'hosted' }>;

/** The card of a hosted call, by its identity; a new one when there is none yet. */
function hostedCard(state: TranscriptState, callId: string | null, tool: HostedTool | null): HostedItem {
  const known = state.items.find(
    (item): item is HostedItem =>
      item.kind === 'hosted' &&
      (callId === null ? item.callId === null && item.tool === tool && !item.done : item.callId === callId),
  );

  if (known !== undefined) {
    known.tool ??= tool;

    return known;
  }

  const card: HostedItem = {
    kind: 'hosted',
    id: `hosted-${callId ?? state.items.length}`,
    callId,
    tool,
    name: null,
    queries: [],
    code: '',
    args: null,
    done: false,
    summary: '',
    payloadOff: false,
  };

  state.items.push(card);

  return card;
}

/** A live hosted call or result: the query, the code and the arguments the record does not keep. */
function applyHostedContent(state: TranscriptState, content: ChatContent): void {
  const type = typeof content.$type === 'string' ? content.$type.toLowerCase() : '';
  // The content type names the tool without its underscore: `websearchtoolcall`.
  const tool = HOSTED_TOOLS.find((name) => type.startsWith(name.replace('_', ''))) ?? null;
  const card = hostedCard(state, text(content.callId), tool);

  if (type.endsWith('result')) {
    card.done = true;

    return;
  }

  const queries = content['queries'];

  if (Array.isArray(queries)) {
    const read = queries.filter((query): query is string => typeof query === 'string' && query.length > 0);

    // A search is announced once without its queries and again with them.
    if (read.length > 0) {
      card.queries = read;
    }
  }

  // Each streamed delta carries the next piece of the code.
  card.code += codeOf(content['inputs']);
  card.name = text(content.name) ?? card.name;
  card.args = stringify(content.arguments ?? null) ?? card.args;
}

/** What one reserved `Custom` event of the run adds to the transcript. */
export type Signal = Pick<RunEvent, 'sequence' | 'customType' | 'text' | 'payload' | 'toolName' | 'toolCallId'>;

/**
 * Adds one signal of a run to the transcript: the playground reads it from a `custom` frame of the live stream,
 * `foldRunEvents` from the record. A signal of another type adds nothing.
 */
export function applySignal(state: TranscriptState, event: Signal): TranscriptState {
  const next = clone(state);

  addSignal(next, event);

  return next;
}

function addSignal(state: TranscriptState, event: Signal): void {
  const payload = readPayload(event.payload);
  const summary = event.text ?? '';
  const id = `signal-${event.sequence}`;

  switch (event.customType) {
    case SIGNAL.citation: {
      state.items.push({
        kind: 'citation',
        id,
        title: text(payload?.['title']),
        url: text(payload?.['url']),
        snippet: text(payload?.['snippet']),
        toolName: text(payload?.['toolName']),
        summary,
        payloadOff: payload === null,
      });

      break;
    }

    case SIGNAL.content: {
      const type = text(payload?.['type']);
      // With payloads off, the summary of a hosted call or result still names it: `web_search call`.
      const [tool, phase] = summary.split(' ');
      const recorded = isHostedTool(tool) && (phase === 'call' || phase === 'result');

      if (type === 'hosted_tool_call' || type === 'hosted_tool_result' || (payload === null && recorded)) {
        const named = payload?.['tool'] ?? tool;
        const card = hostedCard(state, event.toolCallId ?? text(payload?.['callId']), isHostedTool(named) ? named : null);

        card.summary = summary;
        card.payloadOff ||= payload === null;
        card.done ||= type === 'hosted_tool_result' || (recorded && phase === 'result');

        break;
      }

      state.items.push({ kind: 'notice', id, notice: 'content', summary, payload });

      break;
    }

    case SIGNAL.context: {
      state.items.push({ kind: 'context', id, sources: contextSources(payload), summary });

      break;
    }

    case SIGNAL.progress: {
      const progress = progressOf(payload);
      const callId = event.toolCallId ?? null;

      if (progress === null || callId === null) {
        break;
      }

      const card = state.items.find(
        (item): item is Extract<TranscriptItem, { kind: 'tool' }> => item.kind === 'tool' && item.callId === callId,
      );

      if (card === undefined) {
        state.pendingProgress = { ...state.pendingProgress, [callId]: progress };
      } else {
        card.progress = progress;
      }

      break;
    }

    case SIGNAL.truncated:
    case SIGNAL.filtered:
    case SIGNAL.quota: {
      const notice =
        event.customType === SIGNAL.quota
          ? 'quota'
          : event.customType === SIGNAL.filtered
            ? 'filtered'
            : payload?.['cause'] === 'context_window'
              ? 'contextWindow'
              : 'truncated';

      state.items.push({ kind: 'notice', id, notice, summary, payload });

      break;
    }

    case SIGNAL.stepIncomplete: {
      const reason = payload?.['reason'];
      const notice = reason === 'content_filter' ? 'filtered' : reason === 'context_window' ? 'contextWindow' : 'truncated';

      // The same three answer notices; the payload's `executorId` is what says a step, not the run, was cut.
      state.items.push({ kind: 'notice', id, notice, summary, payload });

      break;
    }

    default:
      break;
  }
}

/**
 * Folds one streamed `AgentResponseUpdate` into the transcript.
 *
 * Text in an update with the role `user` is not part of the reply: it is the feedback a loop gives the
 * model between two iterations, and it becomes a `feedback` item of its own. The loop sends it as one
 * whole message, so every such text is a note and none is merged into the one before it.
 *
 * Returns a new state object; React needs a changed reference to re-render.
 */
export function foldUpdate(
  state: TranscriptState,
  update: { role?: string | null; contents?: ChatContent[] },
): TranscriptState {
  const next = clone(state);
  const fromUser = typeof update.role === 'string' && update.role.toLowerCase() === 'user';

  for (const content of update.contents ?? []) {
    if (fromUser && classify(content) === 'text') {
      if (typeof content.text === 'string' && content.text.length > 0) {
        next.items.push({ kind: 'feedback', id: `feedback-${next.items.length}`, text: content.text });
      }

      continue;
    }

    applyContent(next, content);
  }

  return next;
}

/**
 * Folds a recorded chat history (`/api/sessions/{id}`) into one transcript per
 * message, in order.
 *
 * A tool call and its result are two SEPARATE `ChatMessage`s in MAF's history
 * (`assistant/functionCall` then `tool/functionResult`) — folding each message
 * on its own would create a fresh 'running' tool item for the call and have
 * nowhere to apply the result, leaving it stuck 'running' forever with the
 * actual result text visible nowhere. Folding runs against one
 * shared accumulator instead, exactly as `foldRunEvents` already does across a
 * run's events, so a later message's result content can still find and update
 * the tool item an earlier message's call content created. Each message keeps
 * only the items it newly added — the result message itself typically adds
 * none, since it mutates the call's item in place by reference.
 */
export function foldMessages(
  messages: readonly ChatMessage[],
  pendingRequestIds?: readonly string[] | null,
): TranscriptState[] {
  const shared: TranscriptState = { items: [], usage: null };
  const perMessage: TranscriptState[] = [];

  for (const message of messages) {
    const before = shared.items.length;

    for (const content of (message.contents ?? []) as readonly ChatContent[]) {
      applyContent(shared, content, before);
    }

    perMessage.push({ items: shared.items.slice(before), usage: shared.usage });
  }

  // The session reports which requests still wait. A request the history holds without an answer and the session does not
  // list was answered by a run whose caller left before the run saved it, so it is not offered for a decision again.
  if (pendingRequestIds !== undefined && pendingRequestIds !== null) {
    const waiting = new Set(pendingRequestIds);

    for (const item of shared.items) {
      if (item.kind === 'approval' && item.decided === null && !waiting.has(item.requestId)) {
        item.decided = 'answered';
      }
    }
  }

  return perMessage;
}

/**
 * Folds recorded run events into a transcript.
 *
 * `MessageCompleted` carries the whole message. It is only used when no deltas
 * arrived — a non-streaming run produces the completion event alone, while a
 * streaming run would otherwise render its answer twice.
 */
export function foldRunEvents(events: readonly RunEvent[]): TranscriptState {
  const state: TranscriptState = { items: [], usage: null };
  let sawDelta = false;
  // Set by an iteration that gave the model feedback; the next message delta is that feedback.
  let feedbackNext = false;

  for (const event of events) {
    switch (event.type) {
      case 'MessageDelta': {
        if (typeof event.text === 'string' && event.text.length > 0) {
          if (feedbackNext) {
            // The recording keeps no role, so the feedback is a delta like the answer; it arrives whole.
            state.items.push({ kind: 'feedback', id: `feedback-${event.sequence}`, text: event.text });
            feedbackNext = false;
          } else {
            const speaker = typeof event.toolName === 'string' && event.toolName.length > 0 ? event.toolName : undefined;
            appendText(state.items, 'text', event.text, 0, speaker);
          }

          sawDelta = true;
        }

        break;
      }

      case 'LoopIterationCompleted': {
        feedbackNext = loopGaveFeedback(event.payload);

        break;
      }

      case 'MessageCompleted': {
        if (!sawDelta && typeof event.text === 'string' && event.text.length > 0) {
          appendText(state.items, 'text', event.text);
        }

        break;
      }

      case 'ReasoningDelta': {
        if (typeof event.text === 'string' && event.text.length > 0) {
          appendText(state.items, 'reasoning', event.text);
        }

        break;
      }

      case 'ToolInvoking': {
        const callId = event.toolCallId ?? `seq-${event.sequence}`;

        addTool(state, {
          kind: 'tool',
          id: `tool-${callId}-${event.sequence}`,
          callId,
          name: event.toolName ?? 'unknown',
          args: event.payload ?? null,
          result: null,
          error: null,
          state: 'running',
        });

        break;
      }

      case 'Custom': {
        addSignal(state, event);

        break;
      }

      case 'ToolInvoked': {
        const card = findTool(state.items, event.toolCallId ?? null);

        if (card !== null) {
          card.result = event.payload ?? null;
          card.state = 'ok';
        }

        break;
      }

      case 'ToolFailed': {
        const card = findTool(state.items, event.toolCallId ?? null);

        if (card !== null) {
          card.error = event.text ?? 'Tool failed.';
          card.state = 'failed';
        }

        break;
      }

      case 'RunFailed': {
        state.items.push({
          kind: 'error',
          id: `error-${event.sequence}`,
          message: event.text ?? 'Run failed.',
        });

        break;
      }

      case 'HistoryCompacted': {
        state.items.push({
          kind: 'compaction',
          id: `compaction-${event.sequence}`,
          message: event.text ?? 'History was compacted.',
          detail: event.payload ?? null,
        });

        break;
      }

      default:
        break;
    }
  }

  return state;
}
