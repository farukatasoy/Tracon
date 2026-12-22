import { useId, type ReactNode } from 'react';
import { useT } from '../lib/i18n';
import { TrashIcon } from './icons';
import { Badge, Button, TextInput } from './ui';

/**
 * The two header maps of a webhook subscription or an MCP server, as a form edits them.
 *
 * 🚨 A read puts a mask in place of every plain header value and the server refuses the mask on the way back, so
 * no value of a stored plain header ever enters a form. The stored names are shown; the map is either left out of
 * the request, which keeps it, or entered again as a whole.
 */

/** What a read puts in place of every plain header value. */
const MASK = '***';

export interface HeaderRow {
  name: string;
  /** A header value, or the name of the configuration key the value is read from. */
  value: string;
}

export interface HeaderDraft {
  /** `headerConfigurationKeys`, row by row. */
  keys: HeaderRow[];
  /** `headers`, row by row; `null` leaves the stored plain headers as they are. */
  plain: HeaderRow[] | null;
}

/** The header maps of a stored record, as a read returns them. */
export interface StoredHeaders {
  headers: Readonly<Record<string, string>>;
  headerConfigurationKeys: Readonly<Record<string, string>>;
}

/** What a form for a new record compares against. */
export const NO_STORED_HEADERS: StoredHeaders = { headers: {}, headerConfigurationKeys: {} };

export type HeaderProblem = 'incomplete' | 'duplicate' | 'mask';

export function headerDraft(stored: StoredHeaders): HeaderDraft {
  return {
    keys: Object.entries(stored.headerConfigurationKeys).map(([name, value]) => ({ name, value })),
    plain: Object.keys(stored.headers).length > 0 ? null : [],
  };
}

/** OAuth writes `Authorization` itself; the server refuses a save that also names it. */
function isManaged(name: string, oauth: boolean): boolean {
  return oauth && name.trim().toLowerCase() === 'authorization';
}

function toMap(rows: readonly HeaderRow[], oauth: boolean): Record<string, string> {
  return Object.fromEntries(
    rows
      .map((row) => [row.name.trim(), row.value.trim()] as const)
      .filter(([name, value]) => name !== '' && value !== '' && !isManaged(name, oauth)),
  );
}

function sameMap(left: Readonly<Record<string, string>>, right: Readonly<Record<string, string>>): boolean {
  const names = Object.keys(left);

  return names.length === Object.keys(right).length && names.every((name) => left[name] === right[name]);
}

/**
 * The header fields of the save request. A map that was not changed is left out, which the server reads as "keep the
 * stored one"; an empty map removes it.
 */
export function headerFields(
  draft: HeaderDraft,
  stored: StoredHeaders,
  oauth = false,
): { headers?: Record<string, string>; headerConfigurationKeys?: Record<string, string> } {
  const fields: { headers?: Record<string, string>; headerConfigurationKeys?: Record<string, string> } = {};
  const keys = toMap(draft.keys, oauth);

  if (!sameMap(keys, stored.headerConfigurationKeys)) {
    fields.headerConfigurationKeys = keys;
  }

  if (draft.plain !== null) {
    const plain = toMap(draft.plain, oauth);

    if (Object.keys(plain).length > 0 || Object.keys(stored.headers).length > 0) {
      fields.headers = plain;
    }
  }

  return fields;
}

function rowsProblem(rows: readonly HeaderRow[], oauth: boolean, plain: boolean): HeaderProblem | null {
  const seen = new Set<string>();

  for (const row of rows) {
    const name = row.name.trim();
    const value = row.value.trim();

    if (isManaged(name, oauth) || (name === '' && value === '')) {
      continue;
    }

    // A half-filled row would be dropped from the map, and a map that is sent replaces the stored one.
    if (name === '' || value === '') {
      return 'incomplete';
    }

    if (plain && value === MASK) {
      return 'mask';
    }

    // Header names are case-insensitive, and an object key written twice would keep the last row only.
    const folded = name.toLowerCase();

    if (seen.has(folded)) {
      return 'duplicate';
    }

    seen.add(folded);
  }

  return null;
}

/** Why the draft cannot be saved; the form keeps Save off while there is a reason. */
export function headerDraftProblem(draft: HeaderDraft, oauth = false): HeaderProblem | null {
  return (
    rowsProblem(draft.keys, oauth, false) ?? (draft.plain === null ? null : rowsProblem(draft.plain, oauth, true))
  );
}

/** The stored headers that would go on, without being entered again, to wherever the record now points. */
export function keptHeaderNames(draft: HeaderDraft, stored: StoredHeaders, oauth = false): string[] {
  const keys = toMap(draft.keys, oauth);

  return [
    ...(draft.plain === null ? Object.keys(stored.headers) : []),
    ...Object.entries(stored.headerConfigurationKeys)
      .filter(([name, value]) => keys[name] === value)
      .map(([name]) => name),
  ];
}

function hostOf(address: string): string | null {
  try {
    return new URL(address).hostname;
  } catch {
    return null;
  }
}

/** Says which stored headers follow the record when its address moves to another host. */
export function HostChangeWarning({
  from,
  to,
  draft,
  stored,
  oauth = false,
}: {
  /** The stored address; `null` for a new record. */
  from: string | null;
  to: string;
  draft: HeaderDraft;
  stored: StoredHeaders;
  oauth?: boolean;
}): ReactNode {
  const t = useT();
  const before = from === null ? null : hostOf(from);
  const after = hostOf(to);
  const names = before !== null && after !== null && before !== after ? keptHeaderNames(draft, stored, oauth) : [];

  if (names.length === 0) {
    return null;
  }

  return (
    <p
      role="status"
      data-testid="header-host-warning"
      className="rounded-surface border border-line bg-warn-soft px-3 py-1.5 text-xs text-warn"
    >
      {t('headers.hostWarning', { names: names.join(', ') })}
    </p>
  );
}

export function HeaderEditor({
  draft,
  onChange,
  stored,
  oauth = false,
  keyPlaceholder,
}: {
  draft: HeaderDraft;
  onChange: (draft: HeaderDraft) => void;
  stored: StoredHeaders;
  oauth?: boolean;
  keyPlaceholder?: string;
}): ReactNode {
  const t = useT();
  const storedNames = Object.keys(stored.headers);
  const keyProblem = rowsProblem(draft.keys, oauth, false);
  const plainProblem = draft.plain === null ? null : rowsProblem(draft.plain, oauth, true);

  return (
    <div className="space-y-3">
      <fieldset className="min-w-0">
        <legend className="mb-1 text-xs font-medium text-muted">{t('headers.keysTitle')}</legend>
        <p className="mb-1.5 text-xs text-subtle">{t('headers.keysHint')}</p>
        <HeaderRows
          section="key"
          rows={draft.keys}
          oauth={oauth}
          valueLabel={t('headers.key')}
          valuePlaceholder={keyPlaceholder}
          onChange={(keys) => onChange({ ...draft, keys })}
        />
        <Problem problem={keyProblem} />
      </fieldset>

      <fieldset className="min-w-0">
        <legend className="mb-1 text-xs font-medium text-muted">{t('headers.plainTitle')}</legend>

        {draft.plain === null ? (
          <>
            <div className="flex flex-wrap items-center gap-1.5">
              {storedNames.map((name) => (
                <Badge key={name}>{name}</Badge>
              ))}
              <Button
                testId="header-plain-rewrite"
                onClick={() => onChange({ ...draft, plain: storedNames.map((name) => ({ name, value: '' })) })}
              >
                {t('headers.rewrite')}
              </Button>
            </div>
            <p className="mt-1 text-xs text-subtle">{t('headers.plainKept')}</p>
          </>
        ) : (
          <>
            <p className="mb-1.5 text-xs text-subtle">
              {storedNames.length > 0 ? t('headers.plainReplace') : t('headers.plainHint')}
            </p>
            <HeaderRows
              section="plain"
              rows={draft.plain}
              oauth={oauth}
              valueLabel={t('headers.value')}
              onChange={(plain) => onChange({ ...draft, plain })}
            >
              {storedNames.length > 0 && (
                <Button tone="ghost" testId="header-plain-keep" onClick={() => onChange({ ...draft, plain: null })}>
                  {t('headers.keep')}
                </Button>
              )}
            </HeaderRows>
            <Problem problem={plainProblem} />
          </>
        )}
      </fieldset>
    </div>
  );
}

function Problem({ problem }: { problem: HeaderProblem | null }): ReactNode {
  const t = useT();

  return problem === null ? null : (
    <p role="alert" className="mt-1 text-xs text-danger">
      {t(`headers.problem.${problem}`)}
    </p>
  );
}

function HeaderRows({
  section,
  rows,
  oauth,
  valueLabel,
  valuePlaceholder,
  onChange,
  children,
}: {
  section: 'key' | 'plain';
  rows: readonly HeaderRow[];
  oauth: boolean;
  valueLabel: string;
  valuePlaceholder?: string | undefined;
  onChange: (rows: HeaderRow[]) => void;
  /** Controls that sit next to the add button. */
  children?: ReactNode;
}): ReactNode {
  const t = useT();
  const id = useId();
  const change = (index: number, row: HeaderRow): void =>
    onChange(rows.map((current, at) => (at === index ? row : current)));

  return (
    <div className="flex flex-col gap-2">
      {rows.map((row, index) => {
        const managed = isManaged(row.name, oauth);
        const hint = managed ? `${id}-${index}` : undefined;

        return (
          <div key={index}>
            <div className="grid gap-2 sm:grid-cols-[minmax(0,1fr)_minmax(0,2fr)_auto] sm:items-center">
              <TextInput
                aria-label={t('headers.name')}
                aria-describedby={hint}
                placeholder={t('headers.name')}
                value={row.name}
                disabled={managed}
                data-testid={`header-${section}-name-${index}`}
                onChange={(event) => change(index, { ...row, name: event.target.value })}
              />
              <TextInput
                aria-label={valueLabel}
                aria-describedby={hint}
                placeholder={valuePlaceholder ?? valueLabel}
                value={row.value}
                disabled={managed}
                data-testid={`header-${section}-value-${index}`}
                onChange={(event) => change(index, { ...row, value: event.target.value })}
              />
              <Button
                tone="ghost"
                className="justify-self-end"
                ariaLabel={t('headers.remove', { name: row.name.trim() || index + 1 })}
                onClick={() => onChange(rows.filter((_, at) => at !== index))}
              >
                <TrashIcon className="size-3.5" />
              </Button>
            </div>
            {managed && (
              <p id={hint} className="mt-1 text-xs text-subtle">
                {t('headers.oauthManaged')}
              </p>
            )}
          </div>
        );
      })}

      <div className="flex flex-wrap items-center gap-2">
        <Button testId={`header-${section}-add`} onClick={() => onChange([...rows, { name: '', value: '' }])}>
          {t('headers.add')}
        </Button>
        {children}
      </div>
    </div>
  );
}
