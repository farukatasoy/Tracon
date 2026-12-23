-- A run records the culture it was requested with.
--
-- For the rationale and the column meaning see PostgreSQL 0082_run_culture.sql.
-- NULL stays NULL on every existing row; there is no backfill.
-- SQLite has no `IF NOT EXISTS` for `ALTER TABLE ... ADD COLUMN`; safety comes from the
-- migration runner (the same file runs once).

ALTER TABLE {schema}runs ADD COLUMN culture TEXT NULL;
