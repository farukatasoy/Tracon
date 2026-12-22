import { useLayoutEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from 'react';
import {
  NODE_HEIGHT,
  estimateLabelWidth,
  layoutGraph,
  type LaidOutNode,
  type NodeState,
} from '../lib/workflow-graph';
import { useT } from '../lib/i18n';
import { Badge, cx } from './ui';
import type { WorkflowNodeKind } from '@tracon/client';
import type { WorkflowGraph } from '../lib/server-types';

/**
 * The compiled workflow graph, drawn as inline SVG.
 *
 * Hand drawn on purpose. mermaid.js renders the very text the server already
 * hands us, but costs around 100 KB gzipped against a 300 KB budget enforced at
 * build time — a third of the budget for one screen. The layout
 * lives in `lib/workflow-graph.ts` as pure functions so it can be unit tested
 * without a browser; this file only paints.
 *
 * Node ids are the executor ids the run events carry, so live colouring is a
 * map lookup rather than a heuristic.
 */
export function WorkflowGraphView({
  graph,
  states,
  className,
}: {
  graph: WorkflowGraph;
  /** Live node states folded from the run's events. Empty when nothing is running. */
  states?: Map<string, NodeState>;
  className?: string;
}): ReactNode {
  const t = useT();
  const labels = useMemo(() => [...new Set(graph.nodes.map((node) => node.label))], [graph]);
  const { probe, widths } = useLabelWidths(labels);
  const layout = useMemo(
    () => layoutGraph(graph, (label) => widths.get(label) ?? estimateLabelWidth(label)),
    [graph, widths],
  );

  if (layout.nodes.length === 0) {
    return null;
  }

  return (
    // The graph can be wider than the panel; it scrolls inside its own box so
    // the page itself never scrolls sideways.
    <div className={cx('overflow-x-auto', className)}>
      <svg
        role="img"
        aria-label={t('graph.label', { name: graph.name })}
        data-testid="workflow-graph"
        viewBox={`0 0 ${layout.width} ${layout.height}`}
        width={layout.width}
        height={layout.height}
        className="max-w-none"
      >
        <defs>
          <marker
            id="ap-arrow"
            viewBox="0 0 8 8"
            refX="7"
            refY="4"
            markerWidth="6"
            markerHeight="6"
            orient="auto-start-reverse"
          >
            <path d="M 0 1 L 7 4 L 0 7 z" fill="var(--tracon-line-strong)" />
          </marker>
        </defs>

        {/* The labels, invisible, so the browser measures them in the very font
            the boxes use. Each box is then sized to its whole label. */}
        <g ref={probe} visibility="hidden" aria-hidden="true">
          {labels.map((label) => (
            <text key={label} className="text-xs">
              {label}
            </text>
          ))}
        </g>

        <g>
          {layout.edges.map((edge, index) => (
            <path
              // A graph may carry the same pair twice; each is still drawn.
              key={`${index}:${edge.from}->${edge.to}`}
              d={edge.path}
              fill="none"
              stroke="var(--tracon-line-strong)"
              strokeWidth={1.4}
              strokeDasharray={edge.backwards ? '4 3' : undefined}
              markerEnd="url(#ap-arrow)"
            />
          ))}
        </g>

        {layout.nodes.map((node) => (
          <NodeBox key={node.id} node={node} state={states?.get(node.id) ?? 'idle'} />
        ))}
      </svg>
    </div>
  );
}

/** Fill and text colour per node role. Shape and label carry the meaning too. */
const KIND_STYLE: Record<WorkflowNodeKind, { fill: string; stroke: string; radius: number }> = {
  Agent: { fill: tint('--tracon-series-1'), stroke: 'var(--tracon-series-1)', radius: 8 },
  Function: { fill: tint('--tracon-series-4'), stroke: 'var(--tracon-series-4)', radius: 2 },
  Orchestration: { fill: 'var(--tracon-raised)', stroke: 'var(--tracon-line-strong)', radius: 8 },
  RequestPort: { fill: tint('--tracon-series-5'), stroke: 'var(--tracon-series-5)', radius: 20 },
  Output: { fill: tint('--tracon-series-6'), stroke: 'var(--tracon-series-6)', radius: 20 },
  Unknown: { fill: 'var(--tracon-raised)', stroke: 'var(--tracon-line-strong)', radius: 8 },
};

/**
 * A faint wash of a theme colour.
 *
 * Mixed at run time rather than added as new `*-soft` tokens: the palette
 * already defines both themes, and a hard-coded hex would break one of them.
 */
function tint(token: string): string {
  return `color-mix(in srgb, var(${token}) 14%, transparent)`;
}

/** Outline colour per live state. Idle keeps the node's own role colour. */
const STATE_STROKE: Record<NodeState, string | null> = {
  idle: null,
  running: 'var(--tracon-accent)',
  done: 'var(--tracon-success)',
  failed: 'var(--tracon-danger)',
};

function NodeBox({ node, state }: { node: LaidOutNode; state: NodeState }): ReactNode {
  const t = useT();
  // A server newer than this build can name a kind this union does not know
  // yet (measured) — falling back to `Unknown`'s style instead of
  // crashing on `undefined` is what "an unknown kind is ignored" actually
  // requires on the console side.
  const style = KIND_STYLE[node.kind] ?? KIND_STYLE.Unknown;
  const stroke = STATE_STROKE[state] ?? style.stroke;

  return (
    <g data-testid="workflow-node" data-node-id={node.id} data-state={state}>
      <title>
        {node.agentName === null ? node.id : t('graph.nodeTitle', { id: node.id, agent: node.agentName })}
      </title>

      <rect
        x={node.x}
        y={node.y}
        width={node.width}
        height={NODE_HEIGHT}
        rx={style.radius}
        fill={style.fill}
        stroke={stroke}
        strokeWidth={state === 'idle' ? 1.2 : 2}
      />

      {state === 'running' && (
        // A quiet pulse is the only motion on the screen; it answers "which
        // step is the run sitting on right now" without reading the event list.
        <rect
          x={node.x}
          y={node.y}
          width={node.width}
          height={NODE_HEIGHT}
          rx={style.radius}
          fill="none"
          stroke={stroke}
          strokeWidth={2}
          className="animate-pulse"
        />
      )}

      <text
        x={node.x + node.width / 2}
        y={node.y + NODE_HEIGHT / 2 + 4}
        textAnchor="middle"
        fill="var(--tracon-fg)"
        className="text-xs"
      >
        {node.label}
      </text>
    </g>
  );
}

/**
 * The rendered width of each label, read from hidden copies of the labels.
 *
 * Measured in a layout effect, so the boxes are resized before the browser
 * paints and no frame shows a cut label. A label the browser cannot measure
 * (a test runner, an SVG engine without `getComputedTextLength`) is absent from
 * the map, and the layout falls back to its generous estimate.
 */
function useLabelWidths(labels: readonly string[]): {
  probe: RefObject<SVGGElement | null>;
  widths: ReadonlyMap<string, number>;
} {
  const probe = useRef<SVGGElement | null>(null);
  const [widths, setWidths] = useState<ReadonlyMap<string, number>>(() => new Map());
  const key = labels.join('\u0000');

  useLayoutEffect(() => {
    const next = new Map<string, number>();

    for (const text of probe.current?.querySelectorAll('text') ?? []) {
      const label = text.textContent ?? '';
      const width =
        typeof text.getComputedTextLength === 'function' ? text.getComputedTextLength() : Number.NaN;

      if (Number.isFinite(width) && width > 0) {
        next.set(label, width);
      }
    }

    setWidths((current) => (sameWidths(current, next) ? current : next));
  }, [key]);

  return { probe, widths };
}

function sameWidths(a: ReadonlyMap<string, number>, b: ReadonlyMap<string, number>): boolean {
  return a.size === b.size && [...a].every(([label, width]) => b.get(label) === width);
}

/** Explains the node shapes. Colour alone never carries meaning. */
export function WorkflowGraphLegend(): ReactNode {
  const t = useT();

  return (
    <div className="flex flex-wrap items-center gap-1.5 text-xs text-subtle">
      <Badge tone="accent">{t('graph.legend.agent')}</Badge>
      <Badge tone="info">{t('graph.legend.function')}</Badge>
      <Badge>{t('graph.legend.orchestration')}</Badge>
      <Badge tone="warn">{t('graph.legend.requestPort')}</Badge>
      <Badge tone="success">{t('graph.legend.output')}</Badge>
      <span>· {t('graph.legend.dashed')}</span>
    </div>
  );
}
