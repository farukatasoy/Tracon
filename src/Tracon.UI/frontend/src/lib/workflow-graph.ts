import type { WorkflowEdgeKind, WorkflowNodeKind } from '@tracon/client';
import type { WorkflowGraph } from './server-types';

/**
 * Layered layout for a workflow graph.
 *
 * Hand written rather than pulled from a graph library, for the same reason the
 * trace waterfall is hand drawn: the bundle has a hard gzip budget enforced at
 * build time and mermaid.js alone costs around 100 KB gzipped —
 * roughly 40% of the budget for a single screen.
 *
 * The layout is a small layered drawing, and it promises that no line runs
 * through a box:
 *
 * - The edges that close a cycle are found by a depth-first walk from the start
 *   node. Only those are drawn as loops. Every other edge points right.
 * - Each node sits one column right of the LONGEST path that reaches it, so a
 *   join waits for its slowest branch. A shortest-path column would put the
 *   join next to that branch and draw the plain edge between them as a loop.
 * - An edge that skips columns passes through an empty slot in each column it
 *   crosses, so it never cuts through a box in between.
 * - A loop leaves its source on the right, runs in a lane under the row and
 *   enters its target from the left, so it only ever crosses gaps. Each loop
 *   has its own lane and its own runs beside the columns, so two loops never
 *   share a line and each can be followed to its end.
 * - A column is as wide as its longest label, so a label is never cut short.
 *
 * When a graph is still too tangled to read, the escape hatch is the
 * "Copy Mermaid" button — the server hands us Microsoft Agent Framework's own
 * Mermaid text, which any external tool can lay out.
 */

/** The narrowest a node box gets, in SVG units. A longer label widens its column. */
export const NODE_WIDTH = 148;

/** Node box height in SVG units. */
export const NODE_HEIGHT = 40;

/** Space kept between a label and each side of its box. */
export const NODE_TEXT_PADDING = 12;

const LAYER_GAP = 72;
const ROW_GAP = 18;
const PADDING = 16;

/** The slot an edge takes when it passes through a column it does not stop in. */
const PASS_HEIGHT = 8;

/** How far under the row the first loop runs, and the room left under the last. */
const LANE_MARGIN = 8;

/** Distance between two loops' lanes under the row. */
const LANE_STEP = 8;

/** How far beside a column the loop nearest to it runs up or down. */
const CHANNEL_FIRST = 10;

/** Distance between two loops running up or down beside the same column, at most. */
const CHANNEL_STEP = 6;

/** Radius of a loop's corners. Less than `CHANNEL_FIRST`, so a corner stays out of the box. */
const CORNER = 6;

/** Width of a label in SVG units. */
export type MeasureLabel = (label: string) => number;

/**
 * A generous guess at a label's width, for when nothing can measure text.
 *
 * The browser measures the real text; this only covers a test runner or a
 * browser that cannot. It errs wide, because a box with spare room is fine and a
 * box that cuts its label is not.
 */
export const estimateLabelWidth: MeasureLabel = (label) => label.length * 7.5;

export interface LaidOutNode {
  id: string;
  label: string;
  kind: WorkflowNodeKind;
  agentName: string | null;
  layer: number;
  x: number;
  y: number;
  /** Box width. Every box of one column has the same width. */
  width: number;
}

export interface LaidOutEdge {
  from: string;
  to: string;
  kind: WorkflowEdgeKind;
  /** SVG path data. */
  path: string;
  /** True when the edge points at the same column or an earlier one — a loop. */
  backwards: boolean;
}

export interface GraphLayout {
  nodes: LaidOutNode[];
  edges: LaidOutEdge[];
  width: number;
  height: number;
}

/**
 * Assigns every node a column.
 *
 * A node sits one column right of the longest path from the start that reaches
 * it, counting only edges that do not close a cycle. That way every edge that is
 * not a loop points right.
 *
 * Nodes the start cannot reach are not dropped: hiding them would silently lose
 * part of a graph that really does exist. One that feeds the reachable part sits
 * as far right as its edges allow, just before what it feeds. One that is cut
 * off from it is laid out the same way in columns after everything else.
 */
export function computeLayers(graph: WorkflowGraph): Map<string, number> {
  const order = uniqueNodeIds(graph);
  const known = new Set(order);
  const start = known.has(graph.startExecutorId) ? graph.startExecutorId : order[0];
  const layers = new Map<string, number>();

  if (start === undefined) {
    return layers;
  }

  const outgoing = new Map<string, string[]>();

  for (const edge of graph.edges) {
    if (!known.has(edge.from) || !known.has(edge.to)) {
      continue;
    }

    const targets = outgoing.get(edge.from);

    if (targets === undefined) {
      outgoing.set(edge.from, [edge.to]);
    } else {
      targets.push(edge.to);
    }
  }

  const reachable = reachableFrom([start], outgoing);
  const unreachable = order.filter((id) => !reachable.has(id));
  const loops = findLoopEdges([start, ...unreachable], outgoing);
  const forwardOutgoing = new Map<string, string[]>();

  for (const [from, targets] of outgoing) {
    forwardOutgoing.set(
      from,
      targets.filter((to) => loops.get(from)?.has(to) !== true),
    );
  }

  // The reachable part, by longest path from the start.
  placeByLongestPath(
    order.filter((id) => reachable.has(id)),
    0,
    forwardOutgoing,
    layers,
  );

  // What feeds the reachable part: placed right before what it feeds.
  const feedsReachable = reachingAny(reachable, unreachable, forwardOutgoing);
  const feeders = unreachable.filter((id) => feedsReachable.has(id));

  placeBefore(feeders, forwardOutgoing, layers);

  // A feeder of the start sits left of column 0; shift everything back.
  const shift = -Math.min(0, ...layers.values());

  if (shift > 0) {
    for (const [id, layer] of layers) {
      layers.set(id, layer + shift);
    }
  }

  // What is cut off from the reachable part comes last. A feeder can point at
  // it, never the other way round, so its edges point right too.
  placeByLongestPath(
    unreachable.filter((id) => !feedsReachable.has(id)),
    Math.max(-1, ...layers.values()) + 1,
    forwardOutgoing,
    layers,
  );

  return layers;
}

/** Node ids in declaration order, each once. */
function uniqueNodeIds(graph: WorkflowGraph): string[] {
  return [...new Set(graph.nodes.map((node) => node.id))];
}

function reachableFrom(
  starts: readonly string[],
  outgoing: ReadonlyMap<string, readonly string[]>,
): Set<string> {
  const seen = new Set(starts);
  const pending = [...starts];

  for (let id = pending.pop(); id !== undefined; id = pending.pop()) {
    for (const target of outgoing.get(id) ?? []) {
      if (!seen.has(target)) {
        seen.add(target);
        pending.push(target);
      }
    }
  }

  return seen;
}

/**
 * The edges that close a cycle: those a depth-first walk finds pointing back at
 * a node still on its path, self loops included. Removing them leaves a graph
 * without cycles, which is what a longest path needs.
 *
 * The walk is iterative, so a long chain cannot overflow the call stack.
 */
function findLoopEdges(
  roots: readonly string[],
  outgoing: ReadonlyMap<string, string[]>,
): Map<string, Set<string>> {
  const loops = new Map<string, Set<string>>();
  const onPath = new Set<string>();
  const finished = new Set<string>();

  for (const root of roots) {
    if (onPath.has(root) || finished.has(root)) {
      continue;
    }

    const stack: { id: string; next: number }[] = [{ id: root, next: 0 }];
    onPath.add(root);

    while (stack.length > 0) {
      const top = stack[stack.length - 1]!;
      const targets = outgoing.get(top.id) ?? [];

      if (top.next >= targets.length) {
        stack.pop();
        onPath.delete(top.id);
        finished.add(top.id);
        continue;
      }

      const target = targets[top.next]!;
      top.next += 1;

      if (onPath.has(target)) {
        const closing = loops.get(top.id);

        if (closing === undefined) {
          loops.set(top.id, new Set([target]));
        } else {
          closing.add(target);
        }
      } else if (!finished.has(target)) {
        onPath.add(target);
        stack.push({ id: target, next: 0 });
      }
    }
  }

  return loops;
}

/**
 * Places `group` by longest path, starting at column `first`.
 *
 * Only edges between two nodes of the group count. `forward` holds no loop,
 * so every node is placed exactly once.
 */
function placeByLongestPath(
  group: readonly string[],
  first: number,
  forward: ReadonlyMap<string, readonly string[]>,
  layers: Map<string, number>,
): void {
  const members = new Set(group);
  const waiting = new Map<string, number>(group.map((id) => [id, 0]));

  for (const id of group) {
    for (const target of forward.get(id) ?? []) {
      if (members.has(target)) {
        waiting.set(target, (waiting.get(target) ?? 0) + 1);
      }
    }
  }

  const ready = group.filter((id) => waiting.get(id) === 0);

  for (const id of ready) {
    layers.set(id, Math.max(first, layers.get(id) ?? first));
  }

  // `ready` grows while it is read: a node joins once its last forward
  // predecessor is placed, so it is read after every one of them.
  for (let index = 0; index < ready.length; index += 1) {
    const id = ready[index]!;
    const depth = layers.get(id) ?? first;

    for (const target of forward.get(id) ?? []) {
      if (!members.has(target)) {
        continue;
      }

      layers.set(target, Math.max(layers.get(target) ?? first, depth + 1));

      const left = (waiting.get(target) ?? 0) - 1;
      waiting.set(target, left);

      if (left === 0) {
        ready.push(target);
      }
    }
  }
}

/** The members of `candidates` that reach a node of `targets`. */
function reachingAny(
  targets: ReadonlySet<string>,
  candidates: readonly string[],
  forward: ReadonlyMap<string, readonly string[]>,
): Set<string> {
  const incoming = new Map<string, string[]>();

  for (const [from, list] of forward) {
    for (const to of list) {
      const sources = incoming.get(to);

      if (sources === undefined) {
        incoming.set(to, [from]);
      } else {
        sources.push(from);
      }
    }
  }

  const reaching = reachableFrom([...targets], incoming);
  const members = new Set(candidates);

  return new Set([...reaching].filter((id) => members.has(id)));
}

/**
 * Places each of `group` one column left of the earliest node it points at,
 * reading the group from its last node back, so a chain of feeders lines up
 * right before what it feeds. Every node of the group reaches an already placed
 * node, so each gets a column.
 */
function placeBefore(
  group: readonly string[],
  forward: ReadonlyMap<string, readonly string[]>,
  layers: Map<string, number>,
): void {
  const members = new Set(group);
  const order: string[] = [];
  const waiting = new Map<string, number>(group.map((id) => [id, 0]));

  for (const id of group) {
    for (const target of forward.get(id) ?? []) {
      if (members.has(target)) {
        waiting.set(target, (waiting.get(target) ?? 0) + 1);
      }
    }
  }

  const ready = group.filter((id) => waiting.get(id) === 0);

  for (let index = 0; index < ready.length; index += 1) {
    const id = ready[index]!;
    order.push(id);

    for (const target of forward.get(id) ?? []) {
      if (!members.has(target)) {
        continue;
      }

      const left = (waiting.get(target) ?? 0) - 1;
      waiting.set(target, left);

      if (left === 0) {
        ready.push(target);
      }
    }
  }

  for (const id of order.reverse()) {
    const next = (forward.get(id) ?? [])
      .map((target) => layers.get(target))
      .filter((layer): layer is number => layer !== undefined);

    layers.set(id, Math.min(...next) - 1);
  }
}

/** One slot in a column: a node box, or an edge passing through. */
type Slot =
  | { type: 'node'; id: string; height: number; y: number }
  | { type: 'pass'; edge: number; height: number; y: number };

/**
 * Places every node and routes every edge.
 *
 * `measure` gives a label's width. The screen passes the browser's own
 * measurement of the rendered text; tests and environments that cannot
 * measure fall back to a generous estimate.
 */
export function layoutGraph(
  graph: WorkflowGraph,
  measure: MeasureLabel = estimateLabelWidth,
): GraphLayout {
  const layers = computeLayers(graph);
  const nodes = new Map<string, WorkflowGraph['nodes'][number]>();

  for (const node of graph.nodes) {
    if (!nodes.has(node.id)) {
      nodes.set(node.id, node);
    }
  }

  // Edges whose endpoints are not both in the graph cannot be drawn. Dropping
  // them is right: the alternative is a line to nowhere.
  const drawable = graph.edges.filter((edge) => layers.has(edge.from) && layers.has(edge.to));
  const layerCount = Math.max(0, ...layers.values()) + 1;
  const columns: Slot[][] = Array.from({ length: layerCount }, () => []);
  const slotOfNode = new Map<string, Slot>();

  for (const id of nodes.keys()) {
    const slot: Slot = { type: 'node', id, height: NODE_HEIGHT, y: 0 };
    columns[layers.get(id) ?? 0]!.push(slot);
    slotOfNode.set(id, slot);
  }

  // An edge that skips columns takes a slot in each column it passes through.
  const passes = new Map<number, Slot[]>();

  drawable.forEach((edge, index) => {
    const from = layers.get(edge.from) ?? 0;
    const to = layers.get(edge.to) ?? 0;
    const route: Slot[] = [];

    for (let layer = from + 1; layer < to; layer += 1) {
      const slot: Slot = { type: 'pass', edge: index, height: PASS_HEIGHT, y: 0 };
      columns[layer]!.push(slot);
      route.push(slot);
    }

    passes.set(index, route);
  });

  orderColumns(columns, drawable, layers, slotOfNode, passes);

  // A column is as wide as its widest label needs, and never narrower than the
  // default box.
  const columnWidths = columns.map((column) =>
    Math.max(
      NODE_WIDTH,
      ...column.map((slot) =>
        slot.type === 'node'
          ? Math.ceil(labelWidth(measure, nodes.get(slot.id)?.label ?? slot.id)) + 2 * NODE_TEXT_PADDING
          : 0,
      ),
    ),
  );

  const loops = planLoops(drawable, layers, layerCount);
  const columnX: number[] = [];
  let cursor = PADDING + loops.leftMargin;

  for (const width of columnWidths) {
    columnX.push(cursor);
    cursor += width + LAYER_GAP;
  }

  const columnHeight = (column: readonly Slot[]): number =>
    column.reduce((sum, slot) => sum + slot.height, 0) + Math.max(0, column.length - 1) * ROW_GAP;
  const tallest = Math.max(NODE_HEIGHT, ...columns.map(columnHeight));
  const rowHeight = PADDING * 2 + tallest;

  // Each column is centred vertically, so a single node in a tall graph does
  // not cling to the top edge.
  for (const column of columns) {
    let y = (rowHeight - columnHeight(column)) / 2;

    for (const slot of column) {
      slot.y = y;
      y += slot.height + ROW_GAP;
    }
  }

  const placed = new Map<string, LaidOutNode>();

  for (const [id, node] of nodes) {
    const layer = layers.get(id) ?? 0;

    placed.set(id, {
      id,
      label: node.label,
      kind: node.kind,
      agentName: node.agentName ?? null,
      layer,
      x: columnX[layer] ?? PADDING,
      y: slotOfNode.get(id)?.y ?? PADDING,
      width: columnWidths[layer] ?? NODE_WIDTH,
    });
  }

  const edges: LaidOutEdge[] = drawable.map((edge, index) => {
    const from = placed.get(edge.from)!;
    const to = placed.get(edge.to)!;
    const backwards = to.layer <= from.layer;
    const route = (passes.get(index) ?? []).map((slot, step) => {
      const layer = from.layer + 1 + step;

      return {
        left: columnX[layer] ?? 0,
        right: (columnX[layer] ?? 0) + (columnWidths[layer] ?? NODE_WIDTH),
        y: slot.y + slot.height / 2,
      };
    });

    return {
      from: edge.from,
      to: edge.to,
      kind: edge.kind,
      backwards,
      path: backwards ? loopPath(from, to, rowHeight, loops.get(index)) : forwardPath(from, to, route),
    };
  });

  return {
    nodes: [...placed.values()],
    edges,
    width: cursor - LAYER_GAP + loops.rightMargin + PADDING,
    height: rowHeight + loops.height,
  };
}

/** Where one loop runs: its lane under the row and its runs beside the columns. */
interface LoopPlan {
  /** Lane number, 0 nearest the row. */
  lane: number;
  /** How far right of the source column it runs down. */
  down: number;
  /** How far left of the target column it runs up. */
  up: number;
}

/**
 * Gives every loop its own lane and its own runs beside the columns.
 *
 * A loop spanning fewer columns gets a lane nearer the row. Beside a column,
 * the loop in the nearer lane also runs nearer the column, so loops nest
 * instead of crossing one another where they leave and arrive.
 */
function planLoops(
  edges: WorkflowGraph['edges'],
  layers: ReadonlyMap<string, number>,
  layerCount: number,
): {
  get: (edge: number) => LoopPlan;
  leftMargin: number;
  rightMargin: number;
  height: number;
} {
  const loops = edges
    .map((edge, index) => ({
      index,
      from: layers.get(edge.from) ?? 0,
      to: layers.get(edge.to) ?? 0,
    }))
    .filter((loop) => loop.to <= loop.from)
    .sort((a, b) => a.from - a.to - (b.from - b.to) || a.index - b.index);

  // How many loops run down after each column, and up before it.
  const leaving = Array.from({ length: layerCount }, () => 0);
  const arriving = Array.from({ length: layerCount }, () => 0);
  const plans = new Map<number, LoopPlan>();

  loops.forEach((loop, lane) => {
    plans.set(loop.index, {
      lane,
      down: leaving[loop.from]!,
      up: arriving[loop.to]!,
    });
    leaving[loop.from]! += 1;
    arriving[loop.to]! += 1;
  });

  // The busiest gap sets the step, so runs down from one column never meet
  // runs up to the next. A wide gap keeps the full step.
  let busiest = 0;

  for (let layer = 0; layer < layerCount - 1; layer += 1) {
    busiest = Math.max(busiest, leaving[layer]! + arriving[layer + 1]!);
  }

  const room = LAYER_GAP - 2 * CHANNEL_FIRST - 4;
  const step = busiest <= 2 ? CHANNEL_STEP : Math.min(CHANNEL_STEP, room / (busiest - 2));
  const offset = (rank: number): number => CHANNEL_FIRST + rank * step;
  const margin = (count: number): number => (count === 0 ? 0 : offset(count - 1) + 2);

  return {
    get: (edge) => {
      const plan = plans.get(edge) ?? { lane: 0, down: 0, up: 0 };

      return { lane: plan.lane, down: offset(plan.down), up: offset(plan.up) };
    },
    leftMargin: margin(arriving[0] ?? 0),
    rightMargin: margin(leaving[layerCount - 1] ?? 0),
    height: loops.length === 0 ? 0 : LANE_MARGIN * 2 + (loops.length - 1) * LANE_STEP,
  };
}

/** A label's width, with a broken measurement replaced by the estimate. */
function labelWidth(measure: MeasureLabel, label: string): number {
  const measured = measure(label);

  return Number.isFinite(measured) && measured >= 0 ? measured : estimateLabelWidth(label);
}

/**
 * Orders each column so lines cross less.
 *
 * One sweep left to right: a slot moves to the average position of what feeds
 * it in the column before. Ties keep declaration order, so a plain fan-out
 * reads top to bottom in the order the graph was written. The order only
 * changes how tidy the drawing is; no line crosses a box whatever it is.
 */
function orderColumns(
  columns: Slot[][],
  edges: WorkflowGraph['edges'],
  layers: ReadonlyMap<string, number>,
  slotOfNode: ReadonlyMap<string, Slot>,
  passes: ReadonlyMap<number, readonly Slot[]>,
): void {
  // What feeds each slot from the column right before it.
  const feeders = new Map<Slot, Slot[]>();
  const feed = (slot: Slot, feeder: Slot): void => {
    const list = feeders.get(slot);

    if (list === undefined) {
      feeders.set(slot, [feeder]);
    } else {
      list.push(feeder);
    }
  };

  edges.forEach((edge, index) => {
    const source = slotOfNode.get(edge.from);
    const target = slotOfNode.get(edge.to);

    if (source === undefined || target === undefined) {
      return;
    }

    if ((layers.get(edge.to) ?? 0) <= (layers.get(edge.from) ?? 0)) {
      return;
    }

    const chain = [source, ...(passes.get(index) ?? []), target];

    for (let step = 1; step < chain.length; step += 1) {
      feed(chain[step]!, chain[step - 1]!);
    }
  });

  for (let layer = 1; layer < columns.length; layer += 1) {
    const previous = new Map(columns[layer - 1]!.map((slot, position) => [slot, position]));
    const column = columns[layer]!;
    const weight = new Map<Slot, number>();

    for (const slot of column) {
      const positions = (feeders.get(slot) ?? [])
        .map((feeder) => previous.get(feeder))
        .filter((value): value is number => value !== undefined);

      // A slot nothing feeds keeps its place behind the ones something does.
      weight.set(
        slot,
        positions.length === 0
          ? Number.MAX_SAFE_INTEGER
          : positions.reduce((sum, value) => sum + value, 0) / positions.length,
      );
    }

    const declared = new Map(column.map((slot, position) => [slot, position]));

    column.sort(
      (a, b) =>
        (weight.get(a) ?? 0) - (weight.get(b) ?? 0) || (declared.get(a) ?? 0) - (declared.get(b) ?? 0),
    );
  }
}

/**
 * A left-to-right line from one box to a box in a later column.
 *
 * Between two columns it is a curve that stays inside the gap. Through a column
 * it does not stop in, it runs straight across its own empty slot.
 */
function forwardPath(
  from: LaidOutNode,
  to: LaidOutNode,
  route: readonly { left: number; right: number; y: number }[],
): string {
  let x = from.x + from.width;
  let y = from.y + NODE_HEIGHT / 2;
  let path = `M ${round(x)} ${round(y)}`;

  const curveTo = (endX: number, endY: number): void => {
    const bend = Math.max(18, (endX - x) / 2);

    path += ` C ${round(x + bend)} ${round(y)}, ${round(endX - bend)} ${round(endY)}, ${round(endX)} ${round(endY)}`;
    x = endX;
    y = endY;
  };

  for (const pass of route) {
    curveTo(pass.left, pass.y);
    path += ` L ${round(pass.right)} ${round(pass.y)}`;
    x = pass.right;
  }

  curveTo(to.x, to.y + NODE_HEIGHT / 2);

  return path;
}

/**
 * A loop back to the same column or an earlier one.
 *
 * It leaves the source on its right, drops in the gap beside it into a lane
 * under the whole row, runs left, climbs in the gap before the target and
 * enters it from the left — the side every arrow arrives on. It never crosses a
 * box. `Handoff` and `GroupChat` send every participant back to their host,
 * and lines through the boxes would make the busiest part of the graph
 * unreadable. A self loop takes the same way round its own box.
 */
function loopPath(from: LaidOutNode, to: LaidOutNode, rowHeight: number, plan: LoopPlan): string {
  const startX = from.x + from.width;
  const startY = from.y + NODE_HEIGHT / 2;
  const down = startX + plan.down;
  const up = to.x - plan.up;
  const lane = rowHeight + LANE_MARGIN + plan.lane * LANE_STEP;
  const endX = to.x;
  const endY = to.y + NODE_HEIGHT / 2;

  return [
    `M ${round(startX)} ${round(startY)}`,
    `L ${round(down - CORNER)} ${round(startY)}`,
    `Q ${round(down)} ${round(startY)}, ${round(down)} ${round(startY + CORNER)}`,
    `L ${round(down)} ${round(lane - CORNER)}`,
    `Q ${round(down)} ${round(lane)}, ${round(down - CORNER)} ${round(lane)}`,
    `L ${round(up + CORNER)} ${round(lane)}`,
    `Q ${round(up)} ${round(lane)}, ${round(up)} ${round(lane - CORNER)}`,
    `L ${round(up)} ${round(endY + CORNER)}`,
    `Q ${round(up)} ${round(endY)}, ${round(up + CORNER)} ${round(endY)}`,
    `L ${round(endX)} ${round(endY)}`,
  ].join(' ');
}

function round(value: number): number {
  return Math.round(value * 10) / 10;
}

/**
 * Live state of a node, folded from the run's event stream.
 *
 * `ExecutorInvoked` / `ExecutorCompleted` / `ExecutorFailed` carry the executor
 * id in their `text` field, and graph node ids are the same strings, so the two
 * join without any lookup table.
 */
export type NodeState = 'idle' | 'running' | 'done' | 'failed';

export function foldNodeStates(
  events: readonly { type: string; text?: string | null }[],
): Map<string, NodeState> {
  const states = new Map<string, NodeState>();

  for (const event of events) {
    const id = event.text;

    if (id == null || id.length === 0) {
      continue;
    }

    if (event.type === 'ExecutorInvoked') {
      // A failed node stays failed: a later invocation of the same executor in
      // a loop should not hide the failure that already happened.
      if (states.get(id) !== 'failed') {
        states.set(id, 'running');
      }
    } else if (event.type === 'ExecutorCompleted') {
      if (states.get(id) !== 'failed') {
        states.set(id, 'done');
      }
    } else if (event.type === 'ExecutorFailed') {
      states.set(id, 'failed');
    }
  }

  return states;
}
