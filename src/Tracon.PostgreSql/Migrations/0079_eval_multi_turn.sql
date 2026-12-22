-- Multi-turn eval cases.
--
-- `eval_cases.follow_up_turns` holds the turns after `query`: a JSON array of
-- `{"query": ..., "expectedOutput": ..., "expectedToolCalls": [...]}`, the same
-- JSON-text convention as `parameters`. `eval_case_results.turn_results` holds one
-- entry for each turn of such a case that ran. NULL in either column is a single
-- turn: both columns are nullable with no default, so no existing row is rewritten
-- and every row written before reads as it did.
ALTER TABLE {schema}.eval_cases ADD COLUMN IF NOT EXISTS follow_up_turns jsonb;
ALTER TABLE {schema}.eval_case_results ADD COLUMN IF NOT EXISTS turn_results jsonb;
