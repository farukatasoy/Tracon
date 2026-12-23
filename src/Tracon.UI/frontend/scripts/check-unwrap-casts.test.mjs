import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { scanUnwrapCasts } from './check-unwrap-casts.mjs';

function withTempSource(files, run) {
  const dir = mkdtempSync(join(tmpdir(), 'tracon-unwrap-casts-'));

  try {
    for (const [rel, content] of Object.entries(files)) {
      const full = join(dir, rel);
      mkdirSync(join(full, '..'), { recursive: true });
      writeFileSync(full, content, 'utf8');
    }

    run(dir);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

/** The lines the scan reports for one source file. */
function reportedLines(source, file = 'screens/example.tsx') {
  let lines = [];

  withTempSource({ [file]: source }, (dir) => {
    lines = scanUnwrapCasts(dir).violations.map((violation) => Number(/:(\d+) /.exec(violation)[1]));
  });

  return lines;
}

test('flags a cast over a call that spans several lines', () => {
  const lines = reportedLines(`
    export const load = () =>
      unwrap(
        client.GET('/api/agents'),
      ) as Promise<Agent[]>;
  `);

  assert.deepEqual(lines, [3]);
});

test('flags a cast over the awaited result', () => {
  assert.deepEqual(reportedLines(`async function load() { return (await unwrap(client.GET('/api/meta'))) as Meta; }`), [1]);
});

test('flags a cast over either branch of a conditional', () => {
  const lines = reportedLines(`
    export const save = (editing) =>
      (editing ? unwrap(client.PUT('/api/agents/{name}')) : unwrap(client.POST('/api/agents'))) as Promise<Agent>;
  `);

  assert.deepEqual(lines, [3]);
});

test('flags a double cast once', () => {
  assert.deepEqual(reportedLines(`export const load = () => unwrap(get()) as unknown as Promise<Agent>;`, 'lib/x.ts'), [1]);
});

test('flags a cast that replaces the type unwrapAs checked', () => {
  const lines = reportedLines(`export const load = () => unwrapAs<Agent>()(get()) as unknown as Promise<Agent[]>;`);

  assert.deepEqual(lines, [1]);
});

test('allows the checked helper, a plain unwrap and casts on other values', () => {
  const lines = reportedLines(`
    export const list = () => unwrapAs<Agent[]>()(client.GET('/api/agents'));
    export const raw = () => unwrap(client.GET('/api/agents'));
    export async function names() {
      const answer = await unwrap(client.GET('/api/agents'));
      // unwrap(get()) as Promise<Agent> is the form this gate refuses.
      const example = 'unwrap(get()) as Promise<Agent>';
      const items = (await unwrap(client.GET('/api/page'))).items as Agent[];
      return [answer as Agent[], example, items, wrap(await unwrap(get())) as Agent];
    }
  `);

  assert.deepEqual(lines, []);
});

test('reads a file with markup that holds unbalanced brackets', () => {
  const lines = reportedLines(`
    export const Note = () => <p>1) it's here</p>;
    export const load = () => unwrap(get()) as Promise<Agent>;
  `);

  assert.deepEqual(lines, [3]);
});
