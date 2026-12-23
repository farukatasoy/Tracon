import { useQueries, type UseQueryResult } from '@tanstack/react-query';
import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { client, unwrap } from '../../../lib/api';
import { useT } from '../../../lib/i18n';
import { Button, Select, TextInput } from '../../../components/ui';
import type { McpServerDefinition } from '../../../lib/server-types';
import { isIncompleteResource, type McpResourceRow } from '../advanced-fields';
import type { FormState } from '../model';

type ListedResource = { uri: string; name: string };

/**
 * The MCP resources the agent reads into its context: a server and a URI per row.
 *
 * The URI is a choice from what the server publishes. When the list does not come - the server is down,
 * or not registered - the row takes the URI as text, so an unreachable server never keeps the agent
 * from being edited.
 */
export function McpResourcesField({
  form,
  setForm,
  servers,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
  servers: UseQueryResult<McpServerDefinition[]>;
}): ReactNode {
  const t = useT();
  const known = new Set((servers.data ?? []).map((server) => server.name));
  const asked = [...new Set(form.mcpResources.map((row) => row.server).filter((server) => known.has(server)))];

  // One request per server named in a row, and none for a name still being typed.
  const lists = useQueries({
    queries: asked.map((name) => ({
      queryKey: ['mcp-resources', name],
      queryFn: () =>
        unwrap(client.GET('/api/mcp-servers/{name}/resources', { params: { path: { name } } })) as Promise<ListedResource[]>,
      retry: false,
    })),
  });
  const listOf = (server: string): ListedResource[] | null => {
    const data = lists[asked.indexOf(server)]?.data;

    return Array.isArray(data) && data.length > 0 ? data : null;
  };
  const unlisted = lists.some((list) => list.isError);

  const change = (index: number, patch: Partial<McpResourceRow>): void =>
    setForm({
      ...form,
      mcpResources: form.mcpResources.map((row, position) => (position === index ? { ...row, ...patch } : row)),
    });

  return (
    <div role="group" aria-label={t('agentEditor.mcpResources')}>
      <p className="mb-1 text-xs font-medium text-muted">{t('agentEditor.mcpResources')}</p>
      <div className="flex flex-col gap-2">
        <datalist id="mcp-resource-servers">
          {(servers.data ?? []).map((server) => (
            <option key={server.name} value={server.name} />
          ))}
        </datalist>
        {form.mcpResources.map((row, index) => {
          const listed = listOf(row.server);
          const incomplete = isIncompleteResource(row);
          const serverMissing = incomplete && row.server.trim().length === 0 ? true : undefined;
          const uriMissing = incomplete && row.uri.trim().length === 0 ? true : undefined;

          return (
            <div key={index} className="flex flex-col gap-1">
              <div className="flex flex-col gap-2 sm:flex-row sm:items-center">
                <TextInput
                  className="sm:w-40"
                  value={row.server}
                  list="mcp-resource-servers"
                  aria-label={t('agentEditor.mcpResourceServer')}
                  aria-invalid={serverMissing}
                  placeholder={t('agentEditor.mcpResourceServer')}
                  data-testid={`mcp-resource-server-${index}`}
                  onChange={(event) => change(index, { server: event.target.value })}
                />
                <div className="min-w-0 flex-1">
                  {listed === null ? (
                    <TextInput
                      value={row.uri}
                      aria-label={t('agentEditor.mcpResourceUri')}
                      aria-invalid={uriMissing}
                      placeholder={t('agentEditor.mcpResourceUri')}
                      data-testid={`mcp-resource-uri-${index}`}
                      onChange={(event) => change(index, { uri: event.target.value })}
                    />
                  ) : (
                    <Select
                      ariaLabel={t('agentEditor.mcpResourceUri')}
                      aria-invalid={uriMissing}
                      testId={`mcp-resource-uri-${index}`}
                      value={row.uri}
                      onChange={(uri) => change(index, { uri })}
                    >
                      <option value="">{t('agentEditor.mcpResourceChoose')}</option>
                      {/* A stored URI the server no longer lists stays a choice, so a save keeps it. */}
                      {row.uri.length > 0 && !listed.some((resource) => resource.uri === row.uri) && (
                        <option value={row.uri}>{row.uri}</option>
                      )}
                      {listed.map((resource) => (
                        <option key={resource.uri} value={resource.uri}>
                          {resource.name} - {resource.uri}
                        </option>
                      ))}
                    </Select>
                  )}
                </div>
                <Button
                  type="button"
                  tone="ghost"
                  testId={`remove-mcp-resource-${index}`}
                  onClick={() => setForm({ ...form, mcpResources: form.mcpResources.filter((_, position) => position !== index) })}
                >
                  {t('agentEditor.removeMcpResource')}
                </Button>
              </div>
            {incomplete && (
              <p role="alert" className="text-xs text-danger">
                {t('agentEditor.mcpResourceIncomplete')}
              </p>
            )}
            </div>
          );
        })}
        {unlisted && (
          <p className="text-sm text-muted" data-testid="mcp-resources-unlisted">
            {t('agentEditor.mcpResourcesUnlisted')}
          </p>
        )}
        <Button
          type="button"
          testId="add-mcp-resource"
          className="self-start"
          onClick={() => setForm({ ...form, mcpResources: [...form.mcpResources, { server: '', uri: '', source: null }] })}
        >
          {t('agentEditor.addMcpResource')}
        </Button>
      </div>
      <p className="mt-1 text-xs text-subtle">{t('agentEditor.mcpResourcesHint')}</p>
    </div>
  );
}
