-- A run's cost says whether its usage includes tokens another model spent.
--
-- For the rationale and the column meaning see PostgreSQL 0074_run_cost_other_models.sql.
-- NULL stays NULL on every existing row and means "not known"; there is no backfill.
-- SQLite has no `IF NOT EXISTS` for `ALTER TABLE ... ADD COLUMN`; safety comes from the
-- migration runner (the same file runs once). A boolean is INTEGER, like non_token_estimated.

ALTER TABLE {schema}runs ADD COLUMN cost_includes_other_models INTEGER NULL;
