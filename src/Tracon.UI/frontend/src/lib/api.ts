import { TraconError, createTraconClient } from '@tracon/client';
import { apiBase, apiUrl } from './base';
import { authHeaders, getToken, rejectToken } from './auth';
import { getProtocol } from './protocol';
import { getTargetTenant } from './tenant';

/**
 * The headers of a request sent as the operator's own tenant: the target tenant header present and empty. A tenant route
 * names the tenant it acts on, so a request to it must not carry the visit too; while the console visits another tenant
 * read-only, the visit would make the server refuse the write.
 *
 * Read per request: the header's name is the installation's (`lib/protocol.ts`), and with no tenant chosen there is no
 * visit to hold back, so nothing is sent.
 */
export function ownTenantHeaders(): Record<string, string> {
  return getTargetTenant() === null ? {} : { [getProtocol().targetTenantHeader]: '' };
}

/**
 * The single typed client instance the console shares.
 *
 * `apiBase` already carries the application root plus the `MapTracon`
 * prefix (`lib/base.ts`) — the same value the old hand-written `request()`
 * used. `token`/`onUnauthorized` read straight from the existing token store
 * (`lib/auth.ts`); this layer stores nothing itself.
 */
export const client = createTraconClient({
  baseUrl: apiBase,
  token: getToken,
  onUnauthorized: ({ token }) => rejectToken(token),
  // The tenant a platform operator chose in the switcher; `null` sends no header (lib/tenant.ts).
  targetTenant: getTargetTenant,
  // The installation's name for that header, which `/api/meta` reports (lib/protocol.ts).
  targetTenantHeader: () => getProtocol().targetTenantHeader,
});

/**
 * Unwraps a successful `@tracon/client` response.
 *
 * Safe: `client`'s own middleware throws `TraconError` before a call can
 * resolve with `error` set, so by the time a call site reaches here `data`
 * is always present — this is the one place that invariant is spent.
 */
export async function unwrap<T>(promise: Promise<{ data?: T }>): Promise<T> {
  return (await promise).data as T;
}

/**
 * `unwrap` for a screen that reads the body as a narrower type than the generated one: `unwrapAs<T>()(client.GET(…))`.
 *
 * `T` must be assignable to the body the schema documents, so a type of another shape does not compile. An `as` cast
 * over `unwrap` accepted one: a list declared for an endpoint that answers an object, and the screen stayed empty.
 * `scripts/check-unwrap-casts.mjs` refuses that form inside the file that calls it; a value that has left the function,
 * such as a query's `data`, can still be cast.
 *
 * Two calls, because TypeScript cannot take one type argument and infer the other. The generated types mark most fields
 * optional; a list declared for an object with only optional fields is refused by TypeScript's weak type check, which
 * applies inside the constraint too.
 *
 * What it does not catch: a `T` with fields the body does not have, and, where the schema documents several success
 * bodies, which of them this call gets. A `T` that leaves out a required field does not compile: declare the generated
 * type.
 */
export function unwrapAs<Declared>() {
  return async <Body>(promise: Promise<{ data?: Body }> & FitsBody<Declared, Body>): Promise<Declared> =>
    // The constraint above is the check; TypeScript cannot carry it into the body of a generic function.
    (await promise).data as unknown as Declared;
}

/**
 * Nothing to add to the parameter when `Declared` fits `Body`; otherwise a member no promise has, whose name and types
 * the compile error prints. The tuples keep a union from being checked member by member.
 */
type FitsBody<Declared, Body> = [Declared] extends [Body]
  ? unknown
  : { 'the declared type does not fit the response body': [declared: Declared, body: Body] };

interface ProblemDetailsBody {
  title?: string;
  detail?: string;
}

async function toError(response: Response): Promise<TraconError> {
  let title = `HTTP ${response.status}`;
  let detail: string | null = null;

  try {
    const body = (await response.json()) as ProblemDetailsBody;

    title = body.title ?? title;
    detail = body.detail ?? null;
  } catch {
    // A body that is not problem+json leaves the status line as the message.
  }

  return new TraconError(response.status, title, detail);
}

/**
 * Opens a Server-Sent Events stream, carrying auth and abort support.
 *
 * Not part of `@tracon/client`: seven operations answer
 * `text/event-stream`, not JSON, and a `fetch`-based typed client reads a
 * response body as JSON.
 */
/**
 * How long a run's event stream may send NOTHING AT ALL before the console
 * treats it as dead.
 *
 * 🚨 The server sends a `: waiting` keep-alive every `RunEventPollInterval`
 * (250ms by default) for as long as a run is going, so silence this long means
 * the connection died without saying so — a laptop that slept, a proxy that
 * timed out, a network that went away mid-body. None of those throw: the
 * reader simply waits forever, and the screen sat on "Waiting for events…"
 * with no way for the reader to tell it apart from a run still working
 *
 * The threshold has to clear the server's keep-alive interval with room for a
 * slow link. It is generous on purpose: cutting a healthy run off is worse
 * than noticing a dead one late.
 */
export const STREAM_IDLE_TIMEOUT_MS = 30_000;

export async function openStream(
  path: string,
  init?: RequestInit & { lastEventId?: string },
): Promise<Response> {
  const headers: Record<string, string> = {
    Accept: 'text/event-stream',
    ...authHeaders(),
    ...(init?.headers as Record<string, string> | undefined),
  };

  if (init?.lastEventId !== undefined) {
    headers['Last-Event-ID'] = init.lastEventId;
  }

  // A stream is a request like any other: without the header it would follow the operator's own tenant while the
  // screen above it shows another one.
  const targetTenant = getTargetTenant();
  const targetTenantHeader = getProtocol().targetTenantHeader;

  if (targetTenant !== null && headers[targetTenantHeader] === undefined) {
    headers[targetTenantHeader] = targetTenant;
  }

  const response = await fetch(apiUrl(path), { ...init, headers });

  if (!response.ok) {
    throw await toError(response);
  }

  return response;
}

export { TraconError };
export type { RunEvent, RunEventType } from './run-event';
