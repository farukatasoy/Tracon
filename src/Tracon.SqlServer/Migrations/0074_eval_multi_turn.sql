-- Multi-turn eval cases.
--
-- For the rationale see PostgreSQL 0079_eval_multi_turn.sql.
IF COL_LENGTH(N'{schema}.eval_cases', N'follow_up_turns') IS NULL
ALTER TABLE {schema}.eval_cases ADD follow_up_turns nvarchar(max) NULL;

IF COL_LENGTH(N'{schema}.eval_case_results', N'turn_results') IS NULL
ALTER TABLE {schema}.eval_case_results ADD turn_results nvarchar(max) NULL;
