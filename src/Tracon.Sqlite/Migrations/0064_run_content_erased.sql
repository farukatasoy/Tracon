-- A workflow run records when the copies of its workflow session's content were erased.
--
-- For the rationale and the column meaning see PostgreSQL 0076_run_content_erased.sql.
-- NULL on every existing row, no backfill. SQLite has no `IF NOT EXISTS` for
-- `ALTER TABLE ... ADD COLUMN`; safety comes from the migration runner (the same file runs once).
-- A timestamp is TEXT, like completed_at.

ALTER TABLE {schema}runs ADD COLUMN content_erased_at TEXT NULL;
