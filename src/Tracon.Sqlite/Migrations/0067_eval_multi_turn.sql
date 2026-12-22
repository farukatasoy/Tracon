-- Multi-turn eval cases.
--
-- For the rationale see PostgreSQL 0079_eval_multi_turn.sql.
ALTER TABLE {schema}eval_cases ADD COLUMN follow_up_turns TEXT NULL;
ALTER TABLE {schema}eval_case_results ADD COLUMN turn_results TEXT NULL;
