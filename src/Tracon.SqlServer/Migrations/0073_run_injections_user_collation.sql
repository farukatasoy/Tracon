-- Gives run_injections.user_id the ordinal collation used by every other user-identity column.
--
-- An identity provider keeps letter case, so "Bs7" and "bs7" are two different users. Migration
-- 0072_run_injections.sql created user_id without an explicit COLLATE clause, leaving it at the
-- database default. No index references user_id, and the column stays nullable nvarchar(200).
IF COL_LENGTH(N'{schema}.run_injections', N'user_id') IS NOT NULL
ALTER TABLE {schema}.run_injections ALTER COLUMN user_id nvarchar(200) COLLATE Latin1_General_BIN2 NULL;
