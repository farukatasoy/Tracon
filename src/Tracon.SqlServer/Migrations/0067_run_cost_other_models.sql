-- A run's cost says whether its usage includes tokens another model spent.
--
-- For the rationale and the column meaning see PostgreSQL 0074_run_cost_other_models.sql.
-- NULL stays NULL on every existing row and means "not known"; there is no backfill.
IF COL_LENGTH(N'{schema}.runs', N'cost_includes_other_models') IS NULL
ALTER TABLE {schema}.runs ADD cost_includes_other_models bit NULL;
