import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest';
import { fromLocalInput, readRunFilters, runsPath, toLocalInput } from './run-filters';

describe('the date filters of the run list', () => {
  // A fixed zone ahead of UTC with a half hour in its offset, so a conversion that forgets the zone cannot pass, on a
  // machine that runs on UTC too.
  beforeAll(() => {
    vi.stubEnv('TZ', 'Asia/Kolkata');
  });

  afterAll(() => {
    vi.unstubAllEnvs();
  });

  it('shows a UTC instant in the local time of the reader and reads it back as that instant', () => {
    expect(new Date('2026-12-20T10:00:00Z').getTimezoneOffset()).toBe(-330);

    for (const [instant, local] of [
      ['2026-12-20T10:00:00.000Z', '2026-12-20T15:30'],
      // Over the year boundary in the local zone.
      ['2026-12-31T20:00:00.000Z', '2027-01-01T01:30'],
    ] as const) {
      expect(toLocalInput(instant)).toBe(local);
      expect(fromLocalInput(local)).toBe(instant);
    }
  });

  it('leaves an empty or unreadable value empty', () => {
    expect(toLocalInput('')).toBe('');
    expect(toLocalInput('yesterday')).toBe('');
    expect(fromLocalInput('')).toBe('');
  });
});

describe('the address of the run list', () => {
  it('writes only the filters that are set and reads the same ones back', () => {
    const path = runsPath({ status: 'Failed', errorClass: 'Timeout', label: 'team:a&b', includeChildren: true });

    expect(path.startsWith('runs?')).toBe(true);
    const filters = readRunFilters(new URLSearchParams(path.slice('runs?'.length)));
    expect(filters).toMatchObject({ status: 'Failed', errorClass: 'Timeout', label: 'team:a&b', includeChildren: true });
    expect(filters.agentName).toBe('');
    expect(runsPath({})).toBe('runs');
  });
});
