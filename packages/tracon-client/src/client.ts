import createClient, { type Client, type Middleware } from 'openapi-fetch';
import type { paths } from './schema.js';
import { TraconError } from './error.js';

/** Options for {@link createTraconClient}. */
export interface TraconClientOptions {
  /** Application root plus the prefix passed to `MapTracon` (default `/tracon`). */
  baseUrl: string;
  /** Bearer token, or a function that supplies one per request. */
  token?: string | (() => string | null);
  /**
   * Called when the server answers 401 — the caller decides what "reject the token" means.
   *
   * The argument names the token the failed request was sent with (`null` when it carried none). An answer
   * can arrive after the token changed: a request sent without a token, or with the previous one, says nothing
   * about the token that is current now, so drop a stored token only when it equals `token`.
   */
  onUnauthorized?: (context: UnauthorizedContext) => void;
  /**
   * The tenant a platform operator acts on, or a function that supplies it per request; sent as the
   * `X-Tracon-Target-Tenant` header ({@link TARGET_TENANT_HEADER}).
   *
   * Leave it unset (or return `null` or an empty string) to act on the caller's own tenant. The server honours the
   * header only on the management API, only while the installation's `CrossTenantAccess` is on, and only for a caller
   * with platform authority; otherwise it answers 403. A request that already sets the header keeps its own value.
   */
  targetTenant?: string | (() => string | null);
  /**
   * The name of the header {@link TraconClientOptions.targetTenant} travels in, or a function that supplies it per
   * request. Defaults to {@link TARGET_TENANT_HEADER}. An installation that names its own identity
   * (`Tracon:Identity:Name`) reads another name, such as `X-Acme-Target-Tenant`; a signed-in caller reads it from
   * `GET /api/meta` (`protocol.targetTenantHeader`).
   */
  targetTenantHeader?: string | (() => string);
  /** Custom fetch, defaults to `globalThis.fetch`. */
  fetch?: typeof globalThis.fetch;
}

/** The request header that names the tenant a platform operator acts on, under the default identity. */
export const TARGET_TENANT_HEADER = 'X-Tracon-Target-Tenant';

/** What {@link TraconClientOptions.onUnauthorized} is told about the request that was refused. */
export interface UnauthorizedContext {
  /** The bearer token the refused request carried, or `null` when it carried none. */
  token: string | null;
}

/** A client typed against every Tracon management API path. */
export type TraconClient = Client<paths>;

interface ProblemDetailsBody {
  title?: string;
  detail?: string;
}

/**
 * Creates a typed client that throws {@link TraconError} on a failed
 * response.
 *
 * This layer stores no token itself — the caller's own token store (or a
 * closure over one) is passed as `token`, and this layer only reads it. It
 * does not translate `title`/`detail`: they come from the server and
 * are shown verbatim.
 */
export function createTraconClient(options: TraconClientOptions): TraconClient {
  const client = createClient<paths>({
    baseUrl: options.baseUrl,
    fetch: options.fetch,
  });

  const middleware: Middleware = {
    onRequest({ request }) {
      const token = typeof options.token === 'function' ? options.token() : options.token;

      if (token) {
        request.headers.set('Authorization', `Bearer ${token}`);
      }

      const targetTenant =
        typeof options.targetTenant === 'function' ? options.targetTenant() : options.targetTenant;

      if (targetTenant) {
        const header = targetTenantHeaderName(options);

        if (!request.headers.has(header)) {
          request.headers.set(header, targetTenant);
        }
      }

      return request;
    },
    async onResponse({ request, response }) {
      if (response.ok) {
        return response;
      }

      if (response.status === 401) {
        // The token was rejected. The caller decides what that means (drop it,
        // prompt again); this layer still throws below so the failed call does
        // not silently resolve with no data.
        options.onUnauthorized?.({ token: sentToken(request) });
      }

      let title = `HTTP ${response.status}`;
      let detail: string | null = null;

      try {
        const body = (await response.clone().json()) as ProblemDetailsBody;

        title = body.title ?? title;
        detail = body.detail ?? null;
      } catch {
        // A body that is not problem+json leaves the status line as the message.
      }

      throw new TraconError(response.status, title, detail);
    },
  };

  client.use(middleware);

  return client;
}

const BEARER_PREFIX = 'Bearer ';

/** The token a request was sent with, read from the request itself: the token store may have moved on since. */
function sentToken(request: Request): string | null {
  const header = request.headers.get('Authorization');

  return header !== null && header.startsWith(BEARER_PREFIX) ? header.slice(BEARER_PREFIX.length) : null;
}

/** The target tenant header name in effect for the given options. */
function targetTenantHeaderName(options: TraconClientOptions): string {
  const header =
    typeof options.targetTenantHeader === 'function' ? options.targetTenantHeader() : options.targetTenantHeader;

  return header && header.length > 0 ? header : TARGET_TENANT_HEADER;
}
