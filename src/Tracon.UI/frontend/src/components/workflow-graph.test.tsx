import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderScreen, screen, within } from '../test/render';
import { WorkflowGraphView } from './workflow-graph';
import { NODE_TEXT_PADDING, NODE_WIDTH, estimateLabelWidth } from '../lib/workflow-graph';
import type { WorkflowGraph } from '../lib/server-types';

const longId = 'content-podcast-audio-from-an-earlier-script-run';

const contentGraph: WorkflowGraph = {
  name: 'content-generation',
  startExecutorId: 'content-plan',
  nodes: [
    { id: 'content-plan', label: 'content-plan', kind: 'Function' },
    { id: 'content-podcast-script', label: 'content-podcast-script', kind: 'Function' },
    { id: longId, label: longId, kind: 'Function' },
    { id: 'content-finalize', label: 'content-finalize', kind: 'Orchestration' },
  ],
  edges: [
    { from: 'content-plan', to: 'content-podcast-script', kind: 'Direct' },
    { from: 'content-plan', to: 'content-finalize', kind: 'Direct' },
    { from: 'content-podcast-script', to: longId, kind: 'Direct' },
    { from: longId, to: 'content-finalize', kind: 'Direct' },
  ],
  mermaid: '',
};

function nodeBox(id: string): { text: string; width: number } {
  const node = screen
    .getAllByTestId('workflow-node')
    .find((element) => element.getAttribute('data-node-id') === id);

  if (node === undefined) {
    throw new Error(`No node ${id} drawn.`);
  }

  return {
    text: node.querySelector('text')?.textContent ?? '',
    width: Number(node.querySelector('rect')?.getAttribute('width')),
  };
}

describe('WorkflowGraphView', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('writes every label whole, never cut short', () => {
    renderScreen(<WorkflowGraphView graph={contentGraph} />);

    for (const node of contentGraph.nodes) {
      expect(nodeBox(node.id).text).toBe(node.label);
    }

    expect(within(screen.getByTestId('workflow-graph')).queryByText(/…/)).toBeNull();
  });

  it('sizes a box to the width the browser measured for its label', () => {
    // jsdom lays out no text. Stand in for the browser: every label measures
    // far wider than the estimate, so only a box built from the measurement
    // can hold it.
    const measured = (label: string): number => estimateLabelWidth(label) * 2;

    Object.defineProperty(SVGElement.prototype, 'getComputedTextLength', {
      configurable: true,
      value(this: SVGElement) {
        return measured(this.textContent ?? '');
      },
    });

    try {
      renderScreen(<WorkflowGraphView graph={contentGraph} />);

      const box = nodeBox(longId);

      expect(box.width).toBeGreaterThanOrEqual(Math.ceil(measured(longId)) + 2 * NODE_TEXT_PADDING);
    } finally {
      delete (SVGElement.prototype as { getComputedTextLength?: unknown }).getComputedTextLength;
    }
  });

  it('falls back to the estimate where text cannot be measured', () => {
    renderScreen(<WorkflowGraphView graph={contentGraph} />);

    expect(nodeBox(longId).width).toBeGreaterThanOrEqual(
      Math.ceil(estimateLabelWidth(longId)) + 2 * NODE_TEXT_PADDING,
    );
    expect(nodeBox('content-plan').width).toBe(NODE_WIDTH);
  });

  it('draws one arrow per edge and the hidden labels draw none', () => {
    renderScreen(<WorkflowGraphView graph={contentGraph} />);

    const graph = screen.getByTestId('workflow-graph');

    expect(graph.querySelectorAll('path[marker-end]')).toHaveLength(contentGraph.edges.length);
    // A plain join of two branches of different length is not a loop.
    expect(graph.querySelectorAll('path[stroke-dasharray]')).toHaveLength(0);
  });
});
