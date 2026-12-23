import { vi } from 'vitest';
import type { TraconMetaResponse } from '@tracon/client';
import { matchRoute } from '../lib/router';

/** A fully-permissioned, persistent instance — the shape most screens assume when nothing is being tested against a specific role or storage mode. */
export const testMeta: TraconMetaResponse = {
  version: 'test',
  prefix: '/tracon',
  authentication: { requiresBearerToken: false, allowRemoteAccess: true, requiresAuthorizationPolicy: false },
  storage: {
    persistent: true,
    agentDefinitionStore: 'Test',
    runStore: 'Test',
    sessionStore: 'Test',
    jobStore: 'Test',
    jobWorkerEnabled: true,
  },
  roles: { canRead: true, canOperate: true, canAdminister: true, canAdministerPlatform: true },
};

/**
 * A raw `Response` bypasses JSON encoding entirely — see `sseFixture`.
 *
 * `body` is the request body as sent, already parsed when it was JSON, so a
 * test can assert what a screen SENDS and not only what it renders from the
 * reply. `undefined` for a request that carries no body.
 */
export type FixtureHandler = (
  params: Record<string, string>,
  url: URL,
  body?: unknown,
  headers?: Headers,
  /** The request's own signal, so a test can see that a screen gave up on a request it still waits for. */
  signal?: AbortSignal,
) => unknown | Response;

export interface FixtureRoute {
  method: 'GET' | 'POST' | 'PUT' | 'DELETE' | 'PATCH';
  /** A `lib/router`-style pattern, without a leading slash, e.g. `api/agents/:name`. */
  pattern: string;
  handler: FixtureHandler;
  /** HTTP status for this route's response. Defaults to 200. Ignored when the handler returns a `Response`. */
  status?: number;
}

/** Shorthand for a fixture that always returns the same JSON body. */
export function fixture(method: FixtureRoute['method'], pattern: string, body: unknown, status = 200): FixtureRoute {
  return { method, pattern, handler: () => body, status };
}

/**
 * A `text/event-stream` `Response` carrying `text` verbatim — for
 * `POST api/agents/{name}/run`, the one endpoint the playground reads through
 * `openStream`/`readSse` instead of the typed `client`. Build `text` with
 * `sseFrame()` below; use this directly in a custom `FixtureRoute.handler`
 * that varies its script across calls (e.g. an approval on the first run, a
 * plain reply on the follow-up decision run).
 */
export function sseResponse(text: string): Response {
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      controller.enqueue(new TextEncoder().encode(text));
      controller.close();
    },
  });

  return new Response(stream, { status: 200, headers: { 'Content-Type': 'text/event-stream' } });
}

/** Shorthand for a fixture that always replays the same SSE script. */
export function sseFixture(method: FixtureRoute['method'], pattern: string, text: string): FixtureRoute {
  return { method, pattern, handler: () => sseResponse(text) };
}

/** One SSE frame in the shape `readSse` (`@tracon/client`) expects. */
export function sseFrame(event: string, data: unknown): string {
  return `event: ${event}\ndata: ${JSON.stringify(data)}\n\n`;
}

/**
 * Endpoints whose success shape is a bare array. A route not listed here (and
 * not covered by an explicit override) gets `{}` instead — the safer default
 * for a single-resource GET, most of which are read through optional
 * chaining (`data?.definition?.…`) and tolerate a plain empty object.
 */
const DEFAULT_COLLECTION_ROUTES = [
  'api/agents',
  'api/tools',
  'api/tools/usage',
  'api/skills',
  'api/agent-extensions',
  'api/skill-script-grants',
  'api/models',
  'api/models/health',
  'api/knowledge',
  'api/knowledge/:collection/documents',
  'api/runs',
  'api/runs/:runId/tools',
  'api/jobs',
  'api/sessions',
  'api/workflows',
  'api/workflows/requests',
  'api/workflows/functions',
  'api/workflows/:name/versions',
  'api/agents/:name/versions',
  'api/evals',
  'api/evals/:name/cases',
  'api/evals/:name/runs',
  'api/experiments',
  'api/triggers',
  'api/webhooks',
  'api/webhooks/:name/deliveries',
  'api/api-keys',
  'api/mcp-servers',
  'api/mcp-servers/:name/prompts',
  'api/mcp-servers/:name/resources',
  'api/mcp-servers/:name/skills',
  'api/approvals/pending',
  'api/approvals/rules',
  'api/audit',
  'api/tenants',
  'api/tenants/:tenantId/providers',
  'api/voice/voices',
  'api/voice/providers',
  'api/stats/timeseries',
  'api/runs/:runId/feedback',
  'api/schedules',
  'api/retention',
  'api/retention/history',
  'api/retention/preview',
];

function isDefaultCollection(path: string): boolean {
  return DEFAULT_COLLECTION_ROUTES.some((pattern) => matchRoute(pattern, path) !== null);
}

/**
 * The request body, parsed, for a JSON request — and `undefined` for anything
 * else.
 *
 * 🚨 Only JSON is read, on purpose. An attachment upload sends a `FormData`
 * body, and reading one here (even through `clone()`) left the playground's
 * upload with nothing to send: the screen never got its attachment back and
 * `playground.test.tsx` went red. A test that needs to inspect a non-JSON body
 * should say so explicitly rather than have every request pay for it.
 */
async function readJsonBody(input: RequestInfo | URL, init?: RequestInit): Promise<unknown> {
  const type =
    input instanceof Request ? input.headers.get('Content-Type') : new Headers(init?.headers).get('Content-Type');

  if (type === null || !type.includes('application/json')) {
    return undefined;
  }

  const raw = input instanceof Request ? await input.clone().text() : typeof init?.body === 'string' ? init.body : '';

  if (raw.length === 0) {
    return undefined;
  }

  try {
    return JSON.parse(raw);
  } catch {
    return raw;
  }
}

/** A status the Fetch standard forbids a body for; building one with a body throws instead of answering. */
const NULL_BODY_STATUSES = new Set([101, 103, 204, 205, 304]);

function toResponse(body: unknown, status: number): Response {
  if (NULL_BODY_STATUSES.has(status)) {
    return new Response(null, { status });
  }

  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

/**
 * The route table the persistent stub below consults. Mutated by
 * `installApiMock`/its cleanup — never reassigned wholesale from outside this
 * module, so the stub's closure over it (captured once, see below) keeps
 * seeing every update.
 */
let activeOverrides: FixtureRoute[] = [];

/**
 * Answers every GET after a random wait of up to `VITE_TEST_API_JITTER_MS` milliseconds, 60 unless it is set;
 * `VITE_TEST_API_JITTER_MS=0 npx vitest run` turns it off, to read a failure without the noise.
 *
 * A mocked API answers in the order the requests were made and at once, which hides every test that takes one answer for
 * all of them: it finds a button that is on the screen before the data it acts on, and clicks it. A slow server or a loaded
 * CI runner shows that order, and the test then fails there and never on a laptop. With the wait on, the answers arrive in
 * any order and late, and the test that depends on the order fails here.
 */
const apiJitterMs = Number(import.meta.env['VITE_TEST_API_JITTER_MS'] ?? 60);

async function resolve(method: string, path: string, url: URL, body?: unknown, headers?: Headers, signal?: AbortSignal): Promise<Response> {
  for (const route of activeOverrides) {
    if (route.method !== method) {
      continue;
    }

    const match = matchRoute(route.pattern, path);

    if (match !== null) {
      // A handler may return a promise: a test holds an answer back to show what a screen does while it is in flight.
      const result = await route.handler(match.params, url, body, headers, signal);

      // The wait is on the answer, not on the request: the handler sees the requests in the order they were made, as a
      // server does, and the answers arrive late and out of order.
      if (method === 'GET' && apiJitterMs > 0) {
        await new Promise((done) => setTimeout(done, Math.floor(Math.random() * apiJitterMs)));
      }

      return result instanceof Response ? result : toResponse(result, route.status ?? 200);
    }
  }

  if (method === 'GET') {
    return toResponse(isDefaultCollection(path) ? [] : {}, 200);
  }

  return toResponse({}, 200);
}

/**
 * Installs the ONE persistent `fetch` stub a whole test file shares.
 *
 * `openapi-fetch` reads `globalThis.fetch` once, when `createTraconClient`
 * builds the client `lib/api.ts` exports as a module-level singleton — not
 * per request. Re-stubbing `globalThis.fetch` from inside each test's
 * `beforeEach` (the more obvious design) has NO effect on `client.GET/…`
 * calls: they keep calling whatever `fetch` was global at first import, which
 * is the real one, and every screen quietly renders its error state instead
 * of the fixture. This must run once, before that first import — call it
 * from `test/setup.ts`, never from a test file itself.
 */
export function installPersistentFetchStub(): void {
  const handler = vi.fn(async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const rawUrl = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
    const url = new URL(rawUrl, 'http://localhost');
    // `openapi-fetch` calls `fetch(request, requestInitExt)` with the method
    // already baked into the `Request` object — `requestInitExt` carries only
    // undici-specific extensions (see its `supportsRequestInitExt`), never
    // `method`. `init?.method` alone silently reads as GET for every request
    // this client makes.
    const method = (input instanceof Request ? input.method : (init?.method ?? 'GET')).toUpperCase();
    // Strips a leading UI prefix (e.g. '/tracon/') the same way the real
    // API paths are always rooted at 'api/' or 'v1/'.
    const path = url.pathname.replace(/^\/+/, '').replace(/^.*?\b(api|v1)\//, '$1/');

    // The headers as sent, so a fixture can answer by the credential the request carried.
    const headers = input instanceof Request ? input.headers : new Headers(init?.headers);

    const signal = (input instanceof Request ? input.signal : init?.signal) ?? undefined;

    return resolve(method, path, url, await readJsonBody(input, init), headers, signal);
  });

  vi.stubGlobal('fetch', handler);
}

/**
 * Sets this test's route table for the persistent stub. Routes are matched
 * with the SAME pattern matcher the app's own router uses
 * (`lib/router#matchRoute`), so a fixture pattern reads exactly like the
 * `client.GET('/api/agents/{name}', …)` call it stands in for, with `{x}`
 * spelled `:x`.
 */
export function installApiMock(overrides: FixtureRoute[] = []): () => void {
  activeOverrides = overrides;

  return () => {
    activeOverrides = [];
  };
}
