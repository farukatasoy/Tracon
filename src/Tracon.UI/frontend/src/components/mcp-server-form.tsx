import { useState, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { client, ownTenantHeaders, unwrap } from '../lib/api';
import { useT } from '../lib/i18n';
import {
  HeaderEditor,
  HostChangeWarning,
  NO_STORED_HEADERS,
  headerDraft,
  headerDraftProblem,
  headerFields,
  type HeaderDraft,
  type StoredHeaders,
} from './header-editor';
import { Button, ErrorNote, Field, Mono, Select, TextInput } from './ui';
import type { McpOAuthClientRegistration, McpServerRequest, McpTransportMode } from '@tracon/client';
import type { McpServerDefinition } from '../lib/server-types';

/** Everything a save replaces. The two header maps are apart: a map left out of the request is kept. */
export type McpServerFields = Omit<McpServerRequest, 'headers' | 'headerConfigurationKeys'>;

const NEW_SERVER: McpServerFields = {
  description: '',
  endpoint: '',
  transport: 'StreamableHttp',
  enabled: true,
  requiresApproval: true,
  oauthEnabled: false,
  oauthClientRegistration: 'PreRegistered',
  oauthClientId: '',
  oauthClientSecretConfigurationKey: '',
  oauthScopes: '',
};

/** A stored server's own fields, as a save that changes nothing sends them back. */
export function serverFields(server: McpServerDefinition): McpServerFields {
  return {
    description: server.description ?? null,
    endpoint: server.endpoint,
    transport: server.transport,
    enabled: server.enabled,
    requiresApproval: server.requiresApproval,
    oauthEnabled: server.oauthEnabled,
    oauthClientRegistration: server.oauthClientRegistration,
    oauthClientId: server.oauthClientId ?? null,
    oauthClientSecretConfigurationKey: server.oauthClientSecretConfigurationKey ?? null,
    oauthScopes: server.oauthScopes ?? null,
    oauthAuthorizationMode: server.oauthAuthorizationMode,
    oauthIssuer: server.oauthIssuer ?? null,
  };
}

/**
 * The key of every write of a server. A write is pending until the list has been read again; until then no form is
 * opened and no row is switched, because both take their values from the list.
 */
export const MCP_SERVER_WRITE = ['mcp-server-write'] as const;

/** The one place a server is written: the form and the row switch both save the whole record. */
export function saveMcpServer(name: string, body: McpServerRequest): Promise<unknown> {
  return unwrap(client.PUT('/api/mcp-servers/{name}', { params: { path: { name } }, body }));
}

function requestBody(fields: McpServerFields, draft: HeaderDraft, stored: StoredHeaders): McpServerRequest {
  const oauth = fields.oauthEnabled === true;

  // A client ID metadata document has no registered id and no secret: the server refuses a save that sends
  // them, and a value typed before the kind was switched must not go along.
  const body =
    oauth && fields.oauthClientRegistration === 'ClientMetadataDocument'
      ? { ...fields, oauthClientId: null, oauthClientSecretConfigurationKey: null }
      : fields;

  return { ...body, ...headerFields(draft, stored, oauth) };
}

/**
 * The address the server publishes its client ID metadata document at, read from the document itself: what the
 * form shows is what the authorization server will be told. A `404` means the application does not publish it.
 */
function ClientDocumentAddress({ name }: { name: string }) {
  const t = useT();
  const named = /^[a-zA-Z0-9_-]+$/.test(name);
  const metadata = useQuery({
    queryKey: ['mcp-client-metadata', name],
    queryFn: () =>
      unwrap(
        client.GET('/api/mcp-servers/{name}/oauth/client-metadata', {
          params: { path: { name } },
          // The route belongs to no tenant, so a visited tenant is not sent with it.
          headers: ownTenantHeaders(),
        }),
      ),
    enabled: named,
    retry: false,
  });

  return (
    <Field
      label={t('mcp.oauthDocument')}
      hint={
        !named
          ? t('mcp.oauthDocumentNeedsName')
          : metadata.isError
            ? t('mcp.oauthDocumentUnavailable')
            : t('mcp.oauthDocumentHint')
      }
    >
      <TextInput value={named ? (metadata.data?.client_id ?? '') : ''} readOnly />
    </Field>
  );
}

/**
 * Adds a remote MCP server, or changes a stored one. It never asks for a secret: only the NAME of the
 * configuration key that holds one.
 */
export function McpServerForm({
  editing: opened,
  servers,
  onSaved,
  onCancel,
}: {
  /** The stored server the form changes; `null` adds one. */
  editing: McpServerDefinition | null;
  /** The stored list; `undefined` until it has answered. */
  servers: McpServerDefinition[] | undefined;
  onSaved: () => Promise<unknown>;
  onCancel: () => void;
}): ReactNode {
  const t = useT();
  // The record the form was opened on. The draft is made from it once, so everything the draft is compared with comes
  // from it too: a later value of the prop (the list read again, Edit pressed again) is not what is being edited.
  const [editing] = useState(opened);
  const stored: StoredHeaders = editing ?? NO_STORED_HEADERS;
  const [name, setName] = useState(editing?.name ?? '');
  const [fields, setFields] = useState<McpServerFields>(() => (editing === null ? NEW_SERVER : serverFields(editing)));
  const [headers, setHeaders] = useState(() => headerDraft(stored));
  const oauth = fields.oauthEnabled === true;
  const change = (patch: Partial<McpServerFields>): void => setFields((current) => ({ ...current, ...patch }));

  // The server saves by name: a new server under a stored name would replace that one.
  const nameTaken = editing === null && (servers?.some((server) => server.name === name) ?? false);
  const canSave = servers !== undefined && !nameTaken && headerDraftProblem(headers, oauth) === null;

  const save = useMutation({
    mutationKey: MCP_SERVER_WRITE,
    mutationFn: () => saveMcpServer(name, requestBody(fields, headers, stored)),
    onSuccess: onSaved,
  });
  const submit = (): void => {
    if (canSave) {
      save.mutate();
    }
  };

  return (
    <form
      className="grid gap-3 p-4 sm:grid-cols-2"
      onSubmit={(event) => {
        event.preventDefault();
        submit();
      }}
    >
      <Field
        label={t('common.name')}
        required
        hint={editing === null ? t('mcp.nameHint') : t('mcp.nameFixed')}
        error={nameTaken ? t('mcp.nameTaken') : undefined}
      >
        {(ids) => (
          <TextInput
            {...ids}
            value={name}
            required
            readOnly={editing !== null}
            pattern="[a-zA-Z0-9_\-]+"
            placeholder="github"
            onChange={(event) => setName(event.target.value)}
          />
        )}
      </Field>

      <Field label={t('mcp.endpoint')} required>
        <TextInput
          value={fields.endpoint}
          required
          type="url"
          autoFocus={editing !== null}
          placeholder="https://mcp.example.com/mcp"
          onChange={(event) => change({ endpoint: event.target.value })}
        />
      </Field>

      <div className="empty:hidden sm:col-span-2">
        <HostChangeWarning
          from={editing?.endpoint ?? null}
          to={fields.endpoint}
          draft={headers}
          stored={stored}
          oauth={oauth}
        />
      </div>

      <Field label={t('mcp.transport')}>
        <Select
          value={fields.transport ?? 'StreamableHttp'}
          onChange={(value) => change({ transport: value as McpTransportMode })}
        >
          <option value="StreamableHttp">Streamable HTTP</option>
          <option value="Sse">{t('mcp.sseLegacy')}</option>
        </Select>
      </Field>

      <Field label={t('common.description')}>
        <TextInput value={fields.description ?? ''} onChange={(event) => change({ description: event.target.value })} />
      </Field>

      <div className="flex items-end gap-4 sm:col-span-2">
        <label className="flex items-center gap-2 text-base">
          <input
            type="checkbox"
            checked={fields.enabled}
            onChange={(event) => change({ enabled: event.target.checked })}
          />
          {t('common.enabled')}
        </label>

        <label className="flex items-center gap-2 text-base">
          <input
            type="checkbox"
            checked={fields.requiresApproval}
            onChange={(event) => change({ requiresApproval: event.target.checked })}
          />
          {t('mcp.requireApproval')}
        </label>
      </div>

      <div className="border-t border-line pt-3 sm:col-span-2">
        <HeaderEditor
          draft={headers}
          onChange={setHeaders}
          stored={stored}
          oauth={oauth}
          keyPlaceholder="Tracon:McpSecrets:GithubToken"
        />
      </div>

      <div className="border-t border-line pt-3 sm:col-span-2">
        <label className="flex items-center gap-2 text-base font-medium">
          <input type="checkbox" checked={oauth} onChange={(event) => change({ oauthEnabled: event.target.checked })} />
          {t('mcp.oauth')}
        </label>
        <p className="mt-1 text-xs text-muted">
          {t('mcp.oauthNotice')} <Mono>Tracon:Mcp:OAuthCallbackBaseUri</Mono>.
        </p>
      </div>

      {oauth && (
        <>
          <Field label={t('mcp.oauthRegistration')}>
            <Select
              value={fields.oauthClientRegistration ?? 'PreRegistered'}
              onChange={(value) => change({ oauthClientRegistration: value as McpOAuthClientRegistration })}
            >
              <option value="PreRegistered">{t('mcp.oauthRegistrationPreRegistered')}</option>
              <option value="ClientMetadataDocument">{t('mcp.oauthRegistrationDocument')}</option>
            </Select>
          </Field>

          {fields.oauthClientRegistration === 'ClientMetadataDocument' ? (
            <ClientDocumentAddress name={name} />
          ) : (
            <>
              <Field label={t('mcp.oauthClientId')} required>
                <TextInput
                  value={fields.oauthClientId ?? ''}
                  required
                  onChange={(event) => change({ oauthClientId: event.target.value })}
                />
              </Field>

              <Field label={t('mcp.oauthSecretKey')} hint={t('mcp.oauthSecretKeyHint')}>
                <TextInput
                  value={fields.oauthClientSecretConfigurationKey ?? ''}
                  placeholder="Tracon:McpSecrets:GithubClientSecret"
                  onChange={(event) => change({ oauthClientSecretConfigurationKey: event.target.value })}
                />
              </Field>
            </>
          )}

          <Field label={t('mcp.oauthScopes')} hint={t('mcp.oauthScopesHint')}>
            <TextInput
              value={fields.oauthScopes ?? ''}
              placeholder="repo read:user"
              onChange={(event) => change({ oauthScopes: event.target.value })}
            />
          </Field>

          <Field label={t('mcp.oauthIssuer')} hint={t('mcp.oauthIssuerHint')}>
            <TextInput
              value={fields.oauthIssuer ?? ''}
              placeholder="https://login.example.com"
              onChange={(event) => change({ oauthIssuer: event.target.value })}
            />
          </Field>
        </>
      )}

      <div className="flex flex-wrap items-center gap-2 sm:col-span-2">
        <Button type="submit" tone="primary" busy={save.isPending} disabled={!canSave}>
          {t('common.save')}
        </Button>
        <Button tone="ghost" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        {save.isError && <ErrorNote error={save.error} onRetry={submit} />}
      </div>
    </form>
  );
}
