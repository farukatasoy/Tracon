import { readFileSync, readdirSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseAst } from 'vite';

/**
 * The gate that keeps `unwrap(…) as T` from coming back.
 *
 * `unwrap` returns the type the schema documents. A cast over it is only checked for "sufficient overlap", so it also
 * accepts another shape: a list declared for an endpoint that answers an object, and the screen stays empty.
 * `unwrapAs<T>()(…)` in `lib/api.ts` is the checked form; this refuses the old one.
 *
 * It reads each file's syntax tree and reports a cast only when its operand IS the result of the call: behind `await`,
 * parentheses, `!`, another cast or either branch of a conditional. A cast on something computed from the result is not
 * reported.
 */
const root = resolve(import.meta.dirname, '..');
const defaultSource = resolve(root, 'src');

const WRAPPERS = new Set([
  'ParenthesizedExpression',
  'TSNonNullExpression',
  'TSAsExpression',
  'TSTypeAssertion',
  'TSSatisfiesExpression',
]);

const CASTS = new Set(['TSAsExpression', 'TSTypeAssertion']);

function sourceFiles(directory) {
  const found = [];

  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name);

    if (entry.isDirectory()) {
      found.push(...sourceFiles(path));
    } else if (/\.tsx?$/.test(entry.name)) {
      found.push(path);
    }
  }

  return found;
}

const isName = (node, name) => node.type === 'Identifier' && node.name === name;

/** Whether the value of `node` is what `unwrap` or `unwrapAs` resolved to. */
function yieldsUnwrap(node) {
  if (node.type === 'CallExpression') {
    const callee = node.callee;

    return isName(callee, 'unwrap') || (callee.type === 'CallExpression' && isName(callee.callee, 'unwrapAs'));
  }

  if (node.type === 'AwaitExpression') {
    return yieldsUnwrap(node.argument);
  }

  if (node.type === 'ConditionalExpression') {
    return yieldsUnwrap(node.consequent) || yieldsUnwrap(node.alternate);
  }

  return WRAPPERS.has(node.type) && yieldsUnwrap(node.expression);
}

function visit(node, onNode) {
  if (Array.isArray(node)) {
    for (const child of node) {
      visit(child, onNode);
    }

    return;
  }

  if (node === null || typeof node !== 'object') {
    return;
  }

  if (typeof node.type === 'string') {
    onNode(node);
  }

  for (const value of Object.values(node)) {
    visit(value, onNode);
  }
}

/**
 * Scans `sourceDir` for casts over an `unwrap` result.
 *
 * @param {string} sourceDir
 * @returns {{ scanned: number, violations: string[] }}
 */
export function scanUnwrapCasts(sourceDir = defaultSource) {
  const files = sourceFiles(sourceDir);
  const violations = [];

  for (const file of files) {
    const text = readFileSync(file, 'utf8');

    if (!text.includes('unwrap')) {
      continue;
    }

    const rel = relative(sourceDir, file).replace(/\\/g, '/');
    const lines = new Set();

    visit(parseAst(text, { lang: file.endsWith('x') ? 'tsx' : 'ts' }, rel), (node) => {
      if (CASTS.has(node.type) && yieldsUnwrap(node.expression)) {
        lines.add(text.slice(0, node.start).split('\n').length);
      }
    });

    for (const line of [...lines].sort((a, b) => a - b)) {
      violations.push(`${rel}:${line} casts the result of unwrap. Declare the type with unwrapAs<T>()(…) from lib/api.ts.`);
    }
  }

  return { scanned: files.length, violations };
}

function main() {
  const { scanned, violations } = scanUnwrapCasts(defaultSource);

  if (violations.length > 0) {
    throw new Error(`Casts over unwrap (${violations.length}):\n  ${violations.join('\n  ')}`);
  }

  process.stdout.write(
    [
      'Tracon UI response types',
      `  scanned    : ${scanned} source files under src/`,
      '  casts      : 0 casts over an unwrap result',
      '',
    ].join('\n'),
  );
}

if (process.argv[1] !== undefined && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main();
}
