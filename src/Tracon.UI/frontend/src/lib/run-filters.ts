/**
 * The filters of the run list, as the address holds them.
 *
 * The Runs screen reads its filters from the query string rather than keeping them in component state, so a filtered
 * list survives a reload, opens the same in a new tab, and comes back on the back button. A screen that sends the reader
 * there (the dashboard's error rows) writes the same query string through `runsPath`.
 */
export interface RunFilters {
  agentName: string;
  status: string;
  kind: string;
  errorClass: string;
  includeChildren: boolean;
  userId: string;
  label: string;
  /** UTC instant as `GET /api/runs` takes it; exclusive. */
  startedAfter: string;
  /** UTC instant; exclusive. */
  startedBefore: string;
  /** Set by a link from a session; this screen has no control for it. */
  sessionId: string;
}

const TEXT_FILTERS = [
  'agentName',
  'status',
  'kind',
  'errorClass',
  'userId',
  'label',
  'startedAfter',
  'startedBefore',
  'sessionId',
] as const;

export const NO_RUN_FILTERS: RunFilters = {
  agentName: '',
  status: '',
  kind: '',
  errorClass: '',
  includeChildren: false,
  userId: '',
  label: '',
  startedAfter: '',
  startedBefore: '',
  sessionId: '',
};

export function readRunFilters(params: URLSearchParams): RunFilters {
  const filters: RunFilters = { ...NO_RUN_FILTERS, includeChildren: params.get('includeChildren') === 'true' };

  for (const name of TEXT_FILTERS) {
    filters[name] = params.get(name) ?? '';
  }

  return filters;
}

/** The router path of the run list with these filters: `runs`, or `runs?...`. */
export function runsPath(filters: Partial<RunFilters>): string {
  const params = new URLSearchParams();

  for (const name of TEXT_FILTERS) {
    const value = filters[name];

    if (value !== undefined && value.length > 0) {
      params.set(name, value);
    }
  }

  if (filters.includeChildren === true) {
    params.set('includeChildren', 'true');
  }

  const query = params.toString();

  return query.length > 0 ? `runs?${query}` : 'runs';
}

/** The value of a `datetime-local` input for a UTC instant, in the reader's time zone; empty when it does not parse. */
export function toLocalInput(instant: string): string {
  const date = new Date(instant);

  if (instant.length === 0 || Number.isNaN(date.getTime())) {
    return '';
  }

  const pad = (value: number, width = 2): string => String(value).padStart(width, '0');

  return (
    `${pad(date.getFullYear(), 4)}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}` +
    `T${pad(date.getHours())}:${pad(date.getMinutes())}`
  );
}

/** The UTC instant of a `datetime-local` value (read in the reader's time zone); empty for an empty or partial value. */
export function fromLocalInput(value: string): string {
  const date = new Date(value);

  return value.length === 0 || Number.isNaN(date.getTime()) ? '' : date.toISOString();
}
