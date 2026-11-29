using Microsoft.Extensions.Configuration;

namespace Tracon;

public static partial class TraconServiceCollectionExtensions
{
    /// <summary>Binds scheduling settings from configuration.</summary>
    private static void BindScheduling(IConfigurationSection section, TraconSchedulingOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconSchedulingOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.Boolean(
            nameof(TraconSchedulingOptions.RunWorker),
            static o => o.RunWorker,
            static (o, v) => o.RunWorker = v);

        read.Int32(
            nameof(TraconSchedulingOptions.MaxConcurrentJobs),
            static o => o.MaxConcurrentJobs,
            static (o, v) => o.MaxConcurrentJobs = v);

        read.TimeSpan(
            nameof(TraconSchedulingOptions.PollInterval),
            static o => o.PollInterval,
            static (o, v) => o.PollInterval = v);

        read.TimeSpan(
            nameof(TraconSchedulingOptions.LeaseDuration),
            static o => o.LeaseDuration,
            static (o, v) => o.LeaseDuration = v);

        read.Int32(
            nameof(TraconSchedulingOptions.MaxAttempts),
            static o => o.MaxAttempts,
            static (o, v) => o.MaxAttempts = v);

        read.TimeSpan(
            nameof(TraconSchedulingOptions.RetryDelay),
            static o => o.RetryDelay,
            static (o, v) => o.RetryDelay = v);

        read.TimeSpan(
            nameof(TraconSchedulingOptions.MaxRetryDelay),
            static o => o.MaxRetryDelay,
            static (o, v) => o.MaxRetryDelay = v);

        read.Int32(
            nameof(TraconSchedulingOptions.MaxItemsPerJob),
            static o => o.MaxItemsPerJob,
            static (o, v) => o.MaxItemsPerJob = v);

        BindSchedulingCollections(section, options);
    }

    /// <summary>Binds the six collection keys of the <c>Tracon:Scheduling</c> section.</summary>
    /// <remarks>
    /// <para>
    /// These were listed as configuration keys and once bound nowhere, so a
    /// worker's lane budget in <c>appsettings.json</c> was silently ignored and
    /// the worker leased every lane.
    /// </para>
    /// <para>
    /// A list that is present REPLACES the default. A dictionary entry keeps its
    /// key as written: lanes and handler keys are matched ordinally. A per-lane
    /// budget or a duration that is not readable is left out and named at startup
    /// by <see cref="UnreadableConfigurationValidator{TOptions}"/> — a skipped
    /// budget with no word is exactly the silent failure this method closes.
    /// </para>
    /// </remarks>
    private static void BindSchedulingCollections(IConfigurationSection section, TraconSchedulingOptions options)
    {
        var read = ConfigurationValueReader.For(section, options);

        read.StringArray(
            nameof(TraconSchedulingOptions.Lanes),
            static o => o.Lanes,
            static (o, v) => o.Lanes = v);

        read.Int32Map(nameof(TraconSchedulingOptions.MaxConcurrentJobsPerLane), options.MaxConcurrentJobsPerLane);

        read.StringMap(nameof(TraconSchedulingOptions.LaneByHandlerKey), options.LaneByHandlerKey);

        read.StringList(nameof(TraconSchedulingOptions.HttpSchedulableHandlerKeys), options.HttpSchedulableHandlerKeys);

        read.TimeSpanMap(nameof(TraconSchedulingOptions.MaxDurationByHandlerKey), options.MaxDurationByHandlerKey);

        BindTenantCaps(section, options);
    }

    /// <summary>The two <c>Tracon:Scheduling</c> keys the <c>TenantCaps</c> list replaced; neither is bound.</summary>
    private static readonly string[] RemovedTenantCapKeys = ["MaxLeasedPerTenant", "TenantCapHandlerKeys"];

    /// <summary>Binds the <c>Tracon:Scheduling:TenantCaps</c> list: one entry for each ceiling.</summary>
    /// <remarks>
    /// <para>
    /// An entry is <c>{ "HandlerKeys": [ ... ], "MaxLeasedPerTenant": n }</c>. A list that is present REPLACES the default,
    /// the rule of every list here. An entry is bound as written, even when it names no key or no readable number: the
    /// options validator names an entry that would cap nothing, instead of the ceiling silently vanishing. A number
    /// that cannot be read is bound as zero and named at startup with its text by
    /// <see cref="UnreadableConfigurationValidator{TOptions}"/>.
    /// </para>
    /// </remarks>
    private static void BindTenantCaps(IConfigurationSection section, TraconSchedulingOptions options)
    {
        var path = ConfigurationValueReader.PathOf(section, nameof(TraconSchedulingOptions.TenantCaps));
        var capsSection = section.GetSection(nameof(TraconSchedulingOptions.TenantCaps));
        var report = UnreadableConfigurationReport.For(options);

        report.Clear(path);

        // The two keys the list replaced are no longer read. A host that still sets one would lose its ceiling without a
        // word, so the key is named at startup together with the one that takes its place.
        foreach (var removed in RemovedTenantCapKeys)
        {
            var removedPath = ConfigurationValueReader.PathOf(section, removed);
            var removedSection = section.GetSection(removed);

            report.Clear(removedPath);

            if (removedSection.Exists() && (!string.IsNullOrWhiteSpace(removedSection.Value) || removedSection.GetChildren().Any()))
            {
                report.RecordMessage(
                    removedPath,
                    $"{removedPath} is no longer read. Write each per-tenant lease ceiling as an entry of {path}: " +
                    $"{path}{ConfigurationPath.KeyDelimiter}0{ConfigurationPath.KeyDelimiter}HandlerKeys{ConfigurationPath.KeyDelimiter}0 and " +
                    $"{path}{ConfigurationPath.KeyDelimiter}0{ConfigurationPath.KeyDelimiter}MaxLeasedPerTenant.",
                    static () => true);
            }
        }

        var entries = capsSection.GetChildren().ToList();

        if (entries.Count == 0)
        {
            // One value and no entries (TenantCaps=2): the binder reads entries and would ignore it without a word.
            if (!string.IsNullOrWhiteSpace(capsSection.Value))
            {
                report.RecordMessage(
                    path,
                    $"{path} is {UnreadableConfigurationReport.Quote(capsSection.Value)}, a single value. A list of ceilings is written as one " +
                    $"entry per key: write it as {path}{ConfigurationPath.KeyDelimiter}0{ConfigurationPath.KeyDelimiter}HandlerKeys and " +
                    $"{path}{ConfigurationPath.KeyDelimiter}0{ConfigurationPath.KeyDelimiter}MaxLeasedPerTenant.",
                    () => options.TenantCaps.Count == 0);
            }

            return;
        }

        options.TenantCaps.Clear();

        foreach (var entry in entries)
        {
            var handlerKeys = new List<string>();
            var read = ConfigurationValueReader.For(entry, options);

            read.StringList(nameof(JobTenantCap.HandlerKeys), handlerKeys);

            var batch = read.Batch();
            var cap = new JobTenantCap
            {
                HandlerKeys = handlerKeys,
                MaxLeasedPerTenant = batch.Int32(entry, nameof(JobTenantCap.MaxLeasedPerTenant)) ?? 0,
            };

            options.TenantCaps.Add(cap);
            batch.Commit(() => options.TenantCaps.Any(held => ReferenceEquals(held, cap)));
        }
    }

    /// <summary>Binds single-executor selection settings from configuration.</summary>
    private static void BindSingletonExecution(IConfigurationSection section, SingletonExecutionOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(SingletonExecutionOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.TimeSpan(
            nameof(SingletonExecutionOptions.LeaseDuration),
            static o => o.LeaseDuration,
            static (o, v) => o.LeaseDuration = v);

        if (section[nameof(SingletonExecutionOptions.OwnerId)] is { Length: > 0 } ownerId)
        {
            options.OwnerId = ownerId;
        }
    }

    /// <summary>Binds the <c>Tracon:Quotas</c> section.</summary>
    private static void BindQuotas(IConfigurationSection section, TraconQuotaOptions options)
    {
        var read = ConfigurationValueReader.For(section, options);

        // Every sub-section is responsible for ITS OWN existence check: an
        // early return silently swallows later sections.
        if (!section.Exists())
        {
            return;
        }

        read.Boolean(
            nameof(TraconQuotaOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        if (section[nameof(TraconQuotaOptions.TimeZone)] is { Length: > 0 } timeZone)
        {
            options.TimeZone = timeZone;
        }

        read.Boolean(
            nameof(TraconQuotaOptions.AllowOnStoreFailure),
            static o => o.AllowOnStoreFailure,
            static (o, v) => o.AllowOnStoreFailure = v);

        read.Boolean(
            nameof(TraconQuotaOptions.PublishThresholdToRunStream),
            static o => o.PublishThresholdToRunStream,
            static (o, v) => o.PublishThresholdToRunStream = v);

        // A list that is present REPLACES the default. An entry that is not a
        // number is left out and named at startup with its position and its text
        // Skipping it with no word started the application with a shorter
        // list than the operator wrote.
        read.Int32List(nameof(TraconQuotaOptions.ThresholdPercents), options.ThresholdPercents);
    }

    /// <summary>Binds the <c>Tracon:RateLimit</c> section.</summary>
    private static void BindRateLimit(IConfigurationSection section, TraconRateLimitOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconRateLimitOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.Int32(
            nameof(TraconRateLimitOptions.PermitLimit),
            static o => o.PermitLimit,
            static (o, v) => o.PermitLimit = v);

        read.TimeSpan(
            nameof(TraconRateLimitOptions.Window),
            static o => o.Window,
            static (o, v) => o.Window = v);

        read.Int32(
            nameof(TraconRateLimitOptions.QueueLimit),
            static o => o.QueueLimit,
            static (o, v) => o.QueueLimit = v);

        read.Enum<RateLimitPartitionKind>(
            nameof(TraconRateLimitOptions.Partition),
            static o => o.Partition,
            static (o, v) => o.Partition = v);

        read.Enum<RateLimitScope>(
            nameof(TraconRateLimitOptions.Scope),
            static o => o.Scope,
            static (o, v) => o.Scope = v);
    }

    /// <summary>Binds the <c>Tracon:Idempotency</c> section.</summary>
    private static void BindIdempotency(IConfigurationSection section, TraconIdempotencyOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconIdempotencyOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.Int32(
            nameof(TraconIdempotencyOptions.MaxKeyLength),
            static o => o.MaxKeyLength,
            static (o, v) => o.MaxKeyLength = v);

        read.TimeSpan(
            nameof(TraconIdempotencyOptions.ReservationTimeout),
            static o => o.ReservationTimeout,
            static (o, v) => o.ReservationTimeout = v);
    }

    /// <summary>Binds the <c>Tracon:AsyncRun</c> section.</summary>
    private static void BindAsyncRun(IConfigurationSection section, TraconAsyncRunOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconAsyncRunOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.Int32(
            nameof(TraconAsyncRunOptions.MaxAttempts),
            static o => o.MaxAttempts,
            static (o, v) => o.MaxAttempts = v);
    }

    /// <summary>Binds the <c>Tracon:RunReconciliation</c> section.</summary>
    private static void BindRunReconciliation(IConfigurationSection section, RunReconciliationOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(RunReconciliationOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.TimeSpan(
            nameof(RunReconciliationOptions.HeartbeatInterval),
            static o => o.HeartbeatInterval,
            static (o, v) => o.HeartbeatInterval = v);

        read.TimeSpan(
            nameof(RunReconciliationOptions.OrphanThreshold),
            static o => o.OrphanThreshold,
            static (o, v) => o.OrphanThreshold = v);

        read.TimeSpan(
            nameof(RunReconciliationOptions.ScanInterval),
            static o => o.ScanInterval,
            static (o, v) => o.ScanInterval = v);

        read.Int32(
            nameof(RunReconciliationOptions.MaxRunsPerScan),
            static o => o.MaxRunsPerScan,
            static (o, v) => o.MaxRunsPerScan = v);
    }

    /// <summary>Binds the <c>Tracon:RunContinuation</c> section.</summary>
    private static void BindRunContinuation(IConfigurationSection section, TraconRunContinuationOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconRunContinuationOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.Int32(
            nameof(TraconRunContinuationOptions.MaxAttempts),
            static o => o.MaxAttempts,
            static (o, v) => o.MaxAttempts = v);
    }

    /// <summary>Binds the <c>Tracon:Drain</c> section.</summary>
    private static void BindDrain(IConfigurationSection section, TraconDrainOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconDrainOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.TimeSpan(
            nameof(TraconDrainOptions.Timeout),
            static o => o.Timeout,
            static (o, v) => o.Timeout = v);
    }

    /// <summary>Binds the <c>Tracon:StructuredResponse</c> section.</summary>
    private static void BindStructuredResponse(IConfigurationSection section, TraconStructuredResponseOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(TraconStructuredResponseOptions.Enabled),
            static o => o.Enabled,
            static (o, v) => o.Enabled = v);

        read.Int32(
            nameof(TraconStructuredResponseOptions.MaxRepairAttempts),
            static o => o.MaxRepairAttempts,
            static (o, v) => o.MaxRepairAttempts = v);
    }

    /// <summary>Binds the <c>Tracon:Workspace</c> section.</summary>
    private static void BindWorkspace(IConfigurationSection section, TraconWorkspaceOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Int64(
            nameof(TraconWorkspaceOptions.MaxFileBytes),
            static o => o.MaxFileBytes,
            static (o, v) => o.MaxFileBytes = v);

        read.Int64(
            nameof(TraconWorkspaceOptions.MaxSessionBytes),
            static o => o.MaxSessionBytes,
            static (o, v) => o.MaxSessionBytes = v);

        read.Int64(
            nameof(TraconWorkspaceOptions.MaxTenantBytes),
            static o => o.MaxTenantBytes,
            static (o, v) => o.MaxTenantBytes = v);
    }

    /// <summary>Binds the <c>Tracon:Canary</c> section.</summary>
    private static void BindCanary(IConfigurationSection section, CanaryOptions options)
    {
        if (!section.Exists())
        {
            return;
        }

        var read = ConfigurationValueReader.For(section, options);

        read.Boolean(
            nameof(CanaryOptions.AutoRollbackEnabled),
            static o => o.AutoRollbackEnabled,
            static (o, v) => o.AutoRollbackEnabled = v);

        read.TimeSpan(
            nameof(CanaryOptions.ScanInterval),
            static o => o.ScanInterval,
            static (o, v) => o.ScanInterval = v);
    }
}
