import userEvent from '@testing-library/user-event';
import { QueryClient } from '@tanstack/react-query';
import { afterEach, describe, expect, it } from 'vitest';
import { effectiveMeta } from '../components/tenant-switcher';
import { switchTenant } from '../lib/tenant';
import { fixture, installApiMock, testMeta, type FixtureRoute } from '../test/api-fixtures';
import { cleanup, renderScreen, screen, waitFor, within } from '../test/render';
import { KnowledgeScreen } from './knowledge';

const collections = [
  { name: 'faq', sourceCount: 1 },
  { name: 'policies', sourceCount: 2 },
];

const readerMeta = { ...testMeta, roles: { canRead: true, canOperate: false, canAdminister: false, canAdministerPlatform: false } };

function problem(status: number, title: string, detail: string): Response {
  return new Response(JSON.stringify({ title, detail, status }), {
    status,
    headers: { 'Content-Type': 'application/problem+json' },
  });
}

/** The collections, the sources of `policies`, and whatever the test adds in front of them. */
function routes(...overrides: FixtureRoute[]): FixtureRoute[] {
  return [
    ...overrides,
    fixture('GET', 'api/knowledge', collections),
    fixture('GET', 'api/knowledge/policies/documents', ['handbook', 'returns']),
    fixture('GET', 'api/knowledge/faq/documents', ['shipping']),
  ];
}

describe('KnowledgeScreen', () => {
  let restoreFetch: () => void;

  afterEach(() => {
    restoreFetch();
    window.history.replaceState(null, '', '/');
  });

  function openCollection(name: string): void {
    window.history.replaceState(null, '', `/knowledge?collection=${name}`);
  }

  it('explains how to turn the knowledge base on and offers no retry when the host has none', async () => {
    restoreFetch = installApiMock([
      {
        method: 'GET',
        pattern: 'api/knowledge',
        handler: () => problem(501, 'Knowledge base not supported', 'The knowledge base is not enabled on this server.'),
      },
    ]);

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    expect(await screen.findByText('The knowledge base is not enabled')).toBeTruthy();
    expect(screen.queryByTestId('error-retry')).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('lists the collections with their source counts and opens the sources of the chosen one', async () => {
    restoreFetch = installApiMock(routes());
    const user = userEvent.setup();

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    const policies = await screen.findByTestId('knowledge-collection-policies');
    expect(policies.textContent).toContain('2');
    await user.click(policies);

    expect(await screen.findByText('handbook')).toBeTruthy();
    expect(screen.getByText('returns')).toBeTruthy();
    expect(window.location.search).toBe('?collection=policies');
  });

  it('offers a reader no upload and no delete', async () => {
    openCollection('policies');
    restoreFetch = installApiMock(routes());

    renderScreen(<KnowledgeScreen meta={readerMeta} />);

    expect(await screen.findByText('handbook')).toBeTruthy();
    expect(screen.queryByRole('tab', { name: 'Upload' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Delete/ })).toBeNull();
    expect(screen.queryByTestId('knowledge-new-collection')).toBeNull();
    expect(screen.getByRole('tab', { name: 'Search' })).toBeTruthy();
  });

  // The server refuses every request but GET and HEAD on a read-only visit, and a search is a POST.
  it('explains that search is off on a read-only visit to another tenant and sends no search', async () => {
    let searches = 0;
    restoreFetch = installApiMock(
      routes(
        fixture('GET', 'api/tenants/current', {
          tenantId: 'acme',
          ownTenantId: 'host',
          canSwitchTenant: true,
          crossTenantAccess: 'ReadOnly',
        }),
        {
          method: 'POST',
          pattern: 'api/knowledge/:collection/search',
          handler: () => {
            searches++;

            return [];
          },
        },
      ),
    );
    await switchTenant(new QueryClient(), 'acme');
    openCollection('policies');
    const user = userEvent.setup();

    try {
      // The roles the app hands a screen on such a visit.
      renderScreen(<KnowledgeScreen meta={effectiveMeta(testMeta, true)} />);

      await user.click(await screen.findByRole('tab', { name: 'Search' }));

      expect(screen.getByText('Search is not available while you view another tenant read-only.')).toBeTruthy();
      expect(screen.queryByLabelText(/^Query/)).toBeNull();
      expect(screen.queryByRole('button', { name: 'Run search' })).toBeNull();
      expect(searches).toBe(0);
    } finally {
      cleanup();
      await switchTenant(new QueryClient(), null);
    }
  });

  it('uploads once while the first upload is still running', async () => {
    openCollection('policies');
    const sent: unknown[] = [];
    let answer: (value: unknown) => void = () => {};
    restoreFetch = installApiMock(
      routes({
        method: 'POST',
        pattern: 'api/knowledge/:collection/documents',
        handler: (params, _url, body) => {
          sent.push({ collection: params['collection'], body });

          return new Promise((done) => {
            answer = done;
          });
        },
      }),
    );
    const user = userEvent.setup();

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    await user.click(await screen.findByRole('tab', { name: 'Upload' }));
    await user.type(screen.getByLabelText(/^Source ID/), 'warranty');
    await user.type(screen.getByRole('textbox', { name: /^Text/ }), 'Two years.');
    const upload = screen.getByRole('button', { name: 'Upload document' });
    await user.dblClick(upload);
    await user.click(upload);

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toEqual({ collection: 'policies', body: { sourceId: 'warranty', text: 'Two years.' } });
    answer({ sourceId: 'warranty', chunkCount: 1 });
    expect(await screen.findByText(/1 chunk/)).toBeTruthy();
    expect(sent).toHaveLength(1);
    // The form is ready for the next document.
    await waitFor(() => expect((screen.getByLabelText(/^Source ID/) as HTMLInputElement).value).toBe(''));
    expect((screen.getByRole('textbox', { name: /^Text/ }) as HTMLTextAreaElement).value).toBe('');
  });

  it('warns before an upload replaces a source that is already there', async () => {
    openCollection('policies');
    restoreFetch = installApiMock(routes());
    const user = userEvent.setup();

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    await user.click(await screen.findByRole('tab', { name: 'Upload' }));
    expect(screen.queryByTestId('knowledge-replaces')).toBeNull();
    await user.type(screen.getByLabelText(/^Source ID/), 'handbook');

    expect((await screen.findByTestId('knowledge-replaces')).textContent).toContain('handbook');
  });

  it('fills the source ID and the text from a text file and refuses a file of another kind', async () => {
    openCollection('policies');
    restoreFetch = installApiMock(routes());
    // `applyAccept: false`: the file picker filter is a hint, the screen must refuse the file itself.
    const user = userEvent.setup({ applyAccept: false });

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    await user.click(await screen.findByRole('tab', { name: 'Upload' }));
    const picker = screen.getByTestId('knowledge-file');
    await user.upload(picker, new File(['# Returns\nFourteen days.'], 'returns-policy.md', { type: 'text/markdown' }));

    await waitFor(() => expect((screen.getByLabelText(/^Source ID/) as HTMLInputElement).value).toBe('returns-policy.md'));
    expect((screen.getByRole('textbox', { name: /^Text/ }) as HTMLTextAreaElement).value).toBe('# Returns\nFourteen days.');

    await user.upload(picker, new File(['%PDF-1.7'], 'contract.pdf', { type: 'application/pdf' }));

    expect((await screen.findByRole('alert')).textContent).toContain('contract.pdf');
    expect((screen.getByRole('textbox', { name: /^Text/ }) as HTMLTextAreaElement).value).toBe('# Returns\nFourteen days.');
  });

  it('refuses a new collection name the server would not accept', async () => {
    restoreFetch = installApiMock(routes());
    const user = userEvent.setup();

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    await user.click(await screen.findByTestId('knowledge-new-collection'));
    await user.type(screen.getByLabelText(/^Collection name/), 'my.kb');
    await user.type(screen.getByLabelText(/^Source ID/), 'a');
    await user.type(screen.getByRole('textbox', { name: /^Text/ }), 'b');

    expect(screen.getByText(/letters, digits, underscores and hyphens/i)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Upload document' })).toHaveProperty('disabled', true);
  });

  it('searches only when asked and shows distance, score, chunk and text', async () => {
    openCollection('policies');
    let searches = 0;
    restoreFetch = installApiMock(
      routes({
        method: 'POST',
        pattern: 'api/knowledge/:collection/search',
        handler: () => {
          searches++;

          return [
            { sourceId: 'handbook', chunkIndex: 3, content: 'Refunds take five days.', distance: 0.25, score: 0.0327 },
          ];
        },
      }),
    );
    const user = userEvent.setup();

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    await user.click(await screen.findByRole('tab', { name: 'Search' }));
    await user.type(screen.getByLabelText(/^Query/), 'refunds');
    expect(searches).toBe(0);
    await user.click(screen.getByRole('button', { name: 'Run search' }));

    const hit = await screen.findByTestId('knowledge-hit-0');
    expect(searches).toBe(1);
    expect(within(hit).getByText('handbook')).toBeTruthy();
    expect(hit.textContent).toContain('chunk 3');
    expect(hit.textContent).toContain('0.2500');
    expect(hit.textContent).toContain('0.0327');
    expect(hit.textContent).toContain('Refunds take five days.');
  });

  it('shows why the server refused to embed a query', async () => {
    openCollection('policies');
    restoreFetch = installApiMock(
      routes({
        method: 'POST',
        pattern: 'api/knowledge/:collection/search',
        handler: () =>
          problem(403, 'Embedding provider not available for this tenant', 'The egress policy does not name openai.'),
      }),
    );
    const user = userEvent.setup();

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    await user.click(await screen.findByRole('tab', { name: 'Search' }));
    await user.type(screen.getByLabelText(/^Query/), 'refunds');
    await user.click(screen.getByRole('button', { name: 'Run search' }));

    expect((await screen.findByRole('alert')).textContent).toContain('The egress policy does not name openai.');
  });

  it('deletes a source only after a confirmation', async () => {
    openCollection('policies');
    const deleted: string[] = [];
    restoreFetch = installApiMock(
      routes({
        method: 'DELETE',
        pattern: 'api/knowledge/:collection/documents/:sourceId',
        handler: (params) => {
          deleted.push(`${params['collection']}/${params['sourceId']}`);

          return new Response(null, { status: 204 });
        },
      }),
    );
    const user = userEvent.setup();

    renderScreen(<KnowledgeScreen meta={testMeta} />);

    await user.click(await screen.findByTestId('knowledge-delete-handbook'));
    await user.click(screen.getByTestId('confirm-cancel'));
    expect(deleted).toEqual([]);

    await user.click(screen.getByTestId('knowledge-delete-handbook'));
    await user.click(screen.getByTestId('confirm-accept'));

    await waitFor(() => expect(deleted).toEqual(['policies/handbook']));
  });
});
