import { useSyncExternalStore } from 'react';
import type { QueryClient } from '@tanstack/react-query';

/**
 * The tenant a platform operator is looking at, when it is not the operator's own.
 *
 * Kept in `sessionStorage`: a reload stays in the tenant the operator chose, and a new tab or a new session starts in
 * the operator's own tenant, so nobody lands in a customer's data by reopening the console tomorrow. Every request of
 * the console carries it as the `X-Tracon-Target-Tenant` header (`lib/api.ts`); the server decides whether the caller
 * may (403 otherwise). Nothing here is a security boundary.
 */
const STORAGE_KEY = 'tracon.targetTenant';

/** The same alphabet and length the server accepts; anything else would only earn a 400. */
const TENANT_ID = /^[a-zA-Z0-9_.-]{1,64}$/;

const listeners = new Set<() => void>();

let target: string | null = normalize(read());

function read(): string | null {
  try {
    return window.sessionStorage.getItem(STORAGE_KEY);
  } catch {
    return null;
  }
}

function write(value: string | null): void {
  try {
    if (value === null) {
      window.sessionStorage.removeItem(STORAGE_KEY);
    } else {
      window.sessionStorage.setItem(STORAGE_KEY, value);
    }
  } catch {
    // Storage may be unavailable; the in-memory value still works for this tab.
  }
}

function normalize(value: string | null | undefined): string | null {
  const trimmed = value?.trim() ?? '';

  return TENANT_ID.test(trimmed) ? trimmed.toLowerCase() : null;
}

/** Says whether a typed value can name a tenant at all. */
export function isTenantId(value: string): boolean {
  return normalize(value) !== null;
}

/** The target tenant, or `null` for the operator's own. */
export function getTargetTenant(): string | null {
  return target;
}

/**
 * Moves the console to another tenant (or back, with `null`), and drops everything the previous tenant answered.
 *
 * 🚨 Cancelled and reset, not merely refetched: a cached run list of the previous tenant would otherwise flash on the
 * next screen, and an answer still in flight would land in the new tenant's cache.
 */
export async function switchTenant(queryClient: QueryClient, value: string | null): Promise<void> {
  const next = normalize(value);

  if (next === target) {
    return;
  }

  // The tenant list names tenants and belongs to none of them; everything else is one tenant's answer.
  const filters = { predicate: (query: { queryKey: readonly unknown[] }) => query.queryKey[0] !== TENANT_DIRECTORY_KEY };

  await queryClient.cancelQueries(filters);
  target = next;
  write(next);

  for (const listener of listeners) {
    listener();
  }

  await queryClient.resetQueries(filters);
}

/** The query key of the tenant list (`GET /api/tenants/directory`). */
export const TENANT_DIRECTORY_KEY = 'tenant-directory';

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => listeners.delete(listener);
}

/** The target tenant, re-rendering when it changes. */
export function useTargetTenant(): string | null {
  return useSyncExternalStore(subscribe, getTargetTenant, getTargetTenant);
}
