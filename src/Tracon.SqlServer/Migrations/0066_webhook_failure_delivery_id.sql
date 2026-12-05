-- The delivery whose failure the consecutive-failure counter of a webhook subscription counted last.
--
-- The delivery job writes a failure again when the answer to its first write was lost, and runs the last attempt of a
-- delivery again when the job is leased again before the delivery was recorded as failed. A failure that names the
-- delivery stored here is that same failure and is not counted again. A success leaves the column as it is: a repeat
-- that arrives after another delivery's success must still find it.
--
-- The store owns the column: reads do not report it and saving a subscription does not write it. Added at the END of
-- the table (SqlWebhookStore reads by bare ordinal), nullable, with no default and no foreign key: a row written before
-- this column existed counts its next failure, as it did before, and the delivery history may be deleted by retention
-- while the value stays a plain key that is only compared.

IF COL_LENGTH(N'{schema}.webhook_subscriptions', N'last_failure_delivery_id') IS NULL
    ALTER TABLE {schema}.webhook_subscriptions ADD last_failure_delivery_id uniqueidentifier NULL;
