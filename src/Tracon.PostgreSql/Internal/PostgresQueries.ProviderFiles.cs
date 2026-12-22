namespace Tracon;

internal sealed partial class PostgresQueries
{
    private void InitProviderFilesQueries()
    {
        var current = $"""
            FROM {Schema}.provider_files
             WHERE tenant_id = @tenant_id AND attachment_id = @attachment_id AND provider = @provider
               AND credential_scope = @credential_scope AND endpoint = @endpoint AND retired_at IS NULL
            """;

        SelectCurrentProviderFile = $"""
            SELECT {ProviderFileColumns},
                   CASE WHEN claimed_until > {LeaseInstant("at_now")} THEN 1 ELSE 0 END,
                   CASE WHEN expires_at <= {LeaseInstant("usable_until")} THEN 1 ELSE 0 END
              {current};
            """;

        RetireProviderFile = $"""
            UPDATE {Schema}.provider_files
               SET retired_at = {LeaseInstant("at_now")}
             WHERE tenant_id = @tenant_id AND id = @id AND retired_at IS NULL;
            """;

        RefuseProviderFile = $"""
            UPDATE {Schema}.provider_files
               SET retired_at = COALESCE(retired_at, {LeaseInstant("at_now")}),
                   state = CASE WHEN state = 1 THEN 3 ELSE state END
             WHERE tenant_id = @tenant_id AND id = @id;
            """;

        InsertProviderFile = $"""
            INSERT INTO {Schema}.provider_files
                   (id, tenant_id, attachment_id, provider, credential_scope, credential_revision, endpoint,
                    state, created_at, claimed_until, delete_attempts)
            VALUES (@id, @tenant_id, @attachment_id, @provider, @credential_scope, @credential_revision, @endpoint,
                    0, {LeaseInstant("at_now")}, {LeaseInstant("claim_until")}, 0)
            RETURNING {ProviderFileColumns};
            """;

        CompleteProviderFile = $"""
            UPDATE {Schema}.provider_files
               SET provider_file_id = @provider_file_id, expires_at = @expires_at, claimed_until = NULL,
                   state = CASE WHEN state = 0 THEN 1 ELSE state END
             WHERE tenant_id = @tenant_id AND id = @id AND provider_file_id IS NULL;
            """;

        DeleteEmptyProviderFile = $"""
            DELETE FROM {Schema}.provider_files
             WHERE tenant_id = @tenant_id AND id = @id AND provider_file_id IS NULL;
            """;

        DeleteProviderFile = $"""
            DELETE FROM {Schema}.provider_files
             WHERE tenant_id = @tenant_id AND id = @id;
            """;

        // Every tenant: the collector is host-wide. SKIP LOCKED, so two instances never take one row.
        ClaimOrphanedProviderFiles = $"""
            UPDATE {Schema}.provider_files
               SET claimed_until = {LeaseInstant("claim_until")}
             WHERE id IN (
                 SELECT pf.id
                   FROM {Schema}.provider_files AS pf
                  WHERE (pf.claimed_until IS NULL OR pf.claimed_until <= {LeaseInstant("at_now")})
                    AND (pf.state <> 2 OR pf.expires_at <= {LeaseInstant("at_now")})
                    AND (pf.retired_at IS NOT NULL
                         OR pf.expires_at <= {LeaseInstant("at_now")}
                         OR NOT EXISTS (SELECT 1 FROM {Schema}.attachments AS a
                                         WHERE a.id = pf.attachment_id AND a.tenant_id = pf.tenant_id))
                  ORDER BY COALESCE(pf.claimed_until, pf.created_at)
                  LIMIT @limit
                  FOR UPDATE SKIP LOCKED
             )
             RETURNING {ProviderFileColumns};
            """;

        RecordProviderFileDeleteFailure = $"""
            UPDATE {Schema}.provider_files
               SET delete_attempts = delete_attempts + 1, last_error = @last_error,
                   state = CASE WHEN delete_attempts + 1 >= @max_attempts THEN 2 ELSE state END,
                   claimed_until = {LeaseInstant("claim_until")}
             WHERE tenant_id = @tenant_id AND id = @id
             RETURNING state;
            """;
    }
}
