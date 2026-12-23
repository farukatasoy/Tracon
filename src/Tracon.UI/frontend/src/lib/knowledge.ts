import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { TraconError, client, unwrap } from './api';
import type { KnowledgeCollectionSummary } from './server-types';

/** True when the server answered `501`: it has no vector search store or no embedding generator. */
export function isKnowledgeNotEnabled(error: unknown): boolean {
  return error instanceof TraconError && error.status === 501;
}

/**
 * The knowledge collections of the current tenant, shared by the knowledge screen and the agent editor.
 *
 * A `501` is an answer about the setup, not a failure, so it is not retried.
 */
export function useKnowledgeCollections(enabled = true): UseQueryResult<KnowledgeCollectionSummary[]> {
  return useQuery({
    queryKey: ['knowledge'],
    queryFn: () => unwrap(client.GET('/api/knowledge')) as Promise<KnowledgeCollectionSummary[]>,
    retry: (failures, error) => !(error instanceof TraconError && (error.status < 500 || error.status === 501)) && failures < 2,
    enabled,
  });
}
