import { useRef, useState, type ChangeEvent, type FormEvent, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { client, unwrap } from '../lib/api';
import { isKnowledgeNotEnabled, useKnowledgeCollections } from '../lib/knowledge';
import { plural, useT } from '../lib/i18n';
import { Link, useNavigate, useSearchParams } from '../lib/router';
import type { SearchKnowledgeHit, UploadDocumentResponse } from '../lib/server-types';
import {
  Button,
  Empty,
  ErrorNote,
  Field,
  Loading,
  Mono,
  PageHeader,
  Panel,
  Surface,
  Table,
  Tabs,
  Td,
  TextArea,
  TextInput,
  Th,
  cx,
} from '../components/ui';
import { ConfirmDialog } from '../components/confirm-dialog';
import { useReadOnlyTarget } from '../components/tenant-switcher';
import { PlusIcon, TrashIcon } from '../components/icons';
import type { TraconMetaResponse as Meta } from '@tracon/client';

/** The names the server takes for a collection. */
const COLLECTION_NAME = /^[A-Za-z0-9_-]+$/;

/** The files the console reads as text. The server extracts no text from a binary document. */
const TEXT_FILE_EXTENSIONS = ['.txt', '.md', '.csv', '.json'];

/**
 * The knowledge base: which collections and sources it holds, uploading and deleting a source, and asking which chunks
 * a query returns.
 *
 * The collection being looked at is in the address (`?collection=`), so a reload and a shared link keep it.
 */
export function KnowledgeScreen({ meta }: { meta: Meta }): ReactNode {
  const t = useT();
  const navigate = useNavigate();
  const selected = useSearchParams().get('collection') ?? '';
  const readOnlyTarget = useReadOnlyTarget();
  const collections = useKnowledgeCollections();
  const [creating, setCreating] = useState(false);
  const canWrite = meta.roles.canOperate;

  const header = <PageHeader title={t('nav.knowledge')} description={t('knowledge.description')} />;

  if (collections.isError && isKnowledgeNotEnabled(collections.error)) {
    return (
      <>
        {header}
        <Panel>
          <Empty title={t('knowledge.disabled.title')}>
            {t('knowledge.disabled.body')} <Mono>UsePostgreSql()</Mono> (<Mono>EnableKnowledge</Mono>) /{' '}
            <Mono>UseVectorDataKnowledgeStore()</Mono> + <Mono>IEmbeddingGenerator</Mono>.
          </Empty>
        </Panel>
      </>
    );
  }

  const list = collections.data ?? [];
  const newCollection = canWrite && selected === '' && (creating || (collections.isSuccess && list.length === 0));

  return (
    <>
      {header}

      <div className="grid gap-3 md:grid-cols-[16rem_minmax(0,1fr)] md:items-start">
        <Panel
          title={t('knowledge.collections')}
          actions={
            canWrite && (
              <Button
                testId="knowledge-new-collection"
                onClick={() => {
                  setCreating(true);
                  navigate('knowledge', { scroll: false });
                }}
              >
                <PlusIcon className="size-3.5" />
                {t('knowledge.newCollection')}
              </Button>
            )
          }
        >
          {collections.isPending && <Loading rows={4} />}
          {collections.isError && (
            <div className="p-3">
              <ErrorNote error={collections.error} onRetry={() => void collections.refetch()} />
            </div>
          )}
          {collections.isSuccess && list.length === 0 && (
            <p className="px-4 py-3 text-sm text-muted">{t('knowledge.noCollections')}</p>
          )}
          {list.length > 0 && (
            <ul className="flex flex-col gap-0.5 p-2">
              {list.map((collection) => (
                <li key={collection.name} className="min-w-0">
                  <Link
                    to={`knowledge?collection=${encodeURIComponent(collection.name)}`}
                    testId={`knowledge-collection-${collection.name}`}
                    className={cx(
                      'flex min-w-0 items-center justify-between gap-2 rounded-field px-2 py-1 text-base',
                      collection.name === selected ? 'bg-accent-soft text-accent' : 'hover:bg-raised',
                    )}
                  >
                    <span className="min-w-0 truncate font-mono text-id">{collection.name}</span>
                    <span className="shrink-0 text-xs text-subtle">
                      {plural('knowledge.sourceCount', collection.sourceCount)}
                    </span>
                  </Link>
                </li>
              ))}
            </ul>
          )}
        </Panel>

        {selected !== '' ? (
          <CollectionPanel key={selected} collection={selected} canWrite={canWrite} canSearch={!readOnlyTarget} />
        ) : newCollection ? (
          <Panel title={t('knowledge.newCollection')}>
            <UploadForm
              collection=""
              existing={list.map((collection) => collection.name)}
              onUploaded={(name) => {
                setCreating(false);
                navigate(`knowledge?collection=${encodeURIComponent(name)}`, { scroll: false });
              }}
            />
          </Panel>
        ) : (
          <Panel>
            <Empty title={t('knowledge.pick.title')}>{t('knowledge.pick.body')}</Empty>
          </Panel>
        )}
      </div>
    </>
  );
}

type CollectionTab = 'sources' | 'upload' | 'search';

function CollectionPanel({
  collection,
  canWrite,
  canSearch,
}: {
  collection: string;
  canWrite: boolean;
  canSearch: boolean;
}): ReactNode {
  const t = useT();
  const [tab, setTab] = useState<CollectionTab>('sources');

  return (
    <Panel title={<Mono>{collection}</Mono>}>
      <Tabs<CollectionTab>
        label={t('knowledge.tabs')}
        value={tab}
        onChange={setTab}
        panels={[
          {
            id: 'sources',
            label: t('knowledge.tab.sources'),
            render: () => <Sources collection={collection} canWrite={canWrite} />,
          },
          ...(canWrite
            ? [
                {
                  id: 'upload' as const,
                  label: t('knowledge.tab.upload'),
                  render: () => <UploadForm collection={collection} existing={[collection]} />,
                },
              ]
            : []),
          {
            id: 'search',
            label: t('knowledge.tab.search'),
            render: () =>
              canSearch ? (
                <SearchForm collection={collection} />
              ) : (
                <p className="p-4 text-sm text-muted">{t('knowledge.search.readOnlyTenant')}</p>
              ),
          },
        ]}
      />
    </Panel>
  );
}

/** The sources of one collection; an unknown collection has none. */
function useSources(collection: string, enabled = true) {
  return useQuery({
    queryKey: ['knowledge', collection],
    queryFn: () =>
      unwrap(
        client.GET('/api/knowledge/{collection}/documents', { params: { path: { collection } } }),
      ) as Promise<string[]>,
    enabled,
  });
}

function Sources({ collection, canWrite }: { collection: string; canWrite: boolean }): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const sources = useSources(collection);
  const [deleting, setDeleting] = useState<string | null>(null);

  const remove = useMutation({
    mutationFn: (sourceId: string) =>
      unwrap(
        client.DELETE('/api/knowledge/{collection}/documents/{sourceId}', {
          params: { path: { collection, sourceId } },
        }),
      ),
    onSuccess: async () => {
      setDeleting(null);
      await queryClient.invalidateQueries({ queryKey: ['knowledge'] });
    },
  });

  if (sources.isPending) {
    return <Loading rows={4} />;
  }

  if (sources.isError) {
    return (
      <div className="p-4">
        <ErrorNote error={sources.error} onRetry={() => void sources.refetch()} />
      </div>
    );
  }

  if (sources.data.length === 0) {
    return <Empty title={t('knowledge.sources.empty.title')}>{t('knowledge.sources.empty.body')}</Empty>;
  }

  return (
    <>
      <Table label={t('knowledge.tab.sources')}>
        <thead>
          <tr>
            <Th>{t('knowledge.sourceId')}</Th>
            {canWrite && <Th />}
          </tr>
        </thead>
        <tbody>
          {sources.data.map((source) => (
            <tr key={source} className="focus-within:bg-raised hover:bg-raised">
              <Td>
                <Mono className="wrap-anywhere">{source}</Mono>
              </Td>
              {canWrite && (
                <Td className="text-right">
                  <Button
                    tone="ghost"
                    testId={`knowledge-delete-${source}`}
                    ariaLabel={t('knowledge.delete.label', { source })}
                    onClick={() => {
                      remove.reset();
                      setDeleting(source);
                    }}
                  >
                    <TrashIcon className="size-3.5" />
                  </Button>
                </Td>
              )}
            </tr>
          ))}
        </tbody>
      </Table>

      <ConfirmDialog
        open={deleting !== null}
        onClose={() => setDeleting(null)}
        onConfirm={() => {
          if (deleting !== null) {
            remove.mutate(deleting);
          }
        }}
        title={t('knowledge.delete.title', { source: deleting ?? '' })}
        consequence={t('knowledge.delete.consequence')}
        confirmLabel={t('knowledge.delete.confirm')}
        busy={remove.isPending}
        error={remove.error}
        testId="knowledge-delete-dialog"
      />
    </>
  );
}

/**
 * Uploads one text as one source. `collection` is empty for a new collection, which the first upload creates.
 *
 * `existing` names the collections whose sources are read, so a source identifier that would replace one is named
 * before the upload runs.
 */
function UploadForm({
  collection,
  existing,
  onUploaded,
}: {
  collection: string;
  existing: readonly string[];
  onUploaded?: (collection: string) => void;
}): ReactNode {
  const t = useT();
  const queryClient = useQueryClient();
  const [newName, setNewName] = useState('');
  const [sourceId, setSourceId] = useState('');
  const [text, setText] = useState('');
  const [fileError, setFileError] = useState<string | null>(null);
  // The source identifier the last chosen file filled in; a later file may replace it, a typed one stays.
  const filled = useRef('');
  // `isPending` turns true only on the next render, and a second upload is a second round of embedding calls.
  const inFlight = useRef(false);

  const target = collection === '' ? newName.trim() : collection;
  const validName = COLLECTION_NAME.test(target);
  const sources = useSources(target, existing.includes(target));
  const replaces = sources.data?.includes(sourceId.trim()) === true;

  const upload = useMutation({
    mutationFn: (input: { collection: string; sourceId: string; text: string }) =>
      unwrap(
        client.POST('/api/knowledge/{collection}/documents', {
          params: { path: { collection: input.collection } },
          body: { sourceId: input.sourceId, text: input.text },
        }),
      ) as Promise<UploadDocumentResponse>,
    onSuccess: async (_, input) => {
      // The next document starts from an empty form; what was sent would otherwise be flagged as a replacement.
      setSourceId('');
      setText('');
      filled.current = '';
      await queryClient.invalidateQueries({ queryKey: ['knowledge'] });
      onUploaded?.(input.collection);
    },
    onSettled: () => {
      inFlight.current = false;
    },
  });

  const ready = validName && sourceId.trim().length > 0 && text.trim().length > 0;

  async function read(event: ChangeEvent<HTMLInputElement>): Promise<void> {
    const file = event.target.files?.[0];
    // The same file picked again must fire the change event again.
    event.target.value = '';

    if (file === undefined) {
      return;
    }

    const content = TEXT_FILE_EXTENSIONS.some((extension) => file.name.toLowerCase().endsWith(extension))
      ? await file.text()
      : null;

    if (content === null || content.includes('\u0000')) {
      setFileError(t('knowledge.upload.notText', { file: file.name }));

      return;
    }

    setFileError(null);
    setText(content);

    if (sourceId === '' || sourceId === filled.current) {
      setSourceId(file.name);
      filled.current = file.name;
    }
  }

  function submit(event: FormEvent): void {
    event.preventDefault();

    if (!ready || inFlight.current) {
      return;
    }

    inFlight.current = true;
    upload.mutate({ collection: target, sourceId: sourceId.trim(), text });
  }

  return (
    <form className="flex flex-col gap-3 p-4" onSubmit={submit}>
      {collection === '' && (
        <Field
          label={t('knowledge.upload.collection')}
          required
          hint={t('knowledge.upload.collectionHint')}
          error={newName.length > 0 && !validName ? t('knowledge.upload.collectionInvalid') : undefined}
        >
          {(ids) => (
            <TextInput
              {...ids}
              data-testid="knowledge-upload-collection"
              value={newName}
              onChange={(event) => setNewName(event.target.value)}
            />
          )}
        </Field>
      )}

      <Field label={t('knowledge.upload.file')} hint={t('knowledge.upload.fileHint')}>
        <input
          type="file"
          data-testid="knowledge-file"
          accept={TEXT_FILE_EXTENSIONS.join(',')}
          className="block w-full text-sm text-muted"
          onChange={(event) => void read(event)}
        />
      </Field>
      {fileError !== null && <ErrorNote error={fileError} />}

      <Field label={t('knowledge.sourceId')} required hint={t('knowledge.upload.sourceHint')}>
        <TextInput
          data-testid="knowledge-upload-source"
          value={sourceId}
          onChange={(event) => setSourceId(event.target.value)}
        />
      </Field>
      {replaces && (
        <p role="status" data-testid="knowledge-replaces" className="text-sm text-warn wrap-anywhere">
          {t('knowledge.upload.replaces', { source: sourceId.trim() })}
        </p>
      )}

      <Field label={t('knowledge.upload.text')} required hint={plural('knowledge.upload.characters', text.length)}>
        <TextArea data-testid="knowledge-upload-text" rows={10} value={text} onChange={(event) => setText(event.target.value)} />
      </Field>

      <p className="text-xs text-subtle">{t('knowledge.upload.cost')}</p>

      <div>
        <Button type="submit" tone="primary" busy={upload.isPending} disabled={!ready}>
          {t('knowledge.upload.submit')}
        </Button>
      </div>

      {upload.isError && <ErrorNote error={upload.error} />}
      {upload.isSuccess && (
        <p role="status" className="text-sm text-success wrap-anywhere">
          {plural('knowledge.upload.done', upload.data.chunkCount, { source: upload.data.sourceId })}
        </p>
      )}
    </form>
  );
}

/** One query against one collection. It runs on submit only: every run is an embedding call. */
function SearchForm({ collection }: { collection: string }): ReactNode {
  const t = useT();
  const [query, setQuery] = useState('');

  const search = useMutation({
    mutationFn: (text: string) =>
      unwrap(
        client.POST('/api/knowledge/{collection}/search', {
          params: { path: { collection } },
          body: { query: text },
        }),
      ) as Promise<SearchKnowledgeHit[]>,
  });

  return (
    <div className="flex flex-col gap-3 p-4">
      <form
        className="flex flex-wrap items-end gap-2"
        onSubmit={(event) => {
          event.preventDefault();

          if (query.trim().length > 0 && !search.isPending) {
            search.mutate(query);
          }
        }}
      >
        <div className="min-w-48 flex-1">
          <Field label={t('knowledge.search.query')}>
            <TextInput data-testid="knowledge-query" value={query} onChange={(event) => setQuery(event.target.value)} />
          </Field>
        </div>
        <Button type="submit" tone="primary" busy={search.isPending} disabled={query.trim().length === 0}>
          {t('knowledge.search.run')}
        </Button>
      </form>
      <p className="text-xs text-subtle">{t('knowledge.search.cost')}</p>

      {search.isError && <ErrorNote error={search.error} />}
      {search.isSuccess && search.data.length === 0 && (
        <p className="text-sm text-muted">{t('knowledge.search.noHits')}</p>
      )}
      {search.isSuccess && search.data.length > 0 && (
        <ol className="flex flex-col gap-2">
          {search.data.map((hit, index) => (
            <li key={`${hit.sourceId}:${hit.chunkIndex}`} className="min-w-0">
              <Surface testId={`knowledge-hit-${index}`} className="px-3 py-2">
                <div className="flex flex-wrap items-baseline gap-x-3 gap-y-1 text-xs text-muted">
                  <Mono className="font-medium text-fg wrap-anywhere">{hit.sourceId}</Mono>
                  <span>{t('knowledge.search.chunk', { index: hit.chunkIndex })}</span>
                  <span>{t('knowledge.search.distance', { value: hit.distance.toFixed(4) })}</span>
                  {hit.score !== null && hit.score !== undefined && (
                    <span>{t('knowledge.search.score', { value: Number(hit.score).toFixed(4) })}</span>
                  )}
                </div>
                <p className="mt-1 text-sm whitespace-pre-wrap wrap-anywhere">{hit.content}</p>
              </Surface>
            </li>
          ))}
        </ol>
      )}
    </div>
  );
}
