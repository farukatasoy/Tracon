-- A run records the culture it was requested with.
--
-- For the rationale and the column meaning see PostgreSQL 0082_run_culture.sql.
-- 85 is the longest culture name .NET accepts. NULL stays NULL on every existing row; there is
-- no backfill.
IF COL_LENGTH(N'{schema}.runs', N'culture') IS NULL
ALTER TABLE {schema}.runs ADD culture nvarchar(85) NULL;
