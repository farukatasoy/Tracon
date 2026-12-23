---
title: Knowledge and RAG
description: Ingest, chunk, embed, search, and bind tenant-scoped knowledge so agents can retrieve evidence through a controlled tool.
---

Tracon knowledge is retrieval, not hidden prompt injection. Operators ingest
documents into a named collection. An agent gets a code-defined
`search_knowledge` tool for one collection and asks for relevant chunks when needed.

## Mental model: administration and retrieval are separate

```mermaid
flowchart LR
    accTitle: Knowledge ingestion and retrieval
    accDescr: Documents become embeddings in a vector search store (PostgreSQL with pgvector, or a VectorData store), while an agent independently calls search_knowledge to retrieve relevant chunks.
    D["Document text or chunks"] --> E["Embedding generator"]
    E --> V["Vector search store<br/>PostgreSQL or a VectorData store"]
    Q["Diagnostic search HTTP API"] --> V
    A["Agent with vector search enabled"] --> T["search_knowledge tool"]
    T --> V
    V --> H["Ranked chunks<br/>by distance, or by a fused score in hybrid mode"]
```

The HTTP API owns ingestion, listing, deletion, and diagnostic search, and the
[console](#use-the-console) calls it. The agent does not manage the knowledge base. It
receives only the search tool.

## Register the two required dependencies

Knowledge becomes functional only when both dependencies exist:

1. A vector search store: `UsePostgreSql()` with `EnableKnowledge` on,
   [`UseVectorDataKnowledgeStore()`](#keep-the-knowledge-base-in-a-vectordata-store) over your
   `VectorData` store, or your own `IVectorSearchStore`.
2. An `IEmbeddingGenerator<string, Embedding<float>>`. The host chooses and
   registers it.

The sample below uses the OpenAI embedding adapter already used by the repository
sample host:

```csharp title="Program.cs"
using Tracon;
using Microsoft.Extensions.AI;
using OpenAI;

var openAiKey = builder.Configuration["Tracon:Providers:OpenAI:ApiKey"]
    ?? throw new InvalidOperationException("The OpenAI API key is missing.");

var tracon = builder.AddTracon()
    .UsePostgreSql(builder.Configuration.GetSection(
        TraconPostgreSqlOptions.SectionName))
    .UseOpenAI(builder.Configuration.GetSection(
        OpenAIProviderOptions.SectionName));

builder.Services.Configure<TraconKnowledgeOptions>(options =>
{
    options.Dimensions = 1_536;
    options.ChunkSize = 1_000;
    options.ChunkOverlap = 100;
    options.MaxResults = 5;
    options.SearchMode = KnowledgeSearchMode.Vector; // or Hybrid, see below
    options.EmbeddingProvider = "openai";
});

builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
    new OpenAIClient(openAiKey)
        .GetEmbeddingClient("text-embedding-3-small")
        .AsIEmbeddingGenerator());
```

`UsePostgreSql` comes from the `Tracon.PostgreSql` package, which the `Tracon` meta package does not include: `dotnet add package Tracon.PostgreSql --prerelease`.

A third setting is required: `TraconPostgreSqlOptions.EnableKnowledge` is `false`
by default (a managed PostgreSQL instance without permission to install extensions
should never see `pgvector` unless it asked for it). Turn it on wherever
`PostgreSql` is configured:

```json title="appsettings.json"
{
  "Tracon": {
    "PostgreSql": {
      "EnableKnowledge": true
    }
  }
}
```

With it off, the provider has no vector search store, and an agent definition that sets
`EnableVectorSearch` fails compilation with a clear error — see
[Persistence](/getting-started/persistence/#pick-one). The PostgreSQL store is not a container
service in either state: resolving `IVectorSearchStore` returns only a store you registered
yourself. A registration whose factory returns nothing for "off" works in Microsoft's container
but not in Autofac and the others, so Tracon reaches its own store internally.

Name the provider the generator calls in `EmbeddingProvider`, as a tenant egress
policy names it (`openai`, `azure-openai`, ...). Every embedding call — an upload, a
search, and the agent's `search_knowledge` query — checks the tenant's egress policy
against this name before the text leaves the process, and refuses a tenant that has
its own credential for this provider, because the generator holds the setup key.
Without it, the name the generator reports is used, and that name does not tell
providers apart: the OpenAI and the Azure OpenAI generators both report `openai`. When
no name is known, a tenant with an egress policy is refused (`403` on the endpoints; for
the agent's tool, the model reads the refusal as the result of the call); a tenant without
one is not affected, unless `Tracon:TenantProviders:RequireEgressPolicy` is on: then it is refused
too, because the call cannot be judged. Every setting can also come from the
`Tracon:Knowledge` section of configuration.

The embedding model in this example produces 1,536 dimensions. If you choose another
model, set `Dimensions` to its actual output size **before the knowledge migration
set first runs**.

PostgreSQL takes at most 2,000 dimensions: the HNSW index over the vectors takes no
more. While `EnableKnowledge` is on, a larger value is refused when the host starts, and by
`tracon migrate`. For a larger model, ask it for fewer dimensions if it can shorten its
output (`text-embedding-3-large` can), or keep the knowledge base
[in a `VectorData` store](#keep-the-knowledge-base-in-a-vectordata-store), which has the
limit of its own index.

:::caution[Dimensions are schema, not a live tuning knob]
PostgreSQL creates `document_embeddings.embedding` as `vector({dimension})`. Changing
`TraconKnowledgeOptions.Dimensions` after the knowledge set has applied does not
alter the existing column. Plan a new database migration and re-embed every document.
:::

Turning `EnableKnowledge` on applies one additional migration set: it runs
`CREATE EXTENSION IF NOT EXISTS vector`, creates the `document_embeddings` table with an
HNSW cosine-distance index, and creates `document_embedding_terms`, a keyword table with a
GIN index that a trigger fills, for [hybrid search](#hybrid-search). The database role that applies migrations must be
allowed to create the `vector` extension, or an operator must install it first —
while the option stays off, none of this runs and no permission is needed. The host applies
this set (`AutoApplyMigrations`, or `IMigrationApplier.ApplyAsync()`), and so does a
deployment step that names it:

```bash
tracon migrate --provider postgres --connection "$TRACON_CONNECTION" \
    --knowledge --dimensions 1536
```

`--dimensions` is required and must equal `Dimensions`; add `--schema` when you set
`SchemaName`. See the [CLI guide](/guides/cli/#storage-options-give-the-tool-what-your-application-has).
If you upgrade a database that already holds chunks, read
[the upgrade note](/guides/production-upgrades/#knowledge-base-keyword-index).

## Keep the knowledge base in a `VectorData` store

A host that keeps its vectors outside PostgreSQL can register any
`Microsoft.Extensions.VectorData.VectorStore` and let Tracon use it:

```bash
dotnet add package CommunityToolkit.VectorData.PgVector
```

```csharp title="Program.cs"
using CommunityToolkit.VectorData.PgVector;
using Microsoft.Extensions.VectorData;

builder.Services.AddSingleton<VectorStore>(new PostgresVectorStore(connectionString));

builder.AddTracon()
    .UseVectorDataKnowledgeStore();
```

The PgVector connector is one choice; register the connector of your database instead. The
embedding generator is registered as above, and `Dimensions` stays in
`TraconKnowledgeOptions`. Tracon embeds the text itself, so tenant checks, token metering
and pricing do not change; a generator configured on the connector is not used.

What `UseVectorDataKnowledgeStore()` does:

- **It replaces the store, not the API.** `search_knowledge` and `/api/knowledge/*` work
  as before. It also wins over the PostgreSQL knowledge store, so `EnableKnowledge` is not
  needed. Your own `IVectorSearchStore` registration wins over it.
- **One collection for every tenant.** The physical collection is `tracon_knowledge`
  (`TraconVectorDataKnowledgeOptions.CollectionName`). Each record carries `TenantId`,
  `Collection`, `SourceId`, `ChunkIndex`, `Head` (1 on the first chunk of a source), `Content`,
  `Metadata` (JSON), `CreatedAt` (Unix milliseconds) and `Embedding`, under a `Guid` key derived
  from the tenant, collection, source and chunk index. The first upload creates the collection,
  so the identity the connector uses needs the right to create it.
- **The connector's filter is not trusted on its own.** Every call filters by tenant and
  collection, and every record read back is checked again. A record outside them fails the
  call; nothing of it is returned, logged or deleted. No search runs without a filter.
- **No transaction.** An upload writes the new chunks first, then removes the ones the source
  no longer has and reads the source again to see they are gone, so a search never sees an empty
  source in between. An upload that fails or is cancelled can leave old and new chunks side by
  side: upload the document again. Uploads of one source wait for each other inside one process;
  two processes that upload one source at the same moment can fail or leave a mix of both. A store
  that applies a delete with a delay can stop a deletion or an upload with an error although the
  delete succeeded.
- **The distance function** is `CosineSimilarity` by default
  (`TraconVectorDataKnowledgeOptions.Distance`); the `distance` of a hit is the cosine
  distance either way. A collection keeps the function it was created with.
- **Hybrid search** works when the connector's collection implements
  `IKeywordHybridSearchable`. The words Tracon passes are the same as for PostgreSQL (only
  codes and numbers when the query has them), but how they match is the connector's rule:
  PgVector requires **every** word, with English stemming. A hybrid search takes no
  `MaxDistance`, because the combined score does not say which ranking found a chunk.

| Connector | Cosine similarity and distance | `Guid` key | Full-text index on `Content` | Hybrid search |
|---|---|---|---|---|
| `CommunityToolkit.VectorData.PgVector` 1.0.3 (PostgreSQL 12, 18) | Both | Yes | Yes (`english`) | Yes |
| `CommunityToolkit.VectorData.InMemory` 1.0.2 | Both | Yes | Ignored | No |
| Qdrant, SQL Server, Azure AI Search, Redis and others | Not measured | Not measured | Not measured | Not measured |

Moving from the PostgreSQL knowledge base does not move its chunks: a search then finds nothing,
and a `DELETE` answers `204` while the chunks stay in `document_embeddings`. Upload the
documents to the new store, and delete the old ones before you switch. Two more limits: the
retention of knowledge documents applies to the PostgreSQL tables, not to this collection (the
host logs a warning at startup when a retention rule for `document_embeddings` exists), and a
database that compares text without case sensitivity fails the searches of two collections whose
names differ only by case.

A connector outside the first two rows has not been run with this store. Run
`VectorSearchStoreContract` of `Tracon.Testing.Contracts.Xunit` against your connector before
you rely on it: its scenarios include the tenant boundary. The store is internal, so the test
takes it from a service provider; a connector with hybrid search also says that it applies no
maximum distance to a keyword search:

```csharp
using CommunityToolkit.VectorData.PgVector;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using Tracon;
using Tracon.Testing.Contracts.Knowledge;

public sealed class MyKnowledgeConnectorTests : VectorSearchStoreContract
{
    private ServiceProvider _services = null!;

    protected override bool SupportsMaxDistanceWithKeywordSearch => false;

    protected override ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions)
    {
        var services = new ServiceCollection();
        services.AddSingleton<VectorStore>(_ => new PostgresVectorStore(
            Environment.GetEnvironmentVariable("KNOWLEDGE_TEST_CONNECTION")!));
        services.Configure<TraconKnowledgeOptions>(options => options.Dimensions = dimensions);
        services.AddTracon()
            .UseVectorDataKnowledgeStore(options => options.CollectionName = "knowledge_contract");
        _services = services.BuildServiceProvider();

        return new(_services.GetRequiredService<IVectorSearchStore>());
    }

    protected override ValueTask OnDisposeAsync() => _services.DisposeAsync();
}
```

The contract writes three-dimensional vectors, so give the test a collection of its own.

## Give an agent access to one collection

```csharp
tracon.AddAgent(new AgentDefinition
{
    Name = "support",
    Instructions =
        "Use knowledge search before answering policy questions. Cite the source id.",
    Model = new ModelBinding
    {
        Provider = OpenAIProviderNames.ChatCompletions,
        Model = "your-current-model-name",
    },
    Memory = new MemorySettings
    {
        EnableVectorSearch = true,
        VectorCollection = "support-policies",
    },
});
```

The compiler adds `search_knowledge` automatically. Do not add it to `ToolNames`.
When `VectorCollection` is empty, the agent name is used. The tool returns at most
`TraconKnowledgeOptions.MaxResults` chunks.

The tool runs through the same chain as a tool you register in code, before the query is
embedded:

- Your `IToolAuthorizationHandler` is asked first, with the tool name `search_knowledge`
  and the effect `External`, because the text of the query leaves the process for the
  embedding provider. A handler that denies `External` calls also closes the knowledge
  base to the agent, and the model reads your reason as the result.
  The tool is not in the tool registry, so `GET /api/tools` does not list it: write its
  name in your policy as fixed text.
- Your `IToolArgumentsValidator`, the tool timeout (`Tracon:Tools:DefaultTimeout`) and the
  output limit apply. A run whose budget is spent does not start the search, so it does not
  pay for the embedding.
- The query's embedding tokens count in the run that made the call, as tokens another model
  spent: they are added to the run's `usage`, to its token budget and to the tenant's quota, and
  they are priced at the embedding model, not the agent's (`cost.includesOtherModels` is `true`).
  Name the model in `EmbeddingModel` (`Tracon:Knowledge:EmbeddingModel`) as your price table
  names it (`Tracon:Pricing:<provider>:<model>:Input`). Without it, the model the generator
  reports is used; when no name is known, the tokens are still counted but carry no price, and a
  startup warning names the missing setting. An embedding model no price covers is listed in the
  startup warning and in the `pricing` section of `GET /api/diagnostics`. The call line of
  `GET /api/runs/{id}/tools` carries no `usage`. A provider that reports no token count adds
  nothing.
- Uploads and the diagnostic search endpoint are HTTP requests, not runs: their embedding
  tokens reach no run, budget or quota.

This feature is separate from session history, file memory, and conversation memory
(what one user told an agent in earlier sessions). Knowledge is what you loaded;
conversation memory is what the user said. See
[Context and memory](/guides/context-and-memory/).

## Use the console

[`Tracon.UI`](/ui/#knowledge) has a **Knowledge** screen under *Configure*. It lists the
tenant's collections and sources, uploads a text or a text file (`.txt`, `.md`, `.csv`,
`.json`), deletes a source after a confirmation, and runs a diagnostic search. The agent
editor's **Context** panel turns knowledge search on and picks the collection.

The screen is for diagnosis and for small documents. An ingestion pipeline, a PDF or a
DOCX needs the HTTP API: the server extracts no text from a binary file.

Uploads and deletes need the operator role and the `KnowledgeAdmin` scope; listing and
search need the reader role and `KnowledgeRead`. An upload, and a delete that removes
something, writes an [audit entry](/concepts/governance/#the-audit-trail)
(`knowledge.upload`, `knowledge.delete`) that names the collection and the source, never
the text. A delete of an unknown source writes none. The write is best-effort: when it
fails, the upload or the delete still happens and the failure is logged and
[counted](/guides/observability/#what-a-failed-audit-write-looks-like).

## Ingest raw text

The server accepts either `text` or `chunks`, never both and never neither. Raw text
is split and embedded on the server:

```bash
curl -sS -X POST \
  http://localhost:5081/tracon/api/knowledge/support-policies/documents \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{
    "sourceId": "refund-policy-v3",
    "text": "Refunds are available within 30 days when the order is unused..."
  }'
```

The response contains `sourceId` and `chunkCount`. Uploading the same `sourceId`
again replaces all old chunks, in one transaction in the PostgreSQL store (a `VectorData`
store has [no transaction](#keep-the-knowledge-base-in-a-vectordata-store)).

### Choose how text is split

Two settings, both off by default, change how the server cuts raw `text`. They apply to
documents uploaded after the change; chunks you send yourself are never re-cut.

```json title="appsettings.json"
{
  "Tracon": {
    "Knowledge": {
      "ChunkUnit": "Tokens",
      "ChunkSize": 400,
      "ChunkOverlap": 40,
      "SplitOnMarkdownHeadings": true
    }
  }
}
```

- `ChunkUnit` selects the unit of `ChunkSize` and `ChunkOverlap`: `Characters` (the
  default) or `Tokens`. The defaults stay `1000` and `100`, so with `Tokens` alone a
  chunk holds up to 1,000 tokens, several times more text than before — set both numbers.
- Tokens are counted with the `o200k_base` encoding. The count is an estimate: your
  embedding model may count differently, so keep `ChunkSize` below the model's input
  limit with room to spare. A boundary never splits an emoji or another character that
  needs two UTF-16 units, and every chunk is an exact slice of the text you sent.
- `SplitOnMarkdownHeadings` cuts the text at Markdown headings (`#` to `######`) before
  it splits, so no chunk spans two sections. A `#` inside a fenced code block is not a
  heading, also when the block opens on a list item or in a block quote. The heading line
  stays in the first chunk of its section; later chunks of the section do not repeat it,
  and the overlap never reaches into another section.

For a pre-chunked pipeline, send `chunks`:

```json
{
  "sourceId": "refund-policy-v3",
  "chunks": [
    {
      "index": 0,
      "content": "Refunds are available within 30 days.",
      "metadata": { "section": "eligibility" }
    }
  ]
}
```

When a chunk has no `embedding`, the server embeds its `content`. When an embedding
is supplied, Tracon writes it as-is after checking its length against the store
dimension.

## Calibrate retrieval before blaming the prompt

The diagnostic search endpoint performs the same embedding and vector lookup used by
the agent tool:

```bash
curl -sS -X POST \
  http://localhost:5081/tracon/api/knowledge/support-policies/search \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"query":"Can an unused order be returned after two weeks?","top":3}'
```

Each hit contains `sourceId`, `chunkIndex`, `content`, `distance`, `score`, and
optional metadata. In vector mode `score` is `null` and results are ordered by ascending
cosine distance: smaller is closer. In hybrid mode results are ordered by descending
`score`, ties by ascending distance.

If the right chunk is absent here, the agent never received it. Fix ingestion,
chunking, the embedding model, or collection routing before changing the prompt.
Every diagnostic search and every tool query makes an embedding call, so it has the
latency and cost of that provider call.

## Hybrid search

Vector search ranks by meaning. It often misses the one chunk that holds an exact error
code, product number or regulation number, because an embedding does not keep the code
itself. Hybrid search adds a keyword ranking of the query text and fuses the two
rankings:

```json title="appsettings.json"
{
  "Tracon": {
    "Knowledge": {
      "SearchMode": "Hybrid"
    }
  }
}
```

The setting applies to the search endpoint and to every agent's `search_knowledge` tool.
It does not embed anything more: the query is embedded once, as before. To compare the
two rankings, one search request may choose its own mode:

```bash
curl -sS -X POST \
  http://localhost:5081/tracon/api/knowledge/support-policies/search \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"query":"How do I fix ERR-9042?","mode":"Hybrid"}'
```

The store must support keyword search. The PostgreSQL store does, a `VectorData` store does
when its connector offers hybrid search, and a custom `IVectorSearchStore` says so with
`SupportsKeywordSearch` (see [Write your own store](/guides/write-your-own-store/)). Otherwise, in hybrid mode, an
agent with `EnableVectorSearch` fails compilation and a search request answers `501`,
both naming `Tracon:Knowledge:SearchMode`. Tracon never falls back to vector search
without telling you.

How the PostgreSQL store ranks:

- **Two candidate lists, one query.** The vector list and the keyword list each take
  four times `top` candidates, then reciprocal rank fusion (constant 60) adds
  `1 / (60 + position)` for each list a chunk appears in. `score` is that sum: it orders
  one search and is not a similarity or a probability.
- **A chunk only the keyword list found can have a large `distance`.** `distance` is
  always the cosine distance; the order comes from `score`.
- **Words are joined with OR.** When the query has words that contain a digit (`ERR-9042`,
  `X200`, `6698`), only those are searched for: the keyword ranking has no rarity
  weighting, so the common words of a sentence would otherwise outrank the code. A query
  without such words searches every word, common words included (there are no stop words),
  so hybrid mode helps most when the query carries a code or a number. A word that
  PostgreSQL reads as several tokens (`ERR-9042` is `err` followed by `-9042`) must match
  them next to each other, so a query of only the digits does not find the code: `9042`
  does not match `ERR-9042`, whose number the parser reads as `-9042`.
- **No stemming and no stop words** (the `simple` configuration), because one database
  often holds documents in several languages. Case is folded by the database's locale:
  on a UTF-8 locale such as `en_US.UTF-8` it folds non-ASCII letters too — the dotted
  capital I (U+0130) matches `i`, while the dotless i (U+0131) stays a different letter —
  and on a `C` locale only ASCII letters are folded. On a Turkish ICU locale the plain `I`
  folds to the dotless i, so there `INV-42` does not match `inv-42`.
- The PostgreSQL text parser decides what a word is. For example it reads `a/b` as one
  word, so `ERR-1/ERR-2` is not found by `ERR-2`.
- Only the first 65,536 characters of a chunk are indexed for keywords, because
  PostgreSQL limits the size of the index value. The vector ranking still sees the chunk.
- **A query of common words is slower**, because every matching chunk is ranked: on 20,000
  chunks of about 1,000 characters in a test container, such a hybrid search took about
  170 ms, and one for a code about 5 ms.

## Manage sources

```bash
# The tenant's collections and how many sources each one holds.
curl -H "Authorization: Bearer $TRACON_TOKEN" \
  http://localhost:5081/tracon/api/knowledge

# Source ids only. An unknown collection returns an empty array.
curl -H "Authorization: Bearer $TRACON_TOKEN" \
  http://localhost:5081/tracon/api/knowledge/support-policies/documents

# Deletes all chunks of the source. Repeating it still returns 204.
curl -X DELETE -H "Authorization: Bearer $TRACON_TOKEN" \
  http://localhost:5081/tracon/api/knowledge/support-policies/documents/refund-policy-v3
```

Deletion is immediate. Restoring a source requires another upload and another round
of embedding calls. A source id that holds `/` goes into the path percent-encoded
(`guides%2Frefunds.md`), as the typed clients send it.

A collection is listed while it holds a source: the first upload creates it, and deleting
its last source removes it. A `VectorData` store has no grouping, so listing the
collections reads the first chunk of every source of the tenant: the time grows with the
number of sources.

## Defaults and limits

| Setting or rule | Default or behavior |
|---|---|
| `Dimensions` | 1536; at most 2000 with `EnableKnowledge` on PostgreSQL |
| `ChunkSize` | 1000, in `ChunkUnit` units |
| `ChunkOverlap` | 100, in `ChunkUnit` units |
| `ChunkUnit` | `Characters` (or `Tokens`, counted with `o200k_base`) |
| `SplitOnMarkdownHeadings` | `false` |
| `SearchMode` | `Vector` (or `Hybrid`) |
| `MaxResults` | 5 |
| `EmbeddingProvider` | Not set: the generator's reported name is used |
| `EmbeddingModel` | Not set: the generator's reported default model is used; at most 200 characters |
| Chunking bounds | `ChunkSize > 0` and `0 <= ChunkOverlap < ChunkSize` |
| Raw text chunking | By `ChunkUnit`, optionally cut at headings first; every chunk is embedded |
| Collection name | Letters, digits, underscores, and hyphens only |
| Source replacement | Same `sourceId` replaces all chunks in that collection |
| Distance | Cosine distance; smaller is closer |
| Score | Hybrid only; larger ranks higher |
| Tenant boundary | Every write and search is scoped to the current tenant |
| Vector stores | PostgreSQL, a `VectorData` store through `UseVectorDataKnowledgeStore()`, or your own |
| Unreadable `SearchMode` or `ChunkUnit` | The host does not start |

The HTTP search request can set `top`. A value below 1 is refused with `400`; this endpoint
does not apply the `1..200` clamp used by paged list endpoints. The agent tool always uses
`MaxResults`. The HTTP contract does not expose a distance threshold; use returned
distances to calibrate relevance in your own ingestion and evaluation process.

A SQL Server or SQLite host can use `UseVectorDataKnowledgeStore()` or its own
`IVectorSearchStore`. Without a store and an embedding generator, every knowledge endpoint returns `501`. An agent
with `EnableVectorSearch = true` fails compilation instead of receiving an empty tool.

## Production checklist

- Use the same embedding model and dimensions for document and query embeddings.
- Treat an embedding-model change as a data migration. Re-embed the full collection.
- Tune chunk unit, size and overlap against real documents and retrieval evals.
- If your documents carry codes or numbers that people search for, try hybrid mode and
  compare both rankings on real questions before you switch.
- Use stable, URL-safe source ids. Re-upload is replacement, not an appended version.
- Separate collections when access or retrieval domains differ. Tenant scoping is
  automatic, but collection design is yours.
- Keep raw source documents outside Tracon if you need document version history.
  The knowledge table stores chunks and embeddings, not an immutable source archive.

## Troubleshooting

**Knowledge endpoints return `501`.** Register a vector search store (`UsePostgreSql()` with
`EnableKnowledge = true`, `UseVectorDataKnowledgeStore()`, or your own) and an
`IEmbeddingGenerator<string, Embedding<float>>`. Any one missing is not enough.

**The first use fails and names `VectorStore`.** `UseVectorDataKnowledgeStore()` was called and
no `Microsoft.Extensions.VectorData.VectorStore` is registered.

**A search fails with a record "outside the tenant, collection or source the filter names".**
The connector did not apply the filter as written. The record was not returned or deleted.
Report it to the connector and do not use it for knowledge until it is fixed.

**PostgreSQL startup fails around `vector`.** `EnableKnowledge = true` is set but the
server has no pgvector. Install the extension first, or turn `EnableKnowledge` off
until it is available — the core migration set never touches `vector`.

**Upload or search returns `403`.** The tenant's egress policy does not name the
embedding provider, the tenant has its own credential for it, or the provider is not
named at all. Set `Tracon:Knowledge:EmbeddingProvider` and add that name to the
tenant's policy. The message names the tenant and the provider.

**Upload says the embedding length is wrong.** The generator output and the migrated
column dimension differ. Do not change only the option. Migrate the schema and
re-embed the collection.

**The agent compiles without `search_knowledge` in `ToolNames`.** This is expected.
`EnableVectorSearch` adds the code-defined tool during compilation.

**A search or an agent fails with `Tracon:Knowledge:SearchMode`.** Hybrid mode is
on and the store does not support keyword search. Use the PostgreSQL store or a connector with
hybrid search, implement `SupportsKeywordSearch` in yours, or set the mode to `Vector`.

**Hybrid search does not find a code.** Check that the code is in the chunk text exactly
as written, within its first 65,536 characters, and that the query writes it the same way.
The keyword index does not know that `ERR 9042` and `ERR-9042` are the same code, and a
query of only the digits (`9042`) does not find `ERR-9042`.

**Search returns irrelevant chunks.** Run the diagnostic endpoint. Check collection,
source content, chunk boundaries, embedding consistency, and distance distribution.
Prompt changes cannot recover a chunk that retrieval did not return.

**A collection name returns `400`.** Use only letters, digits, underscores, and
hyphens. Spaces, slashes, and other punctuation are rejected.

**Deleting and re-uploading is expensive.** Both replacement and restoration require
fresh embeddings. Avoid unstable source ids that cause unnecessary full replacement.

## In the reference

- [Knowledge HTTP API](/http-api/knowledge/)
- [`TraconKnowledgeOptions` API](/api/tracon.traconknowledgeoptions/)
- [`MemorySettings` API](/api/tracon.memorysettings/)
- [`IVectorSearchStore` API](/api/tracon.ivectorsearchstore/)
- [`UseVectorDataKnowledgeStore` API](/api/tracon.traconbuildervectordataknowledgeextensions/)
- [`TraconVectorDataKnowledgeOptions` API](/api/tracon.traconvectordataknowledgeoptions/)
- [`KnowledgeSearchMode` API](/api/tracon.knowledgesearchmode/)
- [`KnowledgeChunkUnit` API](/api/tracon.knowledgechunkunit/)
- [`UploadDocumentRequest` API](/api/tracon.uploaddocumentrequest/)
- [`SearchKnowledgeRequest` API](/api/tracon.searchknowledgerequest/)
- [`UsePostgreSql` API](/api/tracon.traconpostgresqlbuilderextensions/)

## Read next

- [Context and memory](/guides/context-and-memory/) — control the context sent to a model and the memory retained.
- [Persistence](/getting-started/persistence/) — choose a store for data that must survive process restarts.
