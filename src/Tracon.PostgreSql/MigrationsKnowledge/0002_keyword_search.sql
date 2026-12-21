-- ---------------------------------------------------------------------------
-- Keyword leg of hybrid search: a stored tsvector of each chunk's text and a
-- GIN index over it.
--
-- The column is generated, so the database fills it for the rows already there
-- and keeps it on every write; no statement of the store changes. Adding it
-- REWRITES the table and rebuilds its indexes, the HNSW index included, under an
-- exclusive lock: on a large knowledge base apply it in a maintenance window.
--
-- 'simple' on purpose: one database holds documents in many languages, and this
-- leg looks for exact words (codes, numbers), not stems.
--
-- left(content, 65536): a tsvector value cannot exceed 1 MiB, and the generated
-- column would fail the INSERT of a chunk whose words need more. The worst case
-- measured over that many characters is under 0.7 MiB.
-- ---------------------------------------------------------------------------

ALTER TABLE {schema}.document_embeddings
    ADD COLUMN IF NOT EXISTS content_tsv tsvector
    GENERATED ALWAYS AS (to_tsvector('pg_catalog.simple', left(content, 65536))) STORED;

CREATE INDEX IF NOT EXISTS document_embeddings_content_tsv_idx
    ON {schema}.document_embeddings USING gin (content_tsv);
