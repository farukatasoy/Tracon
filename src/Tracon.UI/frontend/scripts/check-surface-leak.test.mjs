import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { scanSurfaceLeaks } from './check-surface-leak.mjs';

function withTempSource(files, run) {
  const dir = mkdtempSync(join(tmpdir(), 'tracon-surface-leak-'));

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

test('flags a hand-rolled surface in a screen file', () => {
  withTempSource(
    {
      'screens/example.tsx': `
        export function Example() {
          return <div className="rounded-md border border-line bg-raised p-3">leak</div>;
        }
      `,
    },
    (dir) => {
      const result = scanSurfaceLeaks(dir);
      assert.equal(result.violations.length, 1);
      assert.match(result.violations[0], /screens\/example\.tsx:3/);
    },
  );
});

test('allows surface classes inside primitive files', () => {
  withTempSource(
    {
      'components/ui.tsx': `
        export function Surface() {
          return <div className="rounded-surface border border-line bg-panel p-3">ok</div>;
        }
      `,
      'screens/clean.tsx': `
        export function Clean() {
          return <div className="flex items-center gap-2 p-3">ok</div>;
        }
      `,
    },
    (dir) => {
      const result = scanSurfaceLeaks(dir);
      assert.equal(result.violations.length, 0);
    },
  );
});
