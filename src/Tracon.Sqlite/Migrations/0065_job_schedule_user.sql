-- A schedule records the user its runs are attributed to.
--
-- For the rationale and the column meaning see PostgreSQL 0077_job_schedule_user.sql.
-- NULL on every existing row, no backfill. SQLite has no `IF NOT EXISTS` for
-- `ALTER TABLE ... ADD COLUMN`; safety comes from the migration runner (the same file runs once).

ALTER TABLE {schema}job_schedules ADD COLUMN user_id TEXT NULL;
