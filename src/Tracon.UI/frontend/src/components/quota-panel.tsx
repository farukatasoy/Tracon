import { useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { OWN_TENANT_HEADERS, client, unwrap } from '../lib/api';
import { count } from '../lib/format';
import { useT } from '../lib/i18n';
import { isValidLimit, toLimit } from '../lib/limits';
import {
  Badge,
  Button,
  Empty,
  ErrorNote,
  Field,
  Loading,
  Mono,
  Panel,
  Select,
  TextInput,
} from './ui';
import type { QuotaPeriod, QuotaSaveRequest, QuotaUsageRecord, QuotaUsageResponse } from '@tracon/client';
import type { QuotaDefinition } from '../lib/server-types';

/**
 * Quota rules and current-period usage.
 *
 * Counters are approximate by design: the check runs before a run starts and
 * the consumption is written after it ends, so concurrent runs can overshoot a
 * limit slightly. The panel says so rather than implying an exact guarantee.
 */
export function QuotaPanel(): ReactNode {
  const t = useT();
  const [adding, setAdding] = useState(false);

  return (
    <Panel
      title={t('quota.title')}
      actions={
        <Button tone="default" onClick={() => setAdding((value) => !value)}>
          {adding ? t('common.close') : t('quota.add')}
        </Button>
      }
    >
      <QuotaRules api={ownTenantQuotas} adding={adding} onAddingChange={setAdding} />
    </Panel>
  );
}

/**
 * The quota rules of the tenant an operator picked in the tenant panel.
 *
 * A quota is the limit the platform puts on a tenant, so it is managed from outside the tenant: the route names the
 * tenant, and the request goes as the operator's own tenant, so it also works while the console visits another tenant
 * read-only.
 */
export function TenantQuotaSection({ tenantId }: { tenantId: string }): ReactNode {
  const t = useT();
  const [adding, setAdding] = useState(false);

  return (
    <div className="border-t border-line" data-testid="tenant-quotas">
      <div className="flex items-center gap-2 px-4 py-2.5">
        <h3 className="text-sm font-semibold text-muted">{t('tenantQuota.title')}</h3>
        <div className="ml-auto">
          <Button tone="default" testId="tenant-quota-add" onClick={() => setAdding((value) => !value)}>
            {adding ? t('common.close') : t('quota.add')}
          </Button>
        </div>
      </div>
      <QuotaRules api={tenantQuotas(tenantId)} adding={adding} onAddingChange={setAdding} />
    </div>
  );
}

type QuotaUsage = Omit<QuotaUsageResponse, 'definitions'> & { definitions: QuotaDefinition[] };

/** Where a list of quota rules is read from and written to. */
interface QuotaApi {
  key: readonly unknown[];
  usage: () => Promise<QuotaUsage>;
  save: (body: QuotaSaveRequest) => Promise<unknown>;
  remove: (id: string) => Promise<unknown>;
}

/** The caller's own tenant: the plain quota endpoints, which follow the tenant the console visits. */
const ownTenantQuotas: QuotaApi = {
  key: ['quota-usage'],
  usage: () => unwrap(client.GET('/api/quotas/usage')) as Promise<QuotaUsage>,
  save: (body) => unwrap(client.PUT('/api/quotas', { body })),
  remove: (id) => unwrap(client.DELETE('/api/quotas/{id}', { params: { path: { id } } })),
};

function tenantQuotas(tenantId: string): QuotaApi {
  return {
    key: ['tenant-quota-usage', tenantId],
    usage: () =>
      unwrap(
        client.GET('/api/tenants/{tenantId}/quotas/usage', { params: { path: { tenantId } }, headers: OWN_TENANT_HEADERS }),
      ) as Promise<QuotaUsage>,
    save: (body) =>
      unwrap(client.PUT('/api/tenants/{tenantId}/quotas', { params: { path: { tenantId } }, body, headers: OWN_TENANT_HEADERS })),
    remove: (id) =>
      unwrap(
        client.DELETE('/api/tenants/{tenantId}/quotas/{id}', {
          params: { path: { tenantId, id } },
          headers: OWN_TENANT_HEADERS,
        }),
      ),
  };
}

/**
 * Refetches a rule list after a write. A write to a tenant's quotas also refetches the console's own usage: that list shows
 * the tenant the console looks at (its own, or the one it visits), and the tenant written to may be that one.
 */
function invalidateUsage(queryClient: QueryClient, api: QuotaApi): Promise<void> {
  const own = api.key[0] === 'quota-usage';

  // Either way the other list may show the same tenant: the console's own usage after a tenant write, and every tenant
  // section (keyed by its tenant) after a write of the console's own.
  return Promise.all([
    queryClient.invalidateQueries({ queryKey: api.key }),
    queryClient.invalidateQueries({ queryKey: own ? ['tenant-quota-usage'] : ['quota-usage'] }),
  ]).then(() => undefined);
}

function QuotaRules({
  api,
  adding,
  onAddingChange,
}: {
  api: QuotaApi;
  adding: boolean;
  onAddingChange: (value: boolean) => void;
}): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState<QuotaDefinition | null>(null);

  const usage = useQuery({ queryKey: api.key, queryFn: api.usage });

  // An answer without the lists (an older server, a proxy's empty object) reads as no rule, not as a broken panel.
  const definitions = usage.data?.definitions ?? [];

  const remove = useMutation({
    mutationFn: (id: string) => api.remove(id),
    onSuccess: () => invalidateUsage(queryClient, api),
  });

  return (
    <>
      {usage.isPending && <Loading rows={3} />}
      {usage.isError && (
        <div className="p-4">
          <ErrorNote error={usage.error} onRetry={() => void usage.refetch()} />
        </div>
      )}

      {(adding || editing !== null) && (
        <QuotaForm
          key={editing?.id ?? 'new'}
          editing={editing}
          save={api.save}
          onDone={() => {
            onAddingChange(false);
            setEditing(null);
            void invalidateUsage(queryClient, api);
          }}
        />
      )}

      {usage.isSuccess &&
        (definitions.length === 0 ? (
          /* No action, and no quota is the SAFE state — Tracon ships no default
             quota, so nothing is ever rejected until a rule exists. The form to
             add one is the next thing in this panel. */
          <Empty title={t('quota.empty.title')}>{t('quota.empty.body')}</Empty>
        ) : (
          <div className="divide-y divide-line">
            {definitions.map((definition) => (
              <QuotaRow
                key={definition.id}
                definition={definition}
                usage={findUsage(usage.data.usage ?? [], definition)}
                onEdit={() => {
                  setEditing(definition);
                  onAddingChange(false);
                }}
                onDelete={() => remove.mutate(definition.id)}
              />
            ))}
          </div>
        ))}

      {remove.isError && (
        <div className="px-4 pb-3">
          <ErrorNote error={remove.error} />
        </div>
      )}

      {usage.isSuccess && (
        <p className="border-t border-line px-4 py-2.5 text-xs text-subtle">
          {t('quota.periodNoticeBefore')} <Mono>{usage.data.timeZone}</Mono>.{' '}
          {t('quota.periodNoticeAfter')}
        </p>
      )}
    </>
  );
}

function QuotaRow({
  definition,
  usage,
  onEdit,
  onDelete,
}: {
  definition: QuotaDefinition;
  usage: QuotaUsageRecord | undefined;
  onEdit: () => void;
  onDelete: () => void;
}): ReactNode {
  const t = useT();

  return (
    <div className="px-4 py-3" data-testid="quota-row">
      <div className="mb-2 flex items-center gap-2">
        <span className="text-base font-medium">
          {definition.agentName ?? t('runs.allAgents')}
        </span>
        <Badge tone="neutral">{definition.period.toLowerCase()}</Badge>
        {!definition.enabled && <Badge tone="warn">{t('common.disabled')}</Badge>}
        <div className="ml-auto flex items-center gap-1.5">
          <Button tone="ghost" onClick={onEdit}>
            {t('common.edit')}
          </Button>
          <Button tone="danger" onClick={onDelete}>
            {t('common.delete')}
          </Button>
        </div>
      </div>

      <div className="space-y-1.5">
        {definition.maxRuns != null && (
          <QuotaBar
            label={t('nav.runs')}
            used={(usage?.runs as number | undefined) ?? 0}
            limit={definition.maxRuns as number}
          />
        )}
        {definition.maxTokens != null && (
          <QuotaBar
            label={t('common.tokens')}
            used={(usage?.tokens as number | undefined) ?? 0}
            limit={definition.maxTokens as number}
          />
        )}
        {definition.maxCost != null && (
          <QuotaBar
            label={t('common.cost')}
            used={(usage?.cost as number | undefined) ?? 0}
            limit={definition.maxCost as number}
            money
          />
        )}
      </div>
    </div>
  );
}

function QuotaBar({
  label,
  used,
  limit,
  money = false,
}: {
  label: string;
  used: number;
  limit: number;
  money?: boolean;
}): ReactNode {
  const percent = limit > 0 ? Math.min(100, (used / limit) * 100) : 0;

  // 80 % is the first threshold that raises a `quota.threshold` event; the bar
  // changes colour at the same points so the screen and the event agree.
  const tone = percent >= 100 ? 'bg-danger' : percent >= 80 ? 'bg-warn' : 'bg-accent';

  const format = (value: number): string =>
    money ? value.toFixed(4).replace(/\.?0+$/, '') : count(value);

  return (
    <div data-testid="quota-bar">
      <div className="mb-0.5 flex items-baseline justify-between text-xs">
        <span className="text-subtle">{label}</span>
        <span className="text-muted">
          {format(used)} / {format(limit)}
        </span>
      </div>
      <div className="h-1.5 overflow-hidden rounded-full bg-raised">
        <div className={`h-full ${tone}`} style={{ width: `${percent}%` }} />
      </div>
    </div>
  );
}

function QuotaForm({
  editing,
  save: write,
  onDone,
}: {
  editing: QuotaDefinition | null;
  save: (body: QuotaSaveRequest) => Promise<unknown>;
  onDone: () => void;
}): ReactNode {
  const t = useT();
  const [agentName, setAgentName] = useState(editing?.agentName ?? '');
  const [period, setPeriod] = useState<QuotaPeriod>(editing?.period ?? 'Daily');
  const [maxRuns, setMaxRuns] = useState(editing?.maxRuns?.toString() ?? '');
  const [maxTokens, setMaxTokens] = useState(editing?.maxTokens?.toString() ?? '');
  const [maxCost, setMaxCost] = useState(editing?.maxCost?.toString() ?? '');

  // The agent and the period ARE the rule's identity: `PUT /api/quotas`
  // upserts by tenant + agent + period, so changing either while editing wrote
  // a second rule (or overwrote another one) and left the edited rule as it was.
  const scopeLocked = editing !== null;

  const save = useMutation({
    mutationFn: () =>
      write({
        agentName: agentName.trim() === '' ? null : agentName.trim(),
        period,
        maxRuns: toLimit(maxRuns),
        maxTokens: toLimit(maxTokens),
        maxCost: parseLimit(maxCost),
        // 🚨 Carried, not assumed. The PUT is a full replace and the form
        // has no switch for this field; a constant `true` turned a rule
        // disabled through the API back on the first time its limit was
        // edited here.
        enabled: editing?.enabled ?? true,
      }),
    onSuccess: onDone,
  });

  return (
    <div className="space-y-3 border-b border-line bg-raised/40 p-4">
      <div className="grid gap-3 sm:grid-cols-2">
        <Field label={t('common.agent')} hint={scopeLocked ? t('quota.scopeLocked') : t('quota.agentHint')}>
          <TextInput
            value={agentName}
            placeholder={t('runs.allAgents')}
            data-testid="quota-agent"
            readOnly={scopeLocked}
            onChange={(event) => setAgentName(event.target.value)}
          />
        </Field>
        <Field label={t('quota.period')}>
          <Select
            value={period}
            testId="quota-period"
            disabled={scopeLocked}
            onChange={(value) => setPeriod(value as QuotaPeriod)}
          >
            <option value="Daily">{t('quota.daily')}</option>
            <option value="Monthly">{t('quota.monthly')}</option>
          </Select>
        </Field>
      </div>

      <div className="grid gap-3 sm:grid-cols-3">
        <Field label={t('quota.maxRuns')} error={isValidLimit(maxRuns) ? undefined : t('limit.invalid')}>
          {(ids) => (
            <TextInput
              {...ids}
              value={maxRuns}
              inputMode="numeric"
              placeholder={t('quota.unlimited')}
              data-testid="quota-max-runs"
              onChange={(event) => setMaxRuns(event.target.value)}
            />
          )}
        </Field>
        <Field label={t('quota.maxTokens')} error={isValidLimit(maxTokens) ? undefined : t('limit.invalid')}>
          {(ids) => (
            <TextInput
              {...ids}
              value={maxTokens}
              inputMode="numeric"
              placeholder={t('quota.unlimited')}
              data-testid="quota-max-tokens"
              onChange={(event) => setMaxTokens(event.target.value)}
            />
          )}
        </Field>
        <Field label={t('quota.maxCost')} hint={t('quota.maxCostHint')}>
          <TextInput
            value={maxCost}
            inputMode="decimal"
            placeholder={t('quota.unlimited')}
            onChange={(event) => setMaxCost(event.target.value)}
          />
        </Field>
      </div>

      {save.isError && <ErrorNote error={save.error} onRetry={() => save.mutate()} />}

      <div className="flex items-center gap-2">
        <Button
          tone="primary"
          disabled={save.isPending || !isValidLimit(maxRuns) || !isValidLimit(maxTokens)}
          testId="quota-save"
          onClick={() => save.mutate()}
        >
          {save.isPending ? t('common.saving') : t('quota.save')}
        </Button>
        <Button tone="ghost" onClick={onDone}>
          {t('common.cancel')}
        </Button>
      </div>
    </div>
  );
}

function parseLimit(value: string): number | null {
  const trimmed = value.trim();

  if (trimmed === '') {
    return null;
  }

  const parsed = Number(trimmed);

  return Number.isFinite(parsed) && parsed >= 0 ? parsed : null;
}

/**
 * Finds the counter a rule reads.
 *
 * A tenant-wide rule (no `agentName`) reads the empty-name counter; an
 * agent-scoped rule reads its own. Matching on the wrong one would show a
 * tenant's total against a single agent's limit.
 */
function findUsage(
  usage: QuotaUsageRecord[],
  definition: QuotaDefinition,
): QuotaUsageRecord | undefined {
  const scope = definition.agentName ?? '';

  return usage.find((record) => record.agentName === scope && record.period === definition.period);
}
