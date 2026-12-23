import { readFileSync, readdirSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { parseAst } from 'vite';

/**
 * The gate that keeps `unwrap(…) as T` from coming back.
 *
 * `unwrap` returns the type the schema documents. A cast over it is only checked for "sufficient overlap", so it also
 * accepts another shape: a list declared for an endpoint that answers an object, and the screen stays empty.
 * `unwrapAs<T>()(…)` in `lib/api.ts` is the checked form; this refuses the old one, and `any` as the declared type,
 * which would accept every shape again.
 *
 * It reads each file's syntax tree and follows the result of the call inside that file: through `await`, parentheses,
 * `!`, another cast, `??`, `||`, either branch of a conditional, `catch` and `finally`, the parameter of a `then`
 * callback, and a variable it was assigned to. A cast on something computed from the result, such as one of its fields,
 * is not reported.
 *
 * What it does not follow: a value that left the function that called `unwrap`. One returned to a caller, read from a
 * query's `data`, or put into another object or list first can still be cast.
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

const FUNCTIONS = new Set(['ArrowFunctionExpression', 'FunctionExpression', 'FunctionDeclaration']);

const BLOCKS = new Set([
  'Program',
  'BlockStatement',
  'StaticBlock',
  'SwitchStatement',
  'ForStatement',
  'ForInStatement',
  'ForOfStatement',
  'CatchClause',
]);

/** Promise methods that resolve to what the promise before them resolved to, unless that one failed. */
const PASS_THROUGH = new Set(['catch', 'finally']);

const CAST_MESSAGE = 'casts the result of unwrap. Declare the type with unwrapAs<T>()(…) from lib/api.ts.';
const ANY_MESSAGE = 'declares any for a response, which accepts every shape. Name the type the screen reads.';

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

const isMethodCall = (node, names) =>
  node.callee.type === 'MemberExpression' && names.has(node.callee.property.name);

/** The names a binding pattern introduces. */
function boundNames(pattern) {
  switch (pattern?.type) {
    case 'Identifier':
      return [pattern.name];
    case 'AssignmentPattern':
      return boundNames(pattern.left);
    case 'RestElement':
      return boundNames(pattern.argument);
    case 'ArrayPattern':
      return pattern.elements.flatMap(boundNames);
    case 'ObjectPattern':
      return pattern.properties.flatMap((property) => boundNames(property.value ?? property.argument));
    default:
      return [];
  }
}

/** The names a function or block declares for its own body, so that a same name outside is not mistaken for them. */
function declaredNames(node) {
  if (FUNCTIONS.has(node.type)) {
    return [...node.params.flatMap(boundNames), ...boundNames(node.id)];
  }

  if (node.type === 'CatchClause') {
    return boundNames(node.param);
  }

  const statements =
    node.type === 'SwitchStatement'
      ? node.cases.flatMap((branch) => branch.consequent)
      : Array.isArray(node.body)
        ? node.body
        : [node.init ?? node.left];

  return statements.flatMap((statement) => {
    const declaration = statement?.type === 'ExportNamedDeclaration' ? statement.declaration : statement;

    if (declaration?.type === 'VariableDeclaration') {
      return declaration.declarations.flatMap((declarator) => boundNames(declarator.id));
    }

    return declaration?.type === 'FunctionDeclaration' ? boundNames(declaration.id) : [];
  });
}

/** The nearest scope that declares `name`, or `null` for a global or an import. */
function owner(scope, name) {
  for (let current = scope; current !== null; current = current.parent) {
    if (current.names.has(name)) {
      return current;
    }
  }

  return null;
}

/** Whether the value of `node` is what `unwrap` or `unwrapAs` resolved to. */
function yieldsUnwrap(node, scope) {
  switch (node.type) {
    case 'Identifier':
      return owner(scope, node.name)?.names.get(node.name) === true;
    case 'CallExpression': {
      const callee = node.callee;

      if (isName(callee, 'unwrap') || (callee.type === 'CallExpression' && isName(callee.callee, 'unwrapAs'))) {
        return true;
      }

      return isMethodCall(node, PASS_THROUGH) && yieldsUnwrap(callee.object, scope);
    }
    case 'AwaitExpression':
      return yieldsUnwrap(node.argument, scope);
    case 'ConditionalExpression':
      return yieldsUnwrap(node.consequent, scope) || yieldsUnwrap(node.alternate, scope);
    case 'LogicalExpression':
      return yieldsUnwrap(node.left, scope) || yieldsUnwrap(node.right, scope);
    default:
      return WRAPPERS.has(node.type) && yieldsUnwrap(node.expression, scope);
  }
}

/** `as unknown` and `as const` name no shape; a cast over one of them is still reported. */
function namesShape(cast) {
  const type = cast.typeAnnotation;

  return type.type !== 'TSUnknownKeyword' && type.typeName?.name !== 'const';
}

function holdsAny(node) {
  if (node === null || typeof node !== 'object') {
    return false;
  }

  return node.type === 'TSAnyKeyword' || Object.values(node).some(holdsAny);
}

/**
 * Walks one syntax tree and calls `report` for every node that casts, or declares `any` for, a response.
 */
function inspect(tree, report) {
  // `then` callbacks whose parameter receives a result.
  const receivers = new Set();

  const walk = (node, scope) => {
    if (node === null || typeof node !== 'object') {
      return;
    }

    let inner = scope;

    if (FUNCTIONS.has(node.type) || BLOCKS.has(node.type)) {
      inner = { parent: scope, names: new Map(declaredNames(node).map((name) => [name, false])) };

      if (receivers.has(node) && node.params[0]?.type === 'Identifier') {
        inner.names.set(node.params[0].name, true);
      }
    }

    if (CASTS.has(node.type) && namesShape(node) && yieldsUnwrap(node.expression, inner)) {
      report(node, CAST_MESSAGE);
    }

    if (node.type === 'CallExpression') {
      const callee = node.callee;

      if ((isName(callee, 'unwrap') || isName(callee, 'unwrapAs')) && holdsAny(node.typeArguments)) {
        report(node, ANY_MESSAGE);
      }

      if (isMethodCall(node, new Set(['then'])) && yieldsUnwrap(callee.object, inner) && node.arguments[0]) {
        receivers.add(node.arguments[0]);
      }
    }

    // A variable that is given a result holds one from here on.
    const [target, value] =
      node.type === 'VariableDeclarator'
        ? [node.id, node.init]
        : node.type === 'AssignmentExpression'
          ? [node.left, node.right]
          : [null, null];

    if (target?.type === 'Identifier' && value && yieldsUnwrap(value, inner)) {
      owner(inner, target.name)?.names.set(target.name, true);
    }

    for (const child of Object.values(node)) {
      walk(child, inner);
    }
  };

  walk(tree, null);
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
    const lines = new Map();

    inspect(parseAst(text, { lang: file.endsWith('x') ? 'tsx' : 'ts' }, rel), (node, message) => {
      lines.set(text.slice(0, node.start).split('\n').length, message);
    });

    for (const [line, message] of [...lines].sort(([a], [b]) => a - b)) {
      violations.push(`${rel}:${line} ${message}`);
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
