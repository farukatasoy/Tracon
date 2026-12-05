import { readFileSync, readdirSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

/**
 * The gate that stops screens from hand-rolling bordered surfaces outside the
 * primitive layer.
 *
 * Every panel, nested surface, inset band, and inline chip belongs to the
 * primitive files listed in `PRIMITIVE_FILES`. A screen that pairs a surface
 * background (`bg-panel` / `bg-raised`) with a line border (`border-line*`)
 * inside its own `className` bypasses the radius and elevation scale.
 */
const root = resolve(import.meta.dirname, '..');
const defaultSource = resolve(root, 'src');

/** Files that own surface, overlay, and control primitives. */
export const PRIMITIVE_FILES = new Set([
  'components/ui.tsx',
  'components/layout.tsx',
  'components/dialog.tsx',
  'components/menu.tsx',
  'components/command-palette.tsx',
  'components/tooltip.tsx',
  'components/status-dot.tsx',
  'components/toolbar.tsx',
]);

const SURFACE_BG = /\b(?:[a-z-]+:)?bg-(?:panel|raised)(?:\/\d+)?\b/;
const SURFACE_BORDER = /\bborder-line(?:-strong)?\b/;

function sourceFiles(directory) {
  const found = [];

  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name);

    if (entry.isDirectory()) {
      found.push(...sourceFiles(path));
    } else if (/\.tsx?$/.test(entry.name) && !/\.test\.tsx?$/.test(entry.name)) {
      found.push(path);
    }
  }

  return found;
}

function classNameRegions(text) {
  const regions = [];

  for (const match of text.matchAll(/className=/g)) {
    let index = match.index + match[0].length;
    const line = text.slice(0, index).split('\n').length;

    if (text[index] === '"' || text[index] === "'") {
      const quote = text[index];
      const end = text.indexOf(quote, index + 1);
      regions.push({ line, text: text.slice(index + 1, end === -1 ? text.length : end) });
      continue;
    }

    if (text[index] !== '{') {
      continue;
    }

    let depth = 0;
    const start = index;

    for (; index < text.length; index++) {
      if (text[index] === '{') depth++;
      else if (text[index] === '}' && --depth === 0) break;
    }

    regions.push({
      line,
      text: text.slice(start, index).replace(/\/\*[\s\S]*?\*\//g, ' ').replace(/\/\/[^\n]*/g, ' '),
    });
  }

  return regions;
}

/**
 * Scans `sourceDir` for surface leaks outside `PRIMITIVE_FILES`.
 *
 * @param {string} sourceDir
 * @returns {{ scanned: number, violations: string[] }}
 */
export function scanSurfaceLeaks(sourceDir = defaultSource) {
  const files = sourceFiles(sourceDir);
  const violations = [];

  for (const file of files) {
    const rel = relative(sourceDir, file).replace(/\\/g, '/');

    if (PRIMITIVE_FILES.has(rel)) {
      continue;
    }

    const text = readFileSync(file, 'utf8');

    for (const region of classNameRegions(text)) {
      if (SURFACE_BG.test(region.text) && SURFACE_BORDER.test(region.text)) {
        violations.push(
          `${rel}:${region.line} combines a surface background (bg-panel/bg-raised) with border-line outside primitives. ` +
            'Use Surface, Panel, PanelBand, Chip, ToggleChip, or TextArea from components/ui.tsx.',
        );
      }
    }
  }

  return { scanned: files.length, violations };
}

function main() {
  const { scanned, violations } = scanSurfaceLeaks(defaultSource);

  if (violations.length > 0) {
    throw new Error(`Console surface leaks (${violations.length}):\n  ${violations.join('\n  ')}`);
  }

  process.stdout.write(
    [
      'Tracon UI surface layer',
      `  scanned    : ${scanned} source files under src/`,
      '  leaks      : 0 hand-rolled surfaces outside primitives',
      '',
    ].join('\n'),
  );
}

if (process.argv[1] !== undefined && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main();
}
