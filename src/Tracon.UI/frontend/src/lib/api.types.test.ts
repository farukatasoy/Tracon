import { afterEach, describe, expect, it } from 'vitest';
import { fixture, installApiMock } from '../test/api-fixtures';
import { client, unwrap, unwrapAs } from './api';
import type { AgentDescriptor, JudgeRunResponse, RunScore, RunStatistics } from './server-types';

/**
 * Type cases for `unwrapAs`, checked by `tsc --noEmit` and never run. The calls use the generated client, so they
 * fail to compile against the response the server really documents, not against a copy of it.
 *
 * A line marked `@ts-expect-error` is a declared type the response cannot be: when the constraint on `unwrapAs` stops
 * holding, the line compiles, the marker is unused and `tsc` fails.
 */
export function typeCases(): void {
  const judge = () => client.POST('/api/runs/{runId}/judge', { params: { path: { runId: 'r' } } });
  const agents = () => client.GET('/api/agents');
  const stats = () => client.GET('/api/stats', { params: { query: {} } });
  const removeQuota = () => client.DELETE('/api/quotas/{id}', { params: { path: { id: 'q' } } });

  // A legitimate narrowing: the console's type is the generated one with its fields made required.
  void unwrapAs<JudgeRunResponse>()(judge());
  void unwrapAs<AgentDescriptor[]>()(agents());
  void unwrapAs<RunStatistics>()(stats());

  // A list declared for an endpoint that answers an object whose fields are all optional. This is the defect the
  // constraint exists for: the screen read `length` of the object and drew nothing.
  // @ts-expect-error -- the judge endpoint answers `{ scores, failures }`
  void unwrapAs<RunScore[]>()(judge());

  // An object declared for an endpoint that answers a list.
  // @ts-expect-error -- the agent endpoint answers a list
  void unwrapAs<AgentDescriptor>()(agents());

  // A list declared for an endpoint that answers one object.
  // @ts-expect-error -- the statistics endpoint answers one object
  void unwrapAs<RunStatistics[]>()(stats());

  // A field declared with a type the server does not send.
  // @ts-expect-error -- `totalRuns` is a number on the wire
  void unwrapAs<{ totalRuns: boolean }>()(stats());

  // A body declared for an endpoint that answers `204 No Content`.
  // @ts-expect-error -- there is no body to declare a type for
  void unwrapAs<RunStatistics>()(removeQuota());

  // Without a declared type, `unwrap` keeps what the schema says.
  void unwrap(removeQuota());
}

describe('unwrapAs', () => {
  let restore = (): void => {};

  afterEach(() => restore());

  it('resolves to the body of the response', async () => {
    restore = installApiMock([fixture('GET', 'api/agents', [{ name: 'support' }])]);

    const agents = await unwrapAs<AgentDescriptor[]>()(client.GET('/api/agents'));

    expect(agents.map((agent) => agent.name)).toEqual(['support']);
  });

  it('rejects with the error the client raises for a failed call', async () => {
    restore = installApiMock([fixture('GET', 'api/agents', { title: 'Forbidden' }, 403)]);

    await expect(unwrapAs<AgentDescriptor[]>()(client.GET('/api/agents'))).rejects.toMatchObject({ status: 403 });
  });
});
