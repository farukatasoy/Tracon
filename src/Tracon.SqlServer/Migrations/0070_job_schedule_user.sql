-- A schedule records the user its runs are attributed to.
--
-- For the rationale and the column meaning see PostgreSQL 0077_job_schedule_user.sql.
-- nvarchar(200), the width of runs.user_id: RunLabels.MaxUserIdLength bounds the value at 200.
-- NULL on every existing row, no backfill; nullable with no default, so a metadata-only change.
IF COL_LENGTH(N'{schema}.job_schedules', N'user_id') IS NULL
ALTER TABLE {schema}.job_schedules ADD user_id nvarchar(200) NULL;
