using System.Reflection;
using Microsoft.Agents.AI;

namespace Tracon.SqlServer.IntegrationTests;

/// <summary>
/// Verifies that <strong>every</strong> public method on the shared store
/// layer is either tested by a tenant isolation contract or exempted with a
/// reason.
/// </summary>
/// <remarks>
/// <para>
/// The easiest thing to miss is a method added
/// <em>tomorrow</em> that is left untested; this audit turns that into a
/// build failure right after compilation.
/// </para>
/// <para>
/// 🚨 Reflection lives ONLY in the TEST project. <c>Tracon.Sql.Shared</c>
/// does not touch reflection and its AOT posture is unaffected.
/// <c>TenantAgnosticAttribute</c> is also <c>internal</c>; the public
/// contract does not grow.
/// </para>
/// <para>
/// An exemption <strong>cannot be silent</strong>: the reason sits next to
/// the method and is visible in code review. The coverage list, in turn,
/// counts the methods the contracts actually exercise; a method that is
/// listed but no longer exists is also an error (a stale entry).
/// </para>
/// </remarks>
public sealed class TenantCoverageTests
{
    /// <summary>
    /// Per store, the methods the tenant isolation contracts ACTUALLY call.
    /// When a new method is added, it enters either here (with a test) or the
    /// <c>[TenantAgnostic]</c> exemption.
    /// </summary>
    private static readonly Dictionary<string, string[]> Covered = new(StringComparer.Ordinal)
    {
        // PeekNextVersionAsync is asserted per tenant by AgentDefinitionStoreContract (the numbering of the tenant it is asked in).
        ["SqlAgentDefinitionStore"] =
            ["GetAsync", "GetVersionAsync", "ListAsync", "ListVersionsAsync", "SaveAsync", "DeleteAsync", "RollbackAsync", "PeekNextVersionAsync"],
        // MeasureAsync, CountAsync, and the tenant-and-directory overloads of ReadAsync and DeleteAsync (IAgentFileTree), name the
        // tenant in every query: SessionWorkspaceFilesTests.A_delete_never_reaches_another_tenant_that_has_the_same_path. The sizing
        // of files a measure does is filtered by the same tenant: AgentFileContentBytesMigrationTests. ListAsync and ReadFileAsync:
        // SessionWorkspaceFilesTests.A_listing_and_a_read_never_reach_another_tenant_that_has_the_same_path.
        ["SqlAgentFileStore"] =
            ["ReadAsync", "WriteAsync", "DeleteAsync", "FileExistsAsync", "ListChildrenAsync", "SearchAsync", "CreateDirectoryAsync", "MeasureAsync", "CountAsync", "ListAsync", "ReadFileAsync"],
        // Not an Sql* type, which is exactly why it used to sit outside this
        // gate. All five methods are asserted cross-tenant by VectorSearchStoreContract
        // (Another_tenant_sees_nothing_in_a_collection_of_the_same_name, Another_tenant_does_not_see_the_collections).
        ["PgVectorSearchStore"] = ["UpsertAsync", "SearchAsync", "DeleteSourceAsync", "ListSourcesAsync", "ListCollectionsAsync"],
        ["SqlAgentSkillStore"] = ["ListAsync", "GetAsync", "SaveAsync", "DeleteAsync"],
        ["SqlToolApprovalRuleStore"] = ["ListAsync", "AddAsync", "DeleteAsync"],
        ["SqlMcpServerStore"] = ["ListAsync", "GetAsync", "SaveAsync", "TrySetOAuthIssuerAsync", "DeleteAsync"],
        ["SqlAttachmentStore"] =
            ["SaveAsync", "GetAsync", "OpenReadAsync", "ListAsync", "DeleteAsync", "DeleteBySessionAsync"],
        ["SqlAuditLog"] = ["WriteAsync", "QueryAsync", "VerifyChainAsync"],
        ["SqlDataSubjectStore"] = ["PreviewAsync", "ExportAsync", "EraseAsync"],
        ["SqlEvalStore"] =
            ["ListSuitesAsync", "GetSuiteAsync", "SaveSuiteAsync", "DeleteSuiteAsync", "CreateRunAsync",
             "GetRunAsync", "GetRunByJobIdAsync", "ListCaseResultsAsync", "QueryRunsAsync", "DiffRunsAsync"],
        ["SqlExperimentStore"] =
            ["ListAsync", "GetAsync", "SaveAsync", "DeleteAsync", "GetRunningAsync", "StartAsync", "StopAsync",
             "SetCanaryPolicyAsync", "AdvanceCanaryRampAsync", "RollbackCanaryAsync"],
        ["SqlJobScheduleStore"] = ["GetAsync", "ListAsync", "SaveAsync", "DeleteAsync"],
        ["SqlJobStore"] = ["EnqueueAsync", "GetAsync", "QueryAsync", "CancelAsync"],
        ["SqlQuotaStore"] =
            ["ListAsync", "GetAsync", "SaveAsync", "DeleteAsync", "GetUsageAsync", "AddUsageAsync",
             "TryClaimThresholdNotificationAsync"],
        ["SqlRetentionPolicyStore"] =
            ["ListPoliciesAsync", "GetPolicyAsync", "SavePolicyAsync", "DeletePolicyAsync", "CreateRunAsync", "ListRunsAsync"],
        // ArchiveBatchAsync: RetentionStoreContract.Archive_batches_delete_only_the_rows_they_archived
        // archives and deletes tenant A while tenant B's row stays.
        ["SqlRetentionStore"] =
            ["CountOlderThanAsync", "ReadForArchiveAsync", "DeleteBatchAsync", "ArchiveBatchAsync", "FindRowLimitCutoffAsync"],
        ["SqlRunScoreStore"] = ["UpsertAsync", "ListAsync", "DeleteAsync", "SummarizeAsync"],
        // 🚨 Four write paths moved from exempt to covered on 2026-08-08
        // AppendEventAsync, CompleteRunAsync, UpdateRunCostAsync and
        // RecordToolInvocationAsync are now filtered by the EXPECTED tenant
        // carried by the call, and RunStoreContract checks this both ways.
        // CompleteLateToolInvocationAsync joined them on 2026-09-18 with the
        // same guard: the tenant travels on the call, and a mismatch updates
        // zero rows rather than throwing — ToolInvocationContract asserts that
        // the row is left untouched when the tenant does not match.
        // RecordNonTokenUsageAsync (the expected-tenant guard) and
        // ListNonTokenUsageAsync (the read-side tenant join) joined them with
        // NonTokenUsageContract, which asserts both directions.
        // RequestCancellationAsync joined them on 2026-10-29 with the same
        // expected-tenant guard: RunStoreContract asserts that a request for
        // another tenant's run writes nothing and that the ambient tenant is
        // not consulted.
        // AppendEventsAsync (a group of events in one statement) carries the same
        // expected-tenant guard as AppendEventAsync: RunStoreContract asserts that
        // another tenant's group writes no row, not even the first, and that the
        // right tenant's group is written.
        // PromoteQueuedRunAsync is the write of StartRunAsync with a guard on the status: RunStoreContract asserts that it stamps
        // the tenant of the start (the ambient one, or the one the call names) and that another tenant does not see the row.
        // ListLatestByLabelAsync filters by the ambient tenant (or the one its query names) like QueryRunsAsync:
        // RunStoreContract.ListLatestByLabelAsync_never_returns_the_runs_of_another_tenant puts a newer run of the same label
        // under another tenant and asserts that it neither replaces the newest run nor appears.
        // ReadEventsOfRunsAsync reads in the ambient tenant like ReadEventsAsync:
        // RunStoreContract.ReadEventsOfRunsAsync_returns_the_ambient_tenants_runs_in_the_order_named_and_each_run_in_sequence_order
        // names runs of two tenants in one query and asserts that each tenant reads only its own.
        ["SqlRunStore"] =
            ["StartRunAsync", "GetRunAsync", "QueryRunsAsync", "ReadEventsAsync", "ListToolInvocationsAsync",
             "GetToolUsageAsync", "GetStatisticsAsync", "GetTimeSeriesAsync", "GetExperimentResultsAsync",
             "AppendEventAsync", "AppendEventsAsync", "CompleteRunAsync", "UpdateRunCostAsync", "RecordToolInvocationAsync",
             "CompleteLateToolInvocationAsync", "RecordNonTokenUsageAsync", "ListNonTokenUsageAsync",
             "RequestCancellationAsync", "PromoteQueuedRunAsync", "ListLatestByLabelAsync", "ReadEventsOfRunsAsync"],
        ["SqlSessionStore"] =
            ["SaveAsync", "GetAsync", "DeleteAsync", "QueryAsync", "TryCreateAsync", "TryUpdateAsync"],
        ["SqlSkillScriptGrantStore"] = ["ListAsync", "FindActiveAsync", "GrantAsync", "RevokeAsync"],
        ["SqlTraceStore"] = ["WriteSpansAsync", "GetTraceByRunAsync"],
        ["SqlVoiceSessionStore"] = ["SaveAsync", "QueryAsync"],
        ["SqlWebhookStore"] =
            ["ListSubscriptionsAsync", "GetSubscriptionAsync", "FindForEventAsync", "SaveSubscriptionAsync",
             "DeleteSubscriptionAsync", "CreateDeliveryAsync", "QueryDeliveriesAsync", "TryReopenDeliveryAsync"],
        ["SqlApiKeyStore"] = ["CreateAsync", "ListAsync", "RevokeAsync"],
        ["SqlTenantProviderBindingStore"] = ["GetAsync", "ListAsync", "UpsertAsync", "DeleteAsync"],
        ["SqlInboundTriggerStore"] = ["GetAsync", "ListAsync", "UpsertAsync", "DeleteAsync"],
        ["SqlTenantEgressPolicyStore"] = ["GetAsync", "UpsertAsync", "DeleteAsync"],
        ["SqlTenantToolPolicyStore"] = ["GetAsync", "UpsertAsync", "DeleteAsync"],
        ["SqlWorkflowCheckpointStore"] = ["CreateAsync", "ReadAsync", "ListAsync", "ListByRunAsync", "DeleteAsync"],
        // PeekNextVersionAsync is asserted per tenant by WorkflowDefinitionStoreContract (another tenant has its own numbering).
        ["SqlWorkflowDefinitionStore"] = ["GetAsync", "ListAsync", "SaveAsync", "DeleteAsync", "ListVersionsAsync", "GetVersionAsync", "RollbackAsync", "PeekNextVersionAsync"],
        ["SqlTenantStore"] = [],
        ["SqlChatHistoryProvider"] = [],
        ["SqlSingletonLeaseStore"] = [],
        ["SqlRateLimitCounterStore"] = [],
        ["SqlIdempotencyStore"] = ["ReserveAsync", "CompleteAsync", "ReleaseAsync"],
        ["SqlRunInputStore"] = ["SaveAsync", "GetAsync"],
        ["SqlRunInjectionStore"] = ["EnqueueAsync", "ClaimPendingAsync", "ListAsync"],
        ["SqlConversationBranchStore"] = ["BranchAsync"],
        // ProviderFileStoreContract claims the same attachment for two tenants (never one copy) and proves another tenant
        // cannot complete, release, fail or remove a row. ClaimOrphansAsync is [TenantAgnostic] maintenance work.
        ["SqlProviderFileStore"] =
            ["ClaimAsync", "CompleteAsync", "ReleaseAsync", "RemoveAsync", "RecordDeleteFailureAsync"],
        // ExpireAsync is NOT listed: it is [TenantAgnostic] maintenance work. It
        // used to be listed here instead, which meant the gate passed on an
        // assertion no contract actually made.
        // CloseByRunAsync closes the pending requests of one run in the caller's tenant, and ListByRunAsync lists them:
        // PendingApprovalStoreContract asserts that another tenant's call closes nothing, lists nothing, and leaves the request pending.
        ["SqlPendingApprovalStore"] = ["CreateAsync", "ListPendingAsync", "GetAsync", "DecideAsync", "ListByRunAsync", "CloseByRunAsync"],
        // WorkflowResponseStoreContract writes both tenants' claims (AddAsync), reads
        // them back per tenant (FindClaimAsync, GetAsync, ListBySourceRunAsync) and proves another
        // tenant can neither abandon (ReplaceAsync, AbandonAsync) nor deliver (MarkDeliveredAsync) a record.
        ["SqlWorkflowResponseStore"] = ["AddAsync", "FindClaimAsync", "ReplaceAsync", "AbandonAsync", "MarkDeliveredAsync", "ListBySourceRunAsync", "GetAsync"],
        // WorkflowRequestStoreContract writes both tenants' rows (AddAsync), lists them per
        // tenant (ListAsync, ListByRunAsync) and proves another tenant's answer marks nothing
        // (MarkAnsweredAsync) or close (CloseByRunAsync) a row of another tenant's run, nor take back its mark
        // (MarkUnansweredAsync). ExpireAsync is [TenantAgnostic] maintenance work.
        ["SqlWorkflowRequestStore"] = ["AddAsync", "ListAsync", "ListByRunAsync", "MarkAnsweredAsync", "MarkUnansweredAsync", "CloseByRunAsync"],
        // Every method is [TenantAgnostic] by design: an upgrade
        // replaces the process for every tenant at once, so a tenant-filtered
        // preflight would under-report the risk.
        ["SqlStatePreflightReader"] = [],
    };

    [Fact]
    public void Every_public_store_method_is_either_tested_or_exempted_with_a_reason()
    {
        var missing = new List<string>();

        foreach (var store in DiscoverStores())
        {
            var covered = Covered.TryGetValue(store.Name, out var listed)
                ? new HashSet<string>(listed, StringComparer.Ordinal)
                : null;

            if (covered is null)
            {
                missing.Add($"{store.Name}: not in the coverage list at all (was a new store added?)");

                continue;
            }

            foreach (var method in PublicMethods(store))
            {
                if (covered.Contains(method.Name))
                {
                    continue;
                }

                if (method.GetCustomAttribute<TenantAgnosticAttribute>() is not null)
                {
                    continue;
                }

                missing.Add($"{store.Name}.{method.Name}");
            }
        }

        missing.ShouldBeEmpty(
            "These methods appear neither in a tenant isolation contract nor are "
            + "exempted with [TenantAgnostic(\"reason\")]: " + string.Join(", ", missing));
    }

    [Fact]
    public void Exemption_cannot_be_granted_without_a_written_reason()
    {
        foreach (var store in DiscoverStores())
        {
            foreach (var method in PublicMethods(store))
            {
                if (method.GetCustomAttribute<TenantAgnosticAttribute>() is not { } exemption)
                {
                    continue;
                }

                // The reason is the only thing that keeps an exemption from
                // being an escape hatch; an empty or one-word text is not
                // accepted.
                exemption.Reason.Length.ShouldBeGreaterThan(
                    40,
                    $"{store.Name}.{method.Name} exemption does not carry a real reason.");
            }
        }
    }

    /// <summary>
    /// Stores that only one provider ships. They are absent from the other
    /// providers' assemblies by design, not because the entry went stale.
    /// </summary>
    private static readonly HashSet<string> ProviderSpecificStores = new(StringComparer.Ordinal)
    {
        "PgVectorSearchStore",
    };

    [Fact]
    public void Coverage_list_carries_no_stale_entries()
    {
        var stores = DiscoverStores().ToDictionary(static type => type.Name, StringComparer.Ordinal);
        var stale = new List<string>();

        foreach (var (storeName, methods) in Covered)
        {
            if (!stores.TryGetValue(storeName, out var store))
            {
                // 🚨 This list is shared by all three provider test projects, and
                // each provider COMPILES the shared sources in (see the
                // Compile Include of Tracon.Sql.Shared), so the scanned
                // assembly differs per provider. A provider-specific store is
                // therefore absent from the other two, which is not staleness.
                // Everything else must still exist, so the ratchet holds for the
                // shared stores.
                if (!ProviderSpecificStores.Contains(storeName))
                {
                    stale.Add($"{storeName} (no such store)");
                }

                continue;
            }

            var actual = PublicMethods(store).Select(static method => method.Name).ToHashSet(StringComparer.Ordinal);

            foreach (var method in methods.Where(method => !actual.Contains(method)))
            {
                stale.Add($"{storeName}.{method}");
            }
        }

        stale.ShouldBeEmpty("These coverage-list entries no longer exist: " + string.Join(", ", stale));
    }

    [Fact]
    public void Audit_actually_finds_stores()
    {
        // 🚨 An empty reflection query would show everything as green. This
        // test guards the gate itself.
        DiscoverStores().Count.ShouldBeGreaterThanOrEqualTo(20);
    }

    /// <summary>
    /// Finds every store class in the provider assembly (linked source).
    /// </summary>
    /// <returns>The store types.</returns>
    private static IReadOnlyList<Type> DiscoverStores()
        => [.. typeof(SqlRunStore).Assembly
            .GetTypes()
            .Where(static type => type is { IsClass: true, IsAbstract: false })
            .Where(static type => string.Equals(type.Namespace, "Tracon", StringComparison.Ordinal))
            // 🚨 There used to be a name filter here (Name.StartsWith("Sql")).
            // PgVectorSearchStore cleared every other filter and failed only on
            // its name, so four public data methods sat outside this gate
            // entirely - neither in Covered nor marked [TenantAgnostic] - while
            // the test stayed green. The gate now selects on SHAPE alone, so the
            // next store added under a different name cannot slip past it.
            .Where(IsStoreLike)
            .OrderBy(static type => type.Name, StringComparer.Ordinal)];

    /// <summary>Whether the type is a store (a persistence surface).</summary>
    /// <param name="type">The candidate type.</param>
    /// <returns><see langword="true"/> if it is a store.</returns>
    private static bool IsStoreLike(Type type)
    {
#pragma warning disable MAAI001 // AgentFileStore is "evaluation purposes only"; same rationale as in production code.
        if (type.IsSubclassOf(typeof(AgentFileStore)) || type.IsSubclassOf(typeof(ChatHistoryProvider)))
#pragma warning restore MAAI001
        {
            return true;
        }

        return type.GetInterfaces().Any(static contract =>
            string.Equals(contract.Namespace, "Tracon", StringComparison.Ordinal)
            && (contract.Name.EndsWith("Store", StringComparison.Ordinal)
                || string.Equals(contract.Name, "IAuditLog", StringComparison.Ordinal)
                // A read-only surface over the SAME tenant-bearing
                // tables. It is named "Reader" rather than "Store" precisely
                // because it never writes, which is exactly how a persistence
                // surface would otherwise slip out of this gate.
                || string.Equals(contract.Name, "IStatePreflightReader", StringComparison.Ordinal)));
    }

    /// <summary>The public instance methods a store declares itself.</summary>
    /// <param name="store">The store type.</param>
    /// <returns>The methods.</returns>
    private static IEnumerable<MethodInfo> PublicMethods(Type store)
        => store
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static method => !method.IsSpecialName)
            .Where(static method => method.DeclaringType != typeof(object));
}
