import { describe, expect, it } from 'vitest';
import {
  computeLayers,
  foldNodeStates,
  layoutGraph,
  NODE_HEIGHT,
  NODE_TEXT_PADDING,
  NODE_WIDTH,
} from './workflow-graph';
import type { WorkflowGraphEdge, WorkflowGraphNode } from '@tracon/client';
import type { WorkflowGraph } from './server-types';

function graph(
  nodes: readonly (readonly [string, WorkflowGraphNode['kind']])[],
  edges: readonly (readonly [string, string, WorkflowGraphEdge['kind']?])[],
  startExecutorId = nodes[0]?.[0] ?? '',
): WorkflowGraph {
  return {
    name: 'test',
    startExecutorId,
    nodes: nodes.map(([id, kind]) => ({ id, label: id, kind })),
    edges: edges.map(([from, to, kind]) => ({ from, to, kind: kind ?? 'Direct' })),
    mermaid: '',
  };
}

describe('computeLayers', () => {
  it('places a chain one column per hop', () => {
    const layers = computeLayers(
      graph(
        [
          ['a', 'Agent'],
          ['b', 'Agent'],
          ['out', 'Output'],
        ],
        [
          ['a', 'b'],
          ['b', 'out'],
        ],
      ),
    );

    expect(layers.get('a')).toBe(0);
    expect(layers.get('b')).toBe(1);
    expect(layers.get('out')).toBe(2);
  });

  it('puts fan-out targets in the same column', () => {
    const layers = computeLayers(
      graph(
        [
          ['start', 'Orchestration'],
          ['a', 'Agent'],
          ['b', 'Agent'],
        ],
        [
          ['start', 'a', 'FanOut'],
          ['start', 'b', 'FanOut'],
        ],
      ),
    );

    expect(layers.get('a')).toBe(1);
    expect(layers.get('b')).toBe(1);
  });

  it('settles on a cycle instead of pushing columns forever', () => {
    // GroupChat sends every participant back to its host. A layering pass that
    // re-placed an already-placed node would never terminate.
    const layers = computeLayers(
      graph(
        [
          ['host', 'Orchestration'],
          ['a', 'Agent'],
          ['b', 'Agent'],
        ],
        [
          ['host', 'a'],
          ['host', 'b'],
          ['a', 'host'],
          ['b', 'host'],
        ],
      ),
    );

    expect(layers.get('host')).toBe(0);
    expect(layers.get('a')).toBe(1);
    expect(layers.get('b')).toBe(1);
  });

  it('still places a node the start cannot reach', () => {
    // Dropping it would silently lose part of a graph that really exists.
    const layers = computeLayers(
      graph(
        [
          ['a', 'Agent'],
          ['orphan', 'Agent'],
        ],
        [],
      ),
    );

    expect(layers.get('orphan')).toBeGreaterThan(0);
  });

  it('returns nothing for an empty graph', () => {
    expect(computeLayers(graph([], [])).size).toBe(0);
  });

  it('places a join after its longest incoming path, not its shortest', () => {
    // `final` is two hops from `plan` through `qa` but three through
    // `script` → `audio`. Placing it by the shorter path puts it in the same
    // column as `audio`, and the plain forward edge between them is then drawn
    // as a loop.
    const layers = computeLayers(
      graph(
        [
          ['plan', 'Function'],
          ['qa', 'Function'],
          ['script', 'Function'],
          ['audio', 'Function'],
          ['final', 'Orchestration'],
        ],
        [
          ['plan', 'qa'],
          ['plan', 'script'],
          ['qa', 'final'],
          ['script', 'audio'],
          ['audio', 'final'],
        ],
      ),
    );

    expect(layers.get('audio')).toBe(2);
    expect(layers.get('final')).toBe(3);
  });

  it('keeps a cycle settled while placing the rest by longest path', () => {
    const layers = computeLayers(
      graph(
        [
          ['a', 'Agent'],
          ['b', 'Agent'],
          ['c', 'Agent'],
          ['d', 'Output'],
        ],
        [
          ['a', 'b'],
          ['b', 'c'],
          ['c', 'a'],
          ['a', 'd'],
          ['c', 'd'],
        ],
      ),
    );

    expect(layers.get('a')).toBe(0);
    expect(layers.get('b')).toBe(1);
    expect(layers.get('c')).toBe(2);
    expect(layers.get('d')).toBe(3);
  });
});

describe('layoutGraph', () => {
  it('grows to the right, one column per layer', () => {
    const layout = layoutGraph(
      graph(
        [
          ['a', 'Agent'],
          ['b', 'Agent'],
        ],
        [['a', 'b']],
      ),
    );

    const [first, second] = layout.nodes;

    expect(first?.x).toBeLessThan(second?.x ?? 0);
    expect(layout.width).toBeGreaterThan(NODE_WIDTH * 2);
    expect(layout.height).toBeGreaterThan(0);
  });

  it('centres a single node against a taller column', () => {
    const layout = layoutGraph(
      graph(
        [
          ['start', 'Orchestration'],
          ['a', 'Agent'],
          ['b', 'Agent'],
        ],
        [
          ['start', 'a'],
          ['start', 'b'],
        ],
      ),
    );

    const start = layout.nodes.find((node) => node.id === 'start');
    const a = layout.nodes.find((node) => node.id === 'a');
    const b = layout.nodes.find((node) => node.id === 'b');

    expect(start?.y).toBeGreaterThan(a?.y ?? 0);
    expect(start?.y).toBeLessThan(b?.y ?? 0);
  });

  it('marks a loop as backwards and routes it under the row', () => {
    const layout = layoutGraph(
      graph(
        [
          ['host', 'Orchestration'],
          ['a', 'Agent'],
        ],
        [
          ['host', 'a'],
          ['a', 'host'],
        ],
      ),
    );

    const back = layout.edges.find((edge) => edge.from === 'a' && edge.to === 'host');

    expect(back?.backwards).toBe(true);
    expect(back?.path.startsWith('M ')).toBe(true);
  });

  it('draws no loop for a graph without a cycle', () => {
    const layout = layoutGraph(
      graph(
        [
          ['plan', 'Function'],
          ['assessment', 'Function'],
          ['image', 'Function'],
          ['script', 'Function'],
          ['qa', 'Function'],
          ['audio', 'Function'],
          ['final', 'Orchestration'],
        ],
        [
          ['plan', 'assessment'],
          ['plan', 'image'],
          ['plan', 'script'],
          ['plan', 'qa'],
          ['assessment', 'final'],
          ['image', 'final'],
          ['qa', 'final'],
          ['script', 'audio'],
          ['audio', 'final'],
        ],
      ),
    );

    expect(layout.edges.filter((edge) => edge.backwards)).toEqual([]);
  });

  it('routes a self loop as a visible arc rather than a line onto itself', () => {
    const layout = layoutGraph(graph([['a', 'Agent']], [['a', 'a']]));
    const loop = layout.edges[0];
    const numbers = (loop?.path ?? '').match(/-?\d+(\.\d+)?/g)?.map(Number) ?? [];

    expect(loop?.backwards).toBe(true);
    // The first point is where the arc leaves, the last where it arrives.
    expect(numbers[0]).not.toBe(numbers[numbers.length - 2]);
  });

  it('widens a box until its whole label fits', () => {
    const long = 'content-podcast-audio-with-a-very-long-executor-id';
    const measure = (label: string): number => label.length * 7;
    const layout = layoutGraph(
      graph(
        [
          ['start', 'Function'],
          [long, 'Function'],
          ['short', 'Function'],
        ],
        [
          ['start', long],
          ['start', 'short'],
        ],
      ),
      measure,
    );

    const box = layout.nodes.find((node) => node.id === long);
    const sibling = layout.nodes.find((node) => node.id === 'short');
    const start = layout.nodes.find((node) => node.id === 'start');

    expect(box?.width).toBeGreaterThanOrEqual(measure(long) + 2 * NODE_TEXT_PADDING);
    // One column shares one width, so the column stays a straight line.
    expect(sibling?.width).toBe(box?.width);
    // A short label never shrinks below the default box.
    expect(start?.width).toBe(NODE_WIDTH);
    // The wider column pushes the canvas, not into its neighbour.
    expect(layout.width).toBeGreaterThanOrEqual((box?.x ?? 0) + (box?.width ?? 0));
    expect(box?.x).toBeGreaterThanOrEqual((start?.x ?? 0) + (start?.width ?? 0));
  });

  it('drops an edge whose endpoint is not in the graph', () => {
    // A line to nowhere is worse than no line.
    const layout = layoutGraph(graph([['a', 'Agent']], [['a', 'ghost']]));

    expect(layout.edges).toHaveLength(0);
  });

  it('gives every node a path-safe finite position', () => {
    const layout = layoutGraph(
      graph(
        [
          ['a', 'Agent'],
          ['b', 'Agent'],
          ['c', 'Output'],
        ],
        [
          ['a', 'b'],
          ['b', 'c'],
        ],
      ),
    );

    for (const node of layout.nodes) {
      expect(Number.isFinite(node.x)).toBe(true);
      expect(Number.isFinite(node.y)).toBe(true);
    }

    for (const edge of layout.edges) {
      expect(edge.path).not.toContain('NaN');
    }
  });
});

describe('foldNodeStates', () => {
  it('follows a node from running to done', () => {
    const states = foldNodeStates([
      { type: 'ExecutorInvoked', text: 'a' },
      { type: 'ExecutorCompleted', text: 'a' },
    ]);

    expect(states.get('a')).toBe('done');
  });

  it('keeps a failure even when the executor runs again', () => {
    // Handoff and GroupChat re-enter the same executor; a later success must not
    // hide the failure that already happened.
    const states = foldNodeStates([
      { type: 'ExecutorInvoked', text: 'a' },
      { type: 'ExecutorFailed', text: 'a' },
      { type: 'ExecutorInvoked', text: 'a' },
      { type: 'ExecutorCompleted', text: 'a' },
    ]);

    expect(states.get('a')).toBe('failed');
  });

  it('ignores events that are not executor events', () => {
    // `MessageDelta` carries model text in the same field. Folding it in would
    // invent a node for every sentence the model streamed.
    const states = foldNodeStates([
      { type: 'MessageDelta', text: 'merhaba' },
      { type: 'ExecutorInvoked', text: null },
      { type: 'ExecutorInvoked', text: '' },
    ]);

    expect(states.size).toBe(0);
  });
});

/**
 * Every promise the drawing makes, checked on the graph that first broke it and
 * on a few hundred generated ones — chains, fan-outs, joins of unequal length,
 * skipped columns, cycles, self loops, unreachable nodes and long labels.
 */
describe('layout invariants', () => {
  /** Width per character the tests measure labels with. */
  const measure = (label: string): number => label.length * 6.5;

  /** The content-generation graph a consumer reported, edge for edge. */
  const contentGeneration = graph(
    [
      ['content-plan', 'Function'],
      ['content-assessment', 'Function'],
      ['content-image', 'Function'],
      ['content-podcast-script', 'Function'],
      ['content-qa', 'Function'],
      ['content-finalize', 'Orchestration'],
      ['content-podcast-audio', 'Function'],
    ],
    [
      ['content-plan', 'content-assessment', 'FanOut'],
      ['content-plan', 'content-image', 'FanOut'],
      ['content-plan', 'content-podcast-script', 'FanOut'],
      ['content-plan', 'content-qa', 'FanOut'],
      ['content-assessment', 'content-finalize', 'FanIn'],
      ['content-image', 'content-finalize', 'FanIn'],
      ['content-qa', 'content-finalize', 'FanIn'],
      ['content-podcast-script', 'content-podcast-audio'],
      ['content-podcast-audio', 'content-finalize', 'FanIn'],
    ],
  );

  it('draws the reported graph with no loop and the join last', () => {
    const layout = layoutGraph(contentGeneration, measure);
    const finalize = layout.nodes.find((node) => node.id === 'content-finalize');
    const audio = layout.nodes.find((node) => node.id === 'content-podcast-audio');

    expect(layout.edges.filter((edge) => edge.backwards)).toEqual([]);
    expect(finalize?.layer).toBe(3);
    expect(audio?.layer).toBe(2);
    expectInvariants(contentGeneration, layout, measure);
  });

  it('holds on generated graphs', () => {
    const random = seeded(20261208);

    for (let round = 0; round < 400; round += 1) {
      const generated = randomGraph(random);
      const layout = layoutGraph(generated, measure);

      expectInvariants(generated, layout, measure, `graph #${round}`);
    }
  });

  it('holds on a loop between two nodes in the same column', () => {
    // Handoff lets two specialists pass the conversation back and forth.
    const handoff = graph(
      [
        ['router', 'Agent'],
        ['billing', 'Agent'],
        ['support', 'Agent'],
      ],
      [
        ['router', 'billing'],
        ['router', 'support'],
        ['billing', 'support'],
        ['support', 'billing'],
        ['billing', 'router'],
        ['support', 'router'],
      ],
    );

    expectInvariants(handoff, layoutGraph(handoff, measure), measure);
  });

  it('marks as a loop only an edge that really closes a cycle', () => {
    const random = seeded(7);

    for (let round = 0; round < 200; round += 1) {
      // Edges only from an earlier node to a later one: never a cycle.
      const generated = randomGraph(random, { acyclic: true });
      const layout = layoutGraph(generated, measure);

      expect(layout.edges.filter((edge) => edge.backwards), `graph #${round}`).toEqual([]);
    }
  });
});

/**
 * Checks every promise of the drawing and fails once, listing what broke.
 * Collecting first keeps a few hundred graphs fast: one `expect` per point
 * would cost seconds.
 */
function expectInvariants(
  input: WorkflowGraph,
  layout: ReturnType<typeof layoutGraph>,
  measure: (label: string) => number,
  name = input.name,
): void {
  const problems: string[] = [];
  const check = (holds: boolean, problem: () => string): void => {
    if (!holds) {
      problems.push(`${name}: ${problem()}`);
    }
  };

  const ids = new Set(input.nodes.map((node) => node.id));
  const boxes = new Map(
    layout.nodes.map((node) => [
      node.id,
      { id: node.id, left: node.x, top: node.y, right: node.x + node.width, bottom: node.y + NODE_HEIGHT },
    ]),
  );

  // Every node is drawn once, and every edge whose ends exist is drawn.
  check(
    JSON.stringify(layout.nodes.map((node) => node.id).sort()) === JSON.stringify([...ids].sort()),
    () => 'the drawn nodes are not the graph\'s nodes',
  );
  check(
    layout.edges.length === input.edges.filter((edge) => ids.has(edge.from) && ids.has(edge.to)).length,
    () => 'an edge is missing or drawn twice',
  );

  for (const node of layout.nodes) {
    // The whole label fits, with room on both sides, and no box shrinks.
    check(
      node.width >= measure(node.label) + 2 * NODE_TEXT_PADDING,
      () => `the label of ${node.id} does not fit its ${node.width} wide box`,
    );
    check(node.width >= NODE_WIDTH, () => `${node.id} is narrower than the default box`);

    // One column, one width, one left edge.
    for (const other of layout.nodes) {
      if (node.layer === other.layer) {
        check(
          node.width === other.width && node.x === other.x,
          () => `${node.id} and ${other.id} share a column but not its box`,
        );
      }
    }
  }

  // No two boxes overlap, and every box is on the canvas.
  const boxList = [...boxes.values()];

  for (const [index, box] of boxList.entries()) {
    check(
      box.left >= 0 && box.top >= 0 && box.right <= layout.width && box.bottom <= layout.height,
      () => `${box.id} is off the canvas`,
    );

    for (const other of boxList.slice(index + 1)) {
      check(
        box.right <= other.left ||
          other.right <= box.left ||
          box.bottom <= other.top ||
          other.bottom <= box.top,
        () => `${box.id} overlaps ${other.id}`,
      );
    }
  }

  const layerOf = new Map(layout.nodes.map((node) => [node.id, node.layer]));

  for (const edge of layout.edges) {
    const label = `${edge.from} -> ${edge.to}`;
    const from = layerOf.get(edge.from) ?? 0;
    const to = layerOf.get(edge.to) ?? 0;

    // A line that is not a loop points right; a loop points back.
    check(edge.backwards === to <= from, () => `${label} is marked the wrong way`);

    const points = samplePath(edge.path);
    const first = points[0];
    const last = points[points.length - 1];

    // It leaves its source on the right edge and arrives on the target's left,
    // level with the middle of each box.
    check(
      first !== undefined &&
        Math.abs(first.x - boxes.get(edge.from)!.right) < 0.1 &&
        Math.abs(first.y - (boxes.get(edge.from)!.top + NODE_HEIGHT / 2)) < 0.1,
      () => `${label} does not leave from its source's right side`,
    );
    check(
      last !== undefined &&
        Math.abs(last.x - boxes.get(edge.to)!.left) < 0.1 &&
        Math.abs(last.y - (boxes.get(edge.to)!.top + NODE_HEIGHT / 2)) < 0.1,
      () => `${label} does not arrive on its target's left side`,
    );

    for (const point of points) {
      check(
        point.x >= 0 && point.x <= layout.width && point.y >= 0 && point.y <= layout.height,
        () => `${label} leaves the canvas at ${point.x},${point.y}`,
      );

      // Never inside a box, its own two ends included.
      for (const box of boxList) {
        check(
          !(
            point.x > box.left + 0.5 &&
            point.x < box.right - 0.5 &&
            point.y > box.top + 0.5 &&
            point.y < box.bottom - 0.5
          ),
          () => `${label} crosses ${box.id} at ${point.x},${point.y}`,
        );
      }
    }
  }

  // With the loops taken out, what is left has no cycle.
  check(!hasCycle(layout.edges.filter((edge) => !edge.backwards)), () => 'the forward edges hold a cycle');

  // A loop is drawn only where the graph really has a cycle: its target
  // reaches its source.
  const reach = (from: string): Set<string> => {
    const seen = new Set([from]);
    const pending = [from];

    for (let id = pending.pop(); id !== undefined; id = pending.pop()) {
      for (const edge of layout.edges) {
        if (edge.from === id && !seen.has(edge.to)) {
          seen.add(edge.to);
          pending.push(edge.to);
        }
      }
    }

    return seen;
  };

  for (const edge of layout.edges.filter((candidate) => candidate.backwards)) {
    check(reach(edge.to).has(edge.from), () => `${edge.from} -> ${edge.to} is drawn as a loop but closes no cycle`);
  }

  // Two loops never share a stretch of line, so each can be followed to its end.
  // The stub leaving a box and the stub entering one are left out: every line
  // leaves a box from the middle of its right side and enters from the middle
  // of its left, so two loops from one source or to one target meet there, as
  // any two arrows into one box do.
  const loopRuns = layout.edges
    .map((edge, index) => ({ edge, index }))
    .filter(({ edge }) => edge.backwards)
    .map(({ edge, index }) => ({
      name: `${edge.from} -> ${edge.to} (#${index})`,
      runs: straightRuns(edge.path).slice(1, -1),
    }));

  for (const [index, loop] of loopRuns.entries()) {
    for (const other of loopRuns.slice(index + 1)) {
      for (const run of loop.runs) {
        for (const otherRun of other.runs) {
          check(!sharesLine(run, otherRun), () => `${loop.name} and ${other.name} share a line`);
        }
      }
    }
  }

  // Only the first few, so a broken layout fails readably.
  expect(problems.slice(0, 10)).toEqual([]);
}

function hasCycle(edges: readonly { from: string; to: string }[]): boolean {
  const waiting = new Map<string, number>();

  for (const edge of edges) {
    waiting.set(edge.from, waiting.get(edge.from) ?? 0);
    waiting.set(edge.to, (waiting.get(edge.to) ?? 0) + 1);
  }

  const ready = [...waiting].filter(([, count]) => count === 0).map(([id]) => id);
  let placed = 0;

  for (let id = ready.pop(); id !== undefined; id = ready.pop()) {
    placed += 1;

    for (const edge of edges) {
      if (edge.from === id) {
        const left = (waiting.get(edge.to) ?? 0) - 1;
        waiting.set(edge.to, left);

        if (left === 0) {
          ready.push(edge.to);
        }
      }
    }
  }

  return placed !== waiting.size;
}

interface Run {
  x1: number;
  y1: number;
  x2: number;
  y2: number;
}

/** The straight, level or upright `L` stretches of a path. */
function straightRuns(path: string): Run[] {
  const tokens = path.match(/[MLCQ]|-?\d+(\.\d+)?/g) ?? [];
  const runs: Run[] = [];
  const arity: Record<string, number> = { M: 2, L: 2, C: 6, Q: 4 };
  let index = 0;
  let x = 0;
  let y = 0;

  while (index < tokens.length) {
    const command = tokens[index++]!;
    const values = tokens.slice(index, index + (arity[command] ?? 0)).map(Number);
    index += arity[command] ?? 0;
    const endX = values[values.length - 2]!;
    const endY = values[values.length - 1]!;

    if (command === 'L' && (endX === x || endY === y)) {
      runs.push({ x1: x, y1: y, x2: endX, y2: endY });
    }

    x = endX;
    y = endY;
  }

  return runs;
}

/** True when two level or upright runs lie on one line and overlap. */
function sharesLine(a: Run, b: Run): boolean {
  const overlap = (a1: number, a2: number, b1: number, b2: number): boolean =>
    Math.min(Math.max(a1, a2), Math.max(b1, b2)) - Math.max(Math.min(a1, a2), Math.min(b1, b2)) > 1;

  if (a.x1 === a.x2 && b.x1 === b.x2 && Math.abs(a.x1 - b.x1) < 1) {
    return overlap(a.y1, a.y2, b.y1, b.y2);
  }

  if (a.y1 === a.y2 && b.y1 === b.y2 && Math.abs(a.y1 - b.y1) < 1) {
    return overlap(a.x1, a.x2, b.x1, b.x2);
  }

  return false;
}

/** Points along an SVG path of `M`, `L`, `C` and `Q` commands, close together. */
function samplePath(path: string): { x: number; y: number }[] {
  const tokens = path.match(/[MLCQ]|-?\d+(\.\d+)?/g) ?? [];
  const points: { x: number; y: number }[] = [];
  let index = 0;
  let current = { x: 0, y: 0 };
  const next = (): number => Number(tokens[index++]);

  while (index < tokens.length) {
    const command = tokens[index++];

    if (command === 'M') {
      current = { x: next(), y: next() };
      points.push(current);
    } else if (command === 'L') {
      const end = { x: next(), y: next() };

      for (let step = 1; step <= 40; step += 1) {
        const t = step / 40;
        points.push({ x: current.x + (end.x - current.x) * t, y: current.y + (end.y - current.y) * t });
      }

      current = end;
    } else if (command === 'C') {
      const a = { x: next(), y: next() };
      const b = { x: next(), y: next() };
      const end = { x: next(), y: next() };

      for (let step = 1; step <= 40; step += 1) {
        const t = step / 40;
        const u = 1 - t;
        points.push({
          x: u * u * u * current.x + 3 * u * u * t * a.x + 3 * u * t * t * b.x + t * t * t * end.x,
          y: u * u * u * current.y + 3 * u * u * t * a.y + 3 * u * t * t * b.y + t * t * t * end.y,
        });
      }

      current = end;
    } else if (command === 'Q') {
      const a = { x: next(), y: next() };
      const end = { x: next(), y: next() };

      for (let step = 1; step <= 40; step += 1) {
        const t = step / 40;
        const u = 1 - t;
        points.push({
          x: u * u * current.x + 2 * u * t * a.x + t * t * end.x,
          y: u * u * current.y + 2 * u * t * a.y + t * t * end.y,
        });
      }

      current = end;
    } else {
      throw new Error(`Unexpected path command ${command} in ${path}`);
    }
  }

  return points;
}

/** A small deterministic generator, so a failure names a graph that can be replayed. */
function seeded(seed: number): () => number {
  let state = seed >>> 0;

  return () => {
    state = (state * 1664525 + 1013904223) >>> 0;

    return state / 2 ** 32;
  };
}

function randomGraph(random: () => number, options: { acyclic?: boolean } = {}): WorkflowGraph {
  const count = 1 + Math.floor(random() * 11);
  const kinds: WorkflowGraphNode['kind'][] = ['Agent', 'Function', 'Orchestration', 'Output'];
  const nodes = Array.from({ length: count }, (_, index) => {
    // Labels from one character to well past what the old box could hold.
    const length = 1 + Math.floor(random() * 48);
    const id = `n${index}-${'x'.repeat(length)}`;

    return [id, kinds[Math.floor(random() * kinds.length)]!] as const;
  });
  const edges: (readonly [string, string])[] = [];
  const density = 0.15 + random() * 0.35;

  for (let from = 0; from < count; from += 1) {
    for (let to = 0; to < count; to += 1) {
      if (options.acyclic === true && to <= from) {
        continue;
      }

      if (random() < (to > from ? density : density / 3)) {
        edges.push([nodes[from]![0], nodes[to]![0]]);
      }
    }
  }

  // Now and then the same pair twice, and an edge to a node that is not there.
  if (edges.length > 0 && random() < 0.2) {
    edges.push(edges[0]!);
  }

  if (random() < 0.1) {
    edges.push([nodes[0]![0], 'ghost']);
  }

  return graph(nodes, edges);
}
