-- A workflow run records when the copies of its workflow session's content were erased.
--
-- For the rationale and the column meaning see PostgreSQL 0076_run_content_erased.sql.
-- NULL on every existing row, no backfill; nullable with no default, so a metadata-only change.
IF COL_LENGTH(N'{schema}.runs', N'content_erased_at') IS NULL
ALTER TABLE {schema}.runs ADD content_erased_at datetimeoffset(7) NULL;
