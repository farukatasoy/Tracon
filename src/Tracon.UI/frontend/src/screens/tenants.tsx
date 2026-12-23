import { useId, useState, type FormEvent, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { TenantDescriptor, TraconMetaResponse as Meta } from '@tracon/client';
import { client, ownTenantHeaders, unwrap, unwrapAs } from '../lib/api';
import { useT } from '../lib/i18n';
import { Link } from '../lib/router';
import { TENANT_DIRECTORY_KEY, isTenantId } from '../lib/tenant';
import { useReadOnlyTarget } from '../components/tenant-switcher';
import {
  Button,
  Empty,
  ErrorNote,
  Field,
  Loading,
  Mono,
  PageHeader,
  Panel,
  Table,
  Td,
  TextInput,
  Th,
  Unauthorized,
} from '../components/ui';

/**
 * The installation's tenant records, for a platform administrator.
 *
 * A record gives a tenant key its display name and puts the tenant on the list that remote MCP tool discovery, the
 * built-in retention fan-out and the quota usage metric read. Adding one creates no tenant and removing one deletes
 * neither the tenant nor its data, but it does take the tenant off that list, so the screen says what stops before the
 * button is pressed. The removal is one click: the same key and name can be entered again. Every request names its
 * tenant in the route, so it goes as the operator's own tenant, also while the console visits another one.
 */
export function TenantsScreen({ meta }: { meta: Meta }): ReactNode {
  const t = useT();

  return (
    <>
      <PageHeader title={t('nav.tenants')} description={t('tenantRecords.description')} />
      {meta.roles.canAdministerPlatform ? (
        <TenantRecords />
      ) : (
        <Panel>
          <Unauthorized requires="platform" />
        </Panel>
      )}
    </>
  );
}

const RECORDS_KEY = ['tenant-records'] as const;

function TenantRecords(): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  // The tenant panel of Settings refuses a read-only visit, so the records offer no way to it then.
  const readOnly = useReadOnlyTarget();
  const consequenceId = useId();

  const records = useQuery({
    queryKey: RECORDS_KEY,
    queryFn: () => unwrapAs<TenantDescriptor[]>()(client.GET('/api/tenants', { headers: ownTenantHeaders() })),
  });

  // The switcher lists the same records by default, so both are read again after a write.
  const refresh = (): Promise<unknown> =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: RECORDS_KEY }),
      queryClient.invalidateQueries({ queryKey: [TENANT_DIRECTORY_KEY] }),
    ]);

  const remove = useMutation({
    mutationFn: (slug: string) =>
      unwrap(client.DELETE('/api/tenants/{slug}', { params: { path: { slug } }, headers: ownTenantHeaders() })),
    onSettled: refresh,
  });

  const list = records.data ?? [];

  return (
    <div className="flex flex-col gap-4">
      <AddRecord records={list} onSaved={refresh} />

      <Panel title={t('tenantRecords.list')}>
        {records.isPending && <Loading rows={3} />}
        {records.isError && (
          <div className="p-4">
            <ErrorNote error={records.error} onRetry={() => void records.refetch()} />
          </div>
        )}
        {records.isSuccess &&
          (list.length === 0 ? (
            <Empty title={t('tenantRecords.empty.title')}>{t('tenantRecords.empty.body')}</Empty>
          ) : (
            <>
              <p id={consequenceId} className="px-4 py-2.5 text-xs text-muted" data-testid="tenant-records-consequence">
                {t('tenantRecords.remove.consequence')}
              </p>
              <Table label={t('tenantRecords.list')}>
                <thead>
                  <tr>
                    <Th>{t('tenantRecords.key')}</Th>
                    <Th>{t('tenantRecords.name')}</Th>
                    <Th />
                  </tr>
                </thead>
                <tbody>
                  {list.map((record) => (
                    <RecordRow
                      key={record.slug}
                      record={record}
                      removing={remove.isPending && remove.variables === record.slug}
                      onRemove={() => remove.mutate(record.slug)}
                      onSaved={refresh}
                      settings={!readOnly}
                      consequenceId={consequenceId}
                    />
                  ))}
                </tbody>
              </Table>
            </>
          ))}
        {remove.isError && (
          <div className="px-4 py-3">
            <ErrorNote error={remove.error} />
          </div>
        )}
      </Panel>
    </div>
  );
}

function saveRecord(slug: string, displayName: string): Promise<unknown> {
  return unwrap(
    client.PUT('/api/tenants/{slug}', {
      params: { path: { slug } },
      body: { displayName },
      headers: ownTenantHeaders(),
    }),
  );
}

function AddRecord({
  records,
  onSaved,
}: {
  records: TenantDescriptor[];
  onSaved: () => Promise<unknown>;
}): ReactNode {
  const t = useT();
  const [key, setKey] = useState('');
  const [name, setName] = useState('');

  // The server stores a key in lower case, so 'Acme' and 'acme' name one record.
  const slug = key.trim().toLowerCase();
  const invalid = slug !== '' && !isTenantId(slug);
  const taken = records.some((record) => record.slug === slug);

  const add = useMutation({
    mutationFn: () => saveRecord(slug, name.trim()),
    onSuccess: async () => {
      setKey('');
      setName('');
      await onSaved();
    },
  });

  const submit = (event: FormEvent): void => {
    event.preventDefault();

    if (slug !== '' && !invalid && !taken && !add.isPending) {
      add.mutate();
    }
  };

  return (
    <Panel title={t('tenantRecords.add.title')}>
      <form className="grid gap-3 p-4 sm:grid-cols-[1fr_1fr_auto] sm:items-end" onSubmit={submit}>
        <Field label={t('tenantRecords.key')} error={invalid ? t('tenantRecords.key.invalid') : undefined}>
          {(ids) => (
            <TextInput
              {...ids}
              value={key}
              autoComplete="off"
              spellCheck={false}
              data-testid="tenant-record-key"
              onChange={(event) => setKey(event.target.value)}
            />
          )}
        </Field>
        <Field label={t('tenantRecords.name')}>
          {(ids) => (
            <TextInput
              {...ids}
              value={name}
              data-testid="tenant-record-name"
              onChange={(event) => setName(event.target.value)}
            />
          )}
        </Field>
        <Button
          type="submit"
          tone="primary"
          testId="tenant-record-add"
          busy={add.isPending}
          disabled={slug === '' || invalid || taken}
        >
          {t('tenantRecords.add')}
        </Button>
      </form>
      {taken && (
        <p className="px-4 pb-3 text-sm text-muted" data-testid="tenant-record-taken">
          {t('tenantRecords.taken', { key: slug })}
        </p>
      )}
      {add.isError && (
        <div className="px-4 pb-3">
          <ErrorNote error={add.error} />
        </div>
      )}
    </Panel>
  );
}

function RecordRow({
  record,
  removing,
  onRemove,
  onSaved,
  settings,
  consequenceId,
}: {
  record: TenantDescriptor;
  removing: boolean;
  onRemove: () => void;
  onSaved: () => Promise<unknown>;
  /** Whether the row links to the tenant panel. */
  settings: boolean;
  /** The text on the screen that says what removing a record stops. */
  consequenceId: string;
}): ReactNode {
  const t = useT();
  const [draft, setDraft] = useState<string | null>(null);

  const rename = useMutation({
    mutationFn: (displayName: string) => saveRecord(record.slug, displayName),
    onSuccess: async () => {
      await onSaved();
      setDraft(null);
    },
  });

  return (
    <tr data-testid={`tenant-record-row-${record.slug}`}>
      <Td>
        <Mono>{record.slug}</Mono>
      </Td>
      <Td>
        {draft === null ? (
          record.displayName
        ) : (
          <form
            className="flex flex-wrap items-center gap-1.5"
            onSubmit={(event) => {
              event.preventDefault();

              if (!rename.isPending) {
                // As typed: a rename saved without a change must send the stored name back unchanged.
                rename.mutate(draft);
              }
            }}
          >
            <TextInput
              value={draft}
              autoFocus
              aria-label={t('tenantRecords.rename.label', { key: record.slug })}
              data-testid="tenant-rename-input"
              className="w-56"
              onChange={(event) => setDraft(event.target.value)}
            />
            <Button type="submit" tone="primary" testId="tenant-rename-save" busy={rename.isPending}>
              {t('common.save')}
            </Button>
            <Button
              tone="ghost"
              onClick={() => {
                setDraft(null);
                rename.reset();
              }}
            >
              {t('common.cancel')}
            </Button>
            {rename.isError && <ErrorNote error={rename.error} />}
          </form>
        )}
      </Td>
      <Td>
        <div className="flex flex-wrap items-center justify-end gap-2">
          {settings && (
            <Link to={`settings?tenant=${encodeURIComponent(record.slug)}`} testId={`tenant-settings-${record.slug}`}>
              {t('tenantRecords.settings')}
            </Link>
          )}
          {draft === null && (
            <Button tone="ghost" testId={`tenant-rename-${record.slug}`} onClick={() => setDraft(record.displayName)}>
              {t('tenantRecords.rename')}
            </Button>
          )}
          <Button
            tone="danger"
            testId={`tenant-remove-${record.slug}`}
            aria-describedby={consequenceId}
            busy={removing}
            onClick={onRemove}
          >
            {t('tenantRecords.remove')}
          </Button>
        </div>
      </Td>
    </tr>
  );
}
