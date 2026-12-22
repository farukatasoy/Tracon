-- ---------------------------------------------------------------------------
-- Keyword leg of hybrid search: one tsvector per chunk in a side table, with a
-- GIN index over it.
--
-- A SIDE TABLE ON PURPOSE. A generated column on document_embeddings would
-- rewrite that table, and a rewrite rebuilds every index on it, the HNSW vector
-- index included: with 20,000 chunks of 1,536 dimensions it ran past the default
-- 30-second command timeout. An expression index rewrites nothing, but a query
-- with common words then parses every matching chunk again (about 1.6 s on the
-- same data). This table costs one read of the chunks.
--
-- The trigger keeps it: a row written by any version of the store, or by hand,
-- gets its keyword row in the same statement. The foreign key removes it with
-- its chunk, so deleting a source, retention and erasure need nothing more.
--
-- 'simple' on purpose: one database holds documents in many languages, and this
-- leg looks for exact words (codes, numbers), not stems.
--
-- left(content, 65536): a tsvector value cannot exceed 1 MiB, and the trigger
-- would fail the INSERT of a chunk whose words need more. The worst case
-- measured over that many characters is under 0.7 MiB.
--
-- The trigger is created before the backfill: creating it blocks writers until
-- this migration commits, so the backfill cannot miss a row. Reads go on.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS {schema}.document_embedding_terms (
    chunk_id    uuid     NOT NULL PRIMARY KEY
                REFERENCES {schema}.document_embeddings (id) ON DELETE CASCADE,
    tenant_id   text     NOT NULL,
    content_tsv tsvector NOT NULL
);

CREATE OR REPLACE FUNCTION {schema}.document_embeddings_keyword_terms() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO {schema}.document_embedding_terms (chunk_id, tenant_id, content_tsv)
    VALUES (NEW.id, NEW.tenant_id, to_tsvector('pg_catalog.simple', left(NEW.content, 65536)))
    ON CONFLICT (chunk_id) DO UPDATE
        SET tenant_id = EXCLUDED.tenant_id, content_tsv = EXCLUDED.content_tsv;
    RETURN NULL;
END
$$;

DROP TRIGGER IF EXISTS document_embeddings_keyword_terms ON {schema}.document_embeddings;

CREATE TRIGGER document_embeddings_keyword_terms
    AFTER INSERT OR UPDATE OF content, tenant_id ON {schema}.document_embeddings
    FOR EACH ROW EXECUTE FUNCTION {schema}.document_embeddings_keyword_terms();

INSERT INTO {schema}.document_embedding_terms (chunk_id, tenant_id, content_tsv)
SELECT id, tenant_id, to_tsvector('pg_catalog.simple', left(content, 65536))
FROM {schema}.document_embeddings
ON CONFLICT (chunk_id) DO NOTHING;

CREATE INDEX IF NOT EXISTS document_embedding_terms_tsv_idx
    ON {schema}.document_embedding_terms USING gin (content_tsv);

CREATE INDEX IF NOT EXISTS document_embedding_terms_tenant_idx
    ON {schema}.document_embedding_terms (tenant_id);
