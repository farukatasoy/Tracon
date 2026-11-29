import { useMemo, useState, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import type { CurrentTenantResponse, TenantDirectoryEntry, TraconMetaResponse as Meta } from '@tracon/client';
import { TraconError, client, unwrap } from '../lib/api';
import { useT } from '../lib/i18n';
import { TENANT_DIRECTORY_KEY, isTenantId, switchTenant, useTargetTenant } from '../lib/tenant';
import { Dialog } from './dialog';
import { Badge, Button, TextInput, cx } from './ui';

/**
 * Who the console is talking as: the tenant the requests act on, the operator's own, and whether it may switch.
 *
 * Keyed by the target tenant, so the answer of one tenant is never read for another. The server answers with the
 * caller's own tenant and authority whether or not a target is sent, so this one query serves the switcher and the
 * banner.
 */
export function useCurrentTenant(): ReturnType<typeof useQuery<CurrentTenantResponse>> {
  const target = useTargetTenant();

  return useQuery({
    queryKey: ['tenant-current', target],
    queryFn: () => unwrap(client.GET('/api/tenants/current')) as Promise<CurrentTenantResponse>,
    retry: false,
  });
}

/**
 * The roles the screens act on while another tenant is shown read-only: nothing that writes.
 *
 * A courtesy, not the boundary. The server refuses every write in read-only mode with 403; this only keeps the buttons
 * that would earn that answer out of the way. Reading screens keep the operator's own roles.
 */
export function effectiveMeta(meta: Meta, readOnlyTarget: boolean): Meta {
  return readOnlyTarget ? { ...meta, roles: { ...meta.roles, canOperate: false, canAdminister: false } } : meta;
}

/** Says whether the console shows another tenant in read-only mode. */
export function useReadOnlyTarget(): boolean {
  const target = useTargetTenant();
  const current = useCurrentTenant();

  // Until the server has answered, a chosen target counts as read-only: a write button must not flash on.
  return target !== null && current.data?.crossTenantAccess !== 'ReadWrite';
}

/** The TopBar control. Renders nothing unless this caller may switch tenants, so a single-tenant console is unchanged. */
export function TenantSwitcher(): ReactNode {
  const t = useT();
  const target = useTargetTenant();
  const current = useCurrentTenant();
  const [open, setOpen] = useState(false);

  if (current.data?.canSwitchTenant !== true) {
    return null;
  }

  return (
    <>
      <Button testId="tenant-switcher" onClick={() => setOpen(true)} aria-expanded={open}>
        <span className="max-w-40 truncate font-mono text-2xs">
          {t('tenant.switch', { tenant: target ?? current.data.ownTenantId })}
        </span>
      </Button>
      {/* Portalled: the top bar's backdrop blur makes it the containing block of a fixed overlay, which would then
          cover only the bar's own height and swallow every click below it. */}
      {open && createPortal(
        <TenantDialog ownTenantId={current.data.ownTenantId} onClose={() => setOpen(false)} />,
        document.body,
      )}
    </>
  );
}

/** The tenant list, fetched only while the switcher is open. It names tenants, not data of one, so a switch keeps it. */
function directoryQuery(enabled: boolean) {
  return {
    queryKey: [TENANT_DIRECTORY_KEY],
    queryFn: () => unwrap(client.GET('/api/tenants/directory')) as Promise<TenantDirectoryEntry[]>,
    retry: false,
    staleTime: 60_000,
    enabled,
  };
}

function TenantDialog({ ownTenantId, onClose }: { ownTenantId: string; onClose: () => void }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const [text, setText] = useState('');

  const directory = useQuery(directoryQuery(true));

  const typed = text.trim().toLowerCase();
  const matches = useMemo(() => {
    const entries = directory.data ?? [];
    const filtered = typed.length === 0
      ? entries
      : entries.filter((entry) =>
          entry.tenantId.includes(typed) || (entry.displayName ?? '').toLowerCase().includes(typed));

    // The operator's own tenant first: it is the way back.
    return [...filtered].sort((a, b) => Number(b.tenantId === ownTenantId) - Number(a.tenantId === ownTenantId));
  }, [directory.data, typed, ownTenantId]);

  const listed = matches.some((entry) => entry.tenantId === typed);

  const choose = (tenantId: string): void => {
    onClose();
    void switchTenant(queryClient, tenantId === ownTenantId ? null : tenantId);
  };

  return (
    <Dialog
      open
      onClose={onClose}
      title={t('tenant.dialog.title')}
      description={t('tenant.dialog.description')}
      testId="tenant-dialog"
    >
      <TextInput
        data-testid="tenant-search"
        aria-label={t('tenant.search')}
        placeholder={t('tenant.search')}
        value={text}
        onChange={(event) => setText(event.target.value)}
      />

      {directory.isError && (
        <p className="mt-2 text-sm text-warn" data-testid="tenant-directory-error">
          {t('tenant.directoryFailed')}
        </p>
      )}

      <ul className="mt-2 flex max-h-72 flex-col gap-px overflow-y-auto">
        {matches.map((entry) => (
          <li key={entry.tenantId}>
            <button
              type="button"
              data-testid={`tenant-option-${entry.tenantId}`}
              onClick={() => choose(entry.tenantId)}
              className="flex w-full items-center gap-2 rounded-sm px-2 py-1.5 text-left text-base hover:bg-raised"
            >
              <span className="truncate">{entry.displayName ?? entry.tenantId}</span>
              <span className="font-mono text-2xs text-subtle">{entry.tenantId}</span>
              {entry.tenantId === ownTenantId && (
                <span className="ml-auto">
                  <Badge tone="accent">{t('tenant.own')}</Badge>
                </span>
              )}
            </button>
          </li>
        ))}
      </ul>

      {typed.length > 0 && !listed && (isTenantId(typed) || matches.length === 0) && (
        isTenantId(typed) ? (
          <Button testId="tenant-go-typed" className="mt-2" onClick={() => choose(typed)}>
            {t('tenant.goTo', { tenant: typed })}
          </Button>
        ) : (
          <p className="mt-2 text-sm text-subtle">{t('tenant.invalid')}</p>
        )
      )}

      {directory.isSuccess && matches.length === 0 && typed.length === 0 && (
        <p className="mt-2 text-sm text-subtle">{t('tenant.empty')}</p>
      )}
    </Dialog>
  );
}

/**
 * The band above every screen while another tenant is shown: which tenant, which mode, and the way back.
 *
 * It stays when the server refuses the tenant (the authority was withdrawn, the tenant left the allow list), with the
 * reason the server gave, because the way back is then the one thing the operator needs.
 */
export function ActiveTenantBanner(): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const target = useTargetTenant();
  const current = useCurrentTenant();
  // The display name of the tenant shown. After a reload the switcher has not filled the cache, so the banner asks for
  // the list itself, but only while a target is set and the caller may read it.
  const directory = useQuery(directoryQuery(target !== null && current.data?.canSwitchTenant === true)).data;

  if (target === null) {
    return null;
  }

  const name = directory?.find((entry) => entry.tenantId === target)?.displayName;
  const label = name ? `${name} (${target})` : target;
  const refused = current.error instanceof TraconError ? current.error : null;
  const readWrite = current.data?.crossTenantAccess === 'ReadWrite';

  return (
    <div
      role="region"
      aria-label={t('tenant.banner.label')}
      data-testid="tenant-banner"
      className={cx(
        'flex flex-wrap items-center gap-2 border-b-2 px-3 py-2 text-base md:px-6',
        refused ? 'border-danger bg-danger-soft' : 'border-warn bg-warn-soft',
      )}
    >
      <strong className="font-semibold">
        {refused
          ? t('tenant.banner.refused', { tenant: target, reason: refused.detail ?? refused.message })
          : t('tenant.banner.viewing', { tenant: label })}
      </strong>
      {!refused && current.isSuccess && (
        <span data-testid="tenant-banner-mode">
          <Badge tone={readWrite ? 'danger' : 'warn'}>
            {readWrite ? t('tenant.banner.readWrite') : t('tenant.banner.readOnly')}
          </Badge>
        </span>
      )}
      <span className="ml-auto">
        <Button tone="primary" testId="tenant-return" onClick={() => void switchTenant(queryClient, null)}>
          {t('tenant.banner.return')}
        </Button>
      </span>
    </div>
  );
}
