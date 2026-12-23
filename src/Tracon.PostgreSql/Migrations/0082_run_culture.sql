-- A run records the culture it was requested with.
--
-- A run that starts with a culture runs on that culture's instructions. A run Tracon later starts
-- from it (the continuation after an approval decision, an automatic continuation after a crash,
-- a replay) read no culture from anywhere and ran on the default instructions: a conversation that
-- started in one language was answered in another after the approval.
--
-- The column holds the requested TEXT ("tr-TR"), not the instruction entry it selected: a
-- definition that gains a "tr-TR" entry later is found by a run that carries it, while the pinned
-- definition version stays the same.
--
-- NULL means no culture was requested, or the row is older than this column. Both run on the
-- default instructions, which is what happened before. There is no backfill.
--
-- The column is added AT THE END: the reader uses fixed column ordinals. An older process names its
-- columns, so it neither writes nor reads this one and keeps working against the new schema.

ALTER TABLE {schema}.runs ADD COLUMN IF NOT EXISTS culture text;
