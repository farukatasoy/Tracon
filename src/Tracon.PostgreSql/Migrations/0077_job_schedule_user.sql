-- A schedule records the user its runs are attributed to.
--
-- `user_id` holds the run attribution (IRunAttributionContext.UserId) of the caller that last
-- saved the schedule over HTTP, or the value host code wrote. Each time the schedule fires, the
-- worker writes it into the job over any `userId` the payload names, so a run's user, its quota
-- and its tool authorization come from the identity pipeline and never from a payload an
-- administrator typed. It is the same value space as runs.user_id (an opaque string of at most
-- 200 characters, RunLabels.MaxUserIdLength), NOT the audit actor `created_by` holds.
--
-- 🚨 NULL on every existing row, no backfill. The payload's `userId` is exactly the statement
-- this column replaces, and `created_by` is another value space that the HTTP endpoint never
-- wrote. An existing schedule runs with no user until someone saves it again.
--
-- Nullable with no default: a metadata-only change. The column is added AT THE END, and the
-- schedule reader (SqlQueriesBase.ScheduleColumns) reads it at the last ordinal.

ALTER TABLE {schema}.job_schedules ADD COLUMN IF NOT EXISTS user_id text;
