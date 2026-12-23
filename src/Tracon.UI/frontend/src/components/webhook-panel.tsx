import { useEffect, useRef, useState, type ReactNode } from 'react';
import { useIsMutating, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { client, unwrap } from '../lib/api';
import { relativeTime } from '../lib/format';
import { useT } from '../lib/i18n';
import { useSearchParams } from '../lib/router';
import {
  HeaderEditor,
  HostChangeWarning,
  NO_STORED_HEADERS,
  headerDraft,
  headerDraftProblem,
  headerFields,
  type StoredHeaders,
} from './header-editor';
import { Tooltip } from './tooltip';
import {
  Badge,
  Button,
  Empty,
  ErrorNote,
  Field,
  Loading,
  Mono,
  Panel,
  PanelBand,
  Select,
  Td,
  Th,
  Table,
  TextInput,
  ToggleChip,
  Unauthorized,
} from './ui';
import type { WebhookDeliveryStatus, WebhookSaveRequest, WebhookTestResponse } from '@tracon/client';
import type { WebhookDelivery, WebhookSubscription } from '../lib/server-types';

/** Every event Tracon can publish. Mirrors `WebhookEvents` on the server. */
const EVENTS = [
  'run.completed',
  'run.failed',
  'approval.pending',
  'workflow.request.pending',
  'job.completed',
  'job.failed',
  'eval.completed',
  'quota.threshold',
  'run.score.low',
] as const;

/** Every state a delivery can be in. Mirrors `WebhookDeliveryStatus` on the server. */
const DELIVERY_STATUSES: readonly WebhookDeliveryStatus[] = ['Pending', 'Delivered', 'Failed', 'Dropped'];

/**
 * The key of every write of a subscription. A write is pending until the list has been read again; until then no form
 * is opened and no row is switched, because both take their values from the list.
 */
const WRITE = ['webhook-write'] as const;

/** The one place a subscription is written: the form and the row switch both save the whole record. */
function saveSubscription(name: string, body: WebhookSaveRequest): Promise<WebhookSubscription> {
  return unwrap(client.PUT('/api/webhooks/{name}', { params: { path: { name } }, body })) as Promise<WebhookSubscription>;
}

/**
 * Webhook subscriptions and their recent deliveries.
 *
 * No field on this screen holds a secret. A subscription carries only the NAME
 * of the configuration key its signing secret is read from; the value stays in
 * `IConfiguration` and never reaches the browser or the database.
 */
export function WebhookPanel({ canAdminister }: { canAdminister: boolean }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  // `editing` null is the form of a new subscription.
  const [form, setForm] = useState<{ editing: WebhookSubscription | null } | null>(null);
  // A link from another screen (`settings?webhook=<name>`) opens that subscription's deliveries.
  const linked = useSearchParams().get('webhook');
  const [expanded, setExpanded] = useState<string | null>(linked);

  const subscriptions = useQuery({
    queryKey: ['webhooks'],
    queryFn: () => unwrap(client.GET('/api/webhooks')) as Promise<WebhookSubscription[]>,
    // 🚨 Not requested at all without the role — the same reason diagnostics.tsx
    // gives: a reader used to get the 403 rendered as a generic failure with a
    // "try again" button, which reads as "the console is broken" rather than
    // "this panel is not yours", and retrying can never succeed.
    enabled: canAdminister,
  });

  const writing = useIsMutating({ mutationKey: WRITE }) > 0;
  const invalidate = (): Promise<void> => queryClient.invalidateQueries({ queryKey: ['webhooks'] });

  const remove = useMutation({
    mutationKey: WRITE,
    mutationFn: (name: string) =>
      unwrap(client.DELETE('/api/webhooks/{name}', { params: { path: { name } } })),
    onSuccess: (_, name) => {
      // Saving the form of a deleted subscription would create it again without its headers.
      setForm((current) => (current?.editing?.name === name ? null : current));

      return invalidate();
    },
  });

  return (
    <Panel
      title={t('webhooks.title')}
      className="lg:col-span-2"
      actions={
        canAdminister ? (
          <Button
            tone="default"
            disabled={writing}
            onClick={() => setForm((current) => (current === null ? { editing: null } : null))}
          >
            {form === null ? t('webhooks.add') : t('common.close')}
          </Button>
        ) : undefined
      }
    >
      {!canAdminister && <Unauthorized requires="administrator" />}
      {canAdminister && subscriptions.isPending && <Loading rows={3} />}
      {canAdminister && subscriptions.isError && (
        <div className="p-4">
          <ErrorNote error={subscriptions.error} onRetry={() => void subscriptions.refetch()} />
        </div>
      )}

      {form !== null && (
        <WebhookForm
          key={form.editing?.id ?? 'new'}
          editing={form.editing}
          subscriptions={subscriptions.data}
          onClose={() => setForm(null)}
          onSaved={() => {
            setForm(null);

            return invalidate();
          }}
        />
      )}

      {subscriptions.isSuccess &&
        (subscriptions.data.length === 0 ? (
          /* No action: the subscription form follows directly below. */
          <Empty title={t('webhooks.empty.title')}>{t('webhooks.empty.body')}</Empty>
        ) : (
          <div className="divide-y divide-line">
            {subscriptions.data.map((subscription) => (
              <SubscriptionRow
                key={subscription.id}
                subscription={subscription}
                expanded={expanded === subscription.name}
                linked={linked === subscription.name}
                editing={form?.editing?.id === subscription.id}
                writing={writing}
                onToggle={() =>
                  setExpanded((current) =>
                    current === subscription.name ? null : subscription.name,
                  )
                }
                onEdit={() => setForm({ editing: subscription })}
                onChanged={invalidate}
                onDelete={() => remove.mutate(subscription.name)}
              />
            ))}
          </div>
        ))}

      <p className="border-t border-line px-4 py-2.5 text-xs text-subtle">
        {t('webhooks.noticeBefore')} <Mono>https</Mono>. {t('webhooks.noticeAfter')}{' '}
        <Mono>/api/runs/&#123;id&#125;</Mono>.
      </p>
    </Panel>
  );
}

function SubscriptionRow({
  subscription,
  expanded,
  linked,
  editing,
  writing,
  onToggle,
  onEdit,
  onChanged,
  onDelete,
}: {
  subscription: WebhookSubscription;
  expanded: boolean;
  /** The address names this subscription: the row is brought into view once. */
  linked: boolean;
  /** The form holds this subscription: the row switch would be undone by saving it. */
  editing: boolean;
  /** A write is pending: the row may still show what it replaced. */
  writing: boolean;
  onToggle: () => void;
  onEdit: () => void;
  onChanged: () => Promise<void>;
  onDelete: () => void;
}): ReactNode {
  const t = useT();
  const row = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (linked) {
      row.current?.scrollIntoView({ block: 'start' });
    }
  }, [linked]);

  const test = useMutation({
    mutationFn: () =>
      unwrap(
        client.POST('/api/webhooks/{name}/test', { params: { path: { name: subscription.name } } }),
      ) as Promise<WebhookTestResponse>,
  });
  // The record's own fields; neither header map is sent, so the server keeps both.
  const flip = useMutation({
    mutationKey: WRITE,
    mutationFn: () =>
      saveSubscription(subscription.name, {
        url: subscription.url,
        events: subscription.events,
        secretConfigurationKey: subscription.secretConfigurationKey ?? null,
        enabled: !subscription.enabled,
      }),
    onSuccess: onChanged,
  });

  return (
    <div ref={row} className="px-4 py-3" data-testid="webhook-row">
      <div className="flex flex-wrap items-center gap-2">
        <span className="text-base font-medium">{subscription.name}</span>
        {subscription.enabled ? (
          <Badge tone="success">{t('common.enabled')}</Badge>
        ) : (
          <Badge tone="danger" description={t('webhooks.disabledTitle')}>
            {t('common.disabled')}
          </Badge>
        )}
        {subscription.consecutiveFailures > 0 && (
          <Badge tone="warn">
            {t('webhooks.failing', { count: subscription.consecutiveFailures })}
          </Badge>
        )}
        <div className="ml-auto flex flex-wrap items-center justify-end gap-1.5">
          <Tooltip text={t('webhooks.switchHint')}>
            <Button
              tone="ghost"
              testId="webhook-switch"
              disabled={editing || writing}
              busy={flip.isPending}
              onClick={() => flip.mutate()}
            >
              {subscription.enabled ? t('webhooks.disable') : t('webhooks.enable')}
            </Button>
          </Tooltip>
          <Button tone="ghost" disabled={writing} onClick={onEdit}>
            {t('common.edit')}
          </Button>
          <Button tone="ghost" testId="webhook-test" onClick={() => test.mutate()}>
            {test.isPending ? t('webhooks.sending') : t('webhooks.sendTest')}
          </Button>
          <Button tone="ghost" onClick={onToggle}>
            {expanded ? t('audit.hide') : t('webhooks.deliveries')}
          </Button>
          <Button tone="danger" onClick={onDelete}>
            {t('common.delete')}
          </Button>
        </div>
      </div>

      <div className="mt-1 text-sm text-muted">
        <Mono>{subscription.url}</Mono>
      </div>

      <div className="mt-1.5 flex flex-wrap gap-1">
        {subscription.events.map((event) => (
          <Badge key={event} tone="neutral">
            {event}
          </Badge>
        ))}
      </div>

      <div className="mt-1.5 text-xs text-subtle">
        {subscription.secretConfigurationKey != null ? (
          <>
            {t('webhooks.signedWith')} <Mono>{subscription.secretConfigurationKey}</Mono>.{' '}
            {t('webhooks.secretNeverStored')}
          </>
        ) : (
          t('webhooks.notSigned')
        )}
      </div>

      {test.isSuccess && (
        <p className="mt-2 text-xs text-muted" data-testid="webhook-test-result">
          {test.data.message}
        </p>
      )}
      {test.isError && (
        <div className="mt-2">
          <ErrorNote error={test.error} onRetry={() => test.mutate()} />
        </div>
      )}

      {flip.isError && (
        <div className="mt-2">
          <ErrorNote error={flip.error} onRetry={() => flip.mutate()} />
        </div>
      )}

      {expanded && <Deliveries name={subscription.name} />}
    </div>
  );
}

function Deliveries({ name }: { name: string }): ReactNode {
  const t = useT();
  const [status, setStatus] = useState<WebhookDeliveryStatus | ''>('');
  const deliveries = useQuery({
    queryKey: ['webhook-deliveries', name, status],
    queryFn: () =>
      unwrap(
        client.GET('/api/webhooks/{name}/deliveries', {
          params: { path: { name }, query: { take: 20, ...(status === '' ? {} : { status }) } },
        }),
      ) as Promise<WebhookDelivery[]>,
  });

  return (
    <div className="mt-3 space-y-2">
      <Select
        value={status}
        onChange={(value) => setStatus(value as WebhookDeliveryStatus | '')}
        ariaLabel={t('webhooks.statusFilter')}
        testId="webhook-delivery-status"
        className="w-44"
      >
        <option value="">{t('webhooks.allStatuses')}</option>
        {DELIVERY_STATUSES.map((value) => (
          <option key={value} value={value}>
            {value.toLowerCase()}
          </option>
        ))}
      </Select>

      {deliveries.isPending ? (
        <Loading rows={3} />
      ) : deliveries.isError ? (
        <ErrorNote error={deliveries.error} onRetry={() => void deliveries.refetch()} />
      ) : deliveries.data.length === 0 ? (
        <p className="text-sm text-subtle">
          {status === '' ? t('webhooks.noDeliveries') : t('webhooks.noDeliveriesWithStatus')}
        </p>
      ) : (
        <div className="rounded-md border border-line">
          <Table>
            <thead>
              <tr>
                <Th>{t('webhooks.event')}</Th>
                <Th>{t('common.status')}</Th>
                <Th>{t('webhooks.code')}</Th>
                <Th>{t('jobs.attempt')}</Th>
                <Th>{t('audit.when')}</Th>
                <Th>
                  <span className="sr-only">{t('common.actions')}</span>
                </Th>
              </tr>
            </thead>
            <tbody>
              {deliveries.data.map((delivery) => (
                <DeliveryRow key={delivery.id} name={name} delivery={delivery} />
              ))}
            </tbody>
          </Table>
        </div>
      )}
    </div>
  );
}

function DeliveryRow({ name, delivery }: { name: string; delivery: WebhookDelivery }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  // Read back after a refusal too: a 409 means the row is no longer what the table shows.
  const redeliver = useMutation({
    mutationFn: () =>
      unwrap(
        client.POST('/api/webhooks/{name}/deliveries/{id}/redeliver', {
          params: { path: { name, id: delivery.id } },
        }),
      ),
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['webhook-deliveries', name] }),
  });
  const ended = delivery.status === 'Failed' || delivery.status === 'Dropped';

  return (
    <>
      <tr data-testid="webhook-delivery">
        <Td>
          <Mono>{delivery.eventType}</Mono>
        </Td>
        <Td>
          <Badge tone={deliveryTone(delivery.status)}>{delivery.status.toLowerCase()}</Badge>
          {delivery.error != null && (
            <p className="mt-1 max-w-xs text-xs break-words text-subtle" data-testid="webhook-delivery-error">
              {delivery.error}
            </p>
          )}
        </Td>
        <Td>{delivery.responseCode ?? '—'}</Td>
        <Td>{delivery.attempt}</Td>
        <Td>{relativeTime(delivery.createdAt)}</Td>
        <Td className="text-right">
          {ended && (
            <Button tone="ghost" testId="webhook-redeliver" busy={redeliver.isPending} onClick={() => redeliver.mutate()}>
              {t('webhooks.redeliver')}
            </Button>
          )}
        </Td>
      </tr>
      {redeliver.isError && (
        <tr>
          <Td className="text-left" colSpan={6}>
            <ErrorNote error={redeliver.error} />
          </Td>
        </tr>
      )}
    </>
  );
}

function deliveryTone(status: WebhookDeliveryStatus): 'success' | 'danger' | 'warn' | 'neutral' {
  switch (status) {
    case 'Delivered':
      return 'success';
    case 'Failed':
      return 'danger';
    case 'Dropped':
      return 'warn';
    default:
      return 'neutral';
  }
}

function WebhookForm({
  editing: opened,
  subscriptions,
  onClose,
  onSaved,
}: {
  /** The stored subscription the form changes; `null` adds one. */
  editing: WebhookSubscription | null;
  /** The stored list; `undefined` until it has answered. */
  subscriptions: WebhookSubscription[] | undefined;
  onClose: () => void;
  onSaved: () => Promise<void>;
}): ReactNode {
  const t = useT();
  // The record the form was opened on. The draft is made from it once, so everything the draft is compared with comes
  // from it too: a later value of the prop (the list read again, Edit pressed again) is not what is being edited.
  const [editing] = useState(opened);
  const stored: StoredHeaders = editing ?? NO_STORED_HEADERS;
  const [name, setName] = useState(editing?.name ?? '');
  const [url, setUrl] = useState(editing?.url ?? '');
  const [secretKey, setSecretKey] = useState(editing?.secretConfigurationKey ?? '');
  const [events, setEvents] = useState<readonly string[]>(editing?.events ?? ['run.completed', 'run.failed']);
  const [enabled, setEnabled] = useState(editing?.enabled ?? false);
  const [headers, setHeaders] = useState(() => headerDraft(stored));
  // An event of the record that has no chip of its own (a test event, a newer server's) stays visible and is sent back.
  const [choices] = useState<readonly string[]>(() => [
    ...EVENTS,
    ...(editing?.events ?? []).filter((event) => !(EVENTS as readonly string[]).includes(event)),
  ]);

  // The server saves by name: a new subscription under a stored name would replace that one.
  const nameTaken = editing === null && (subscriptions?.some((entry) => entry.name === name) ?? false);
  const canSave =
    subscriptions !== undefined &&
    !nameTaken &&
    name.trim() !== '' &&
    url.trim() !== '' &&
    headerDraftProblem(headers) === null;

  const save = useMutation({
    mutationKey: WRITE,
    mutationFn: () =>
      saveSubscription(name, {
        url,
        events: [...events],
        secretConfigurationKey: secretKey.trim() === '' ? null : secretKey.trim(),
        enabled,
        ...headerFields(headers, stored),
      }),
    onSuccess: onSaved,
  });
  const submit = (): void => {
    if (canSave) {
      save.mutate();
    }
  };

  return (
    <PanelBand className="space-y-3 p-4">
      {editing !== null && <h3 className="text-sm font-semibold">{t('webhooks.editTitle', { name: editing.name })}</h3>}

      <div className="grid gap-3 sm:grid-cols-2">
        <Field
          label={t('common.name')}
          required
          hint={editing === null ? undefined : t('webhooks.nameFixed')}
          error={nameTaken ? t('webhooks.nameTaken') : undefined}
        >
          {(ids) => (
            <TextInput
              {...ids}
              value={name}
              readOnly={editing !== null}
              placeholder="order-service"
              data-testid="webhook-name"
              onChange={(event) => setName(event.target.value)}
            />
          )}
        </Field>
        <Field label={t('webhooks.url')} required hint={t('webhooks.urlHint')}>
          <TextInput
            value={url}
            autoFocus={editing !== null}
            placeholder="https://example.com/hooks/tracon"
            data-testid="webhook-url"
            onChange={(event) => setUrl(event.target.value)}
          />
        </Field>
      </div>

      <HostChangeWarning from={editing?.url ?? null} to={url} draft={headers} stored={stored} />

      <Field
        label={t('webhooks.signingKey')}
        hint={t('webhooks.signingKeyHint')}
      >
        <TextInput
          value={secretKey}
          placeholder="Tracon:WebhookSecrets:order-service"
          data-testid="webhook-secret-key"
          onChange={(event) => setSecretKey(event.target.value)}
        />
      </Field>

      <HeaderEditor
        draft={headers}
        onChange={setHeaders}
        stored={stored}
        keyPlaceholder="Tracon:WebhookSecrets:order-service-api-key"
      />

      <Field label={t('webhooks.events')} required>
        <div className="flex flex-wrap gap-1.5">
          {choices.map((event) => {
            const selected = events.includes(event);

            return (
              <ToggleChip
                key={event}
                selected={selected}
                onClick={() =>
                  setEvents((current) =>
                    current.includes(event)
                      ? current.filter((value) => value !== event)
                      : [...current, event],
                  )
                }
              >
                {event}
              </ToggleChip>
            );
          })}
        </div>
      </Field>

      <label className="flex items-center gap-2 text-base">
        <input
          type="checkbox"
          checked={enabled}
          data-testid="webhook-enabled"
          onChange={(event) => setEnabled(event.target.checked)}
          className="size-4 rounded border-line"
        />
        {t('common.enabled')}
      </label>

      {save.isError && <ErrorNote error={save.error} onRetry={submit} />}

      <div className="flex items-center gap-2">
        <Button tone="primary" disabled={save.isPending || !canSave} testId="webhook-save" onClick={submit}>
          {save.isPending ? t('common.saving') : t('webhooks.save')}
        </Button>
        <Button tone="ghost" onClick={onClose}>
          {t('common.cancel')}
        </Button>
      </div>
    </PanelBand>
  );
}
