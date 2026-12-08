import { describe, expect, it, vi } from 'vitest';
import { TraconError } from '../src/error.js';
import { createTraconClient } from '../src/client.js';

function okResponse(): Response {
  return new Response(JSON.stringify([]), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

describe('token', () => {
  it('sends a static token as a bearer header', async () => {
    let authorization: string | null = null;
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      token: 'secret-token',
      fetch: async (request) => {
        authorization = request.headers.get('Authorization');
        return okResponse();
      },
    });

    await client.GET('/api/agents');

    expect(authorization).toBe('Bearer secret-token');
  });

  it('calls a token function per request', async () => {
    let calls = 0;
    const headers: (string | null)[] = [];
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      token: () => `token-${++calls}`,
      fetch: async (request) => {
        headers.push(request.headers.get('Authorization'));
        return okResponse();
      },
    });

    await client.GET('/api/agents');
    await client.GET('/api/agents');

    expect(headers).toEqual(['Bearer token-1', 'Bearer token-2']);
  });

  it('sends no Authorization header when no token is configured', async () => {
    let authorization: string | null = 'unset';
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      fetch: async (request) => {
        authorization = request.headers.get('Authorization');
        return okResponse();
      },
    });

    await client.GET('/api/agents');

    expect(authorization).toBeNull();
  });

  it('sends no Authorization header when the token function returns null', async () => {
    let authorization: string | null = 'unset';
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      token: () => null,
      fetch: async (request) => {
        authorization = request.headers.get('Authorization');
        return okResponse();
      },
    });

    await client.GET('/api/agents');

    expect(authorization).toBeNull();
  });
});

describe('onUnauthorized', () => {
  it('is called on a 401 response, which still rejects with TraconError', async () => {
    const onUnauthorized = vi.fn();
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      onUnauthorized,
      fetch: async () =>
        new Response(JSON.stringify({ title: 'Unauthorized' }), {
          status: 401,
          headers: { 'Content-Type': 'application/problem+json' },
        }),
    });

    await expect(client.GET('/api/agents')).rejects.toBeInstanceOf(TraconError);
    expect(onUnauthorized).toHaveBeenCalledOnce();
  });

  it('says which token the failed request carried', async () => {
    const tokens: (string | null)[] = [];
    let current: string | null = null;
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      token: () => current,
      onUnauthorized: ({ token }) => tokens.push(token),
      fetch: async () => new Response(null, { status: 401 }),
    });

    await expect(client.GET('/api/agents')).rejects.toBeInstanceOf(TraconError);

    current = 'wrong-token';
    await expect(client.GET('/api/agents')).rejects.toBeInstanceOf(TraconError);

    expect(tokens).toEqual([null, 'wrong-token']);
  });

  it('reports the token the request was sent with, not the one set when the answer arrives', async () => {
    let current: string | null = null;
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      token: () => current,
      onUnauthorized: ({ token }) => reported.push(token),
      fetch: async () => {
        // The token changes while the request is in flight, as it does when the user signs in
        // while the anonymous probe is still waiting for its answer.
        current = 'typed-later';
        return new Response(null, { status: 401 });
      },
    });
    const reported: (string | null)[] = [];

    await expect(client.GET('/api/agents')).rejects.toBeInstanceOf(TraconError);

    expect(reported).toEqual([null]);
  });

  it('is not called on a non-401 error', async () => {
    const onUnauthorized = vi.fn();
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      onUnauthorized,
      fetch: async () => new Response(null, { status: 500 }),
    });

    await expect(client.GET('/api/agents')).rejects.toBeInstanceOf(TraconError);
    expect(onUnauthorized).not.toHaveBeenCalled();
  });
});

describe('cancellation', () => {
  it('propagates an AbortSignal through to the underlying fetch', async () => {
    const controller = new AbortController();
    let observedSignal: AbortSignal | null | undefined;

    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      fetch: async (request) => {
        observedSignal = request.signal;
        return okResponse();
      },
    });

    await client.GET('/api/agents', { signal: controller.signal });

    expect(observedSignal?.aborted).toBe(false);
    controller.abort();
    expect(observedSignal?.aborted).toBe(true);
  });

  it('rejects when the signal is already aborted', async () => {
    const controller = new AbortController();
    controller.abort();

    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      fetch: async (request) => {
        if (request.signal.aborted) {
          throw new DOMException('The operation was aborted.', 'AbortError');
        }
        return okResponse();
      },
    });

    await expect(client.GET('/api/agents', { signal: controller.signal })).rejects.toMatchObject({
      name: 'AbortError',
    });
  });
});

describe('subsystem failure', () => {
  it('propagates a network failure as-is, not as a TraconError', async () => {
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      fetch: async () => {
        throw new TypeError('fetch failed');
      },
    });

    await expect(client.GET('/api/agents')).rejects.toBeInstanceOf(TypeError);
  });
});

describe('targetTenant', () => {
  function capture(): { headers: (string | null)[]; fetch: typeof globalThis.fetch } {
    const headers: (string | null)[] = [];

    return {
      headers,
      fetch: async (request) => {
        headers.push((request as Request).headers.get('X-Tracon-Target-Tenant'));
        return okResponse();
      },
    };
  }

  it('sends no header when no target tenant is configured', async () => {
    const probe = capture();
    const client = createTraconClient({ baseUrl: 'https://example.test/tracon', fetch: probe.fetch });

    await client.GET('/api/agents');

    expect(probe.headers).toEqual([null]);
  });

  it('reads a target tenant function per request and skips an empty answer', async () => {
    const probe = capture();
    let target: string | null = 'globex';
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      targetTenant: () => target,
      fetch: probe.fetch,
    });

    await client.GET('/api/agents');
    target = null;
    await client.GET('/api/agents');
    target = '';
    await client.GET('/api/agents');

    expect(probe.headers).toEqual(['globex', null, null]);
  });

  it('sends the target tenant in the header an installation with its own identity reads', async () => {
    const names: string[][] = [];
    let header = 'X-Acme-Target-Tenant';
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      targetTenant: 'globex',
      targetTenantHeader: () => header,
      fetch: async (request) => {
        names.push([...(request as Request).headers.keys()].filter((name) => name.endsWith('-target-tenant')));
        return okResponse();
      },
    });

    await client.GET('/api/agents');
    header = '';
    await client.GET('/api/agents');

    // Header names are case-insensitive and read back in lower case; an empty name falls back to the default one.
    expect(names).toEqual([['x-acme-target-tenant'], ['x-tracon-target-tenant']]);
  });

  it('keeps a value the request set itself', async () => {
    const probe = capture();
    const client = createTraconClient({
      baseUrl: 'https://example.test/tracon',
      targetTenant: 'globex',
      fetch: probe.fetch,
    });

    await client.GET('/api/agents', { headers: { 'X-Tracon-Target-Tenant': 'acme' } });

    expect(probe.headers).toEqual(['acme']);
  });
});
