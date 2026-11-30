-- How many turns of a voice conversation ended with an `error` frame because a provider, the model or the run failed.
--
-- A failed turn leaves the connection open: the client reads `error` and `done`, and the conversation goes on. The
-- record's end reason therefore says how the CONNECTION ended (usually `Client`), and this count says whether the
-- conversation met a technical failure on the way. A turn the run questions refused and a turn the client cut off are
-- not failures and are not counted.
--
-- Added at the END of the table: SqlVoiceSessionStore reads by bare ordinal. NOT NULL with a named default of 0, so a
-- row written before this column existed reads as a conversation with no failed turn, which is what such a row recorded.

IF COL_LENGTH(N'{schema}.voice_sessions', N'failed_turns') IS NULL
    ALTER TABLE {schema}.voice_sessions ADD failed_turns int NOT NULL
        CONSTRAINT DF_voice_sessions_failed_turns DEFAULT 0;
