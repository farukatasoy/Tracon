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

test('flags a cast inside a then callback, on the value it receives', () => {
  const lines = reportedLines(`
    export const a = () => unwrap(get()).then((answer) => answer as Agent);
    export const b = () =>
      unwrapAs<Agent>()(get()).then(async (answer) => {
        return answer as unknown as Agent[];
      });
    export const c = () => unwrap(get()).catch(() => null).then((answer) => (answer ?? []) as Agent[]);
  `);

  assert.deepEqual(lines, [2, 5, 7]);
});

test('flags a cast over a chain that keeps the result: catch and finally', () => {
  const lines = reportedLines(`
    export const a = () => unwrap(get()).catch(() => null) as Promise<Agent>;
    export const b = () => unwrap(get()).finally(done) as Promise<Agent>;
  `);

  assert.deepEqual(lines, [2, 3]);
});

test('flags a cast over a result that has a fallback', () => {
  const lines = reportedLines(`
    export async function a() { return ((await unwrap(get())) ?? []) as Agent[]; }
    export async function b() { return (cached || (await unwrap(get()))) as Agent; }
  `);

  assert.deepEqual(lines, [2, 3]);
});

test('flags any as the declared type of a response', () => {
  const lines = reportedLines(`
    export const a = () => unwrapAs<any>()(get());
    export const b = () => unwrapAs<Record<string, any>[]>()(get());
    export const c = () => unwrap<any>(get());
  `);

  assert.deepEqual(lines, [2, 3, 4]);
});

test('flags a cast on a variable that holds the result', () => {
  const lines = reportedLines(`
    export async function a() {
      const answer = await unwrap(get());
      return answer as Agent[];
    }
    export async function b() {
      let answer;
      answer = await unwrapAs<Agent>()(get());
      const copy = answer;
      return [1].map(() => copy as Other);
    }
    export async function c() {
      const pending = unwrap(get());
      return (await pending) as Agent;
    }
  `);

  assert.deepEqual(lines, [4, 10, 14]);
});

test('follows a variable only where its name means the same value', () => {
  const lines = reportedLines(`
    export async function a() {
      const answer = await unwrap(get());
      const names = list.map((answer) => answer as string);
      {
        const answer = read();
        use(answer as Agent);
      }
      return [answer.items as Agent[], answer as unknown, names];
    }
    export function b(answer) {
      return answer as Agent;
    }
    export const c = () => unwrap(get()).then((answer) => answer.items as Agent[]);
  `);

  assert.deepEqual(lines, []);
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
      return [example, items, wrap(await unwrap(get())) as Agent, answer.length];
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
