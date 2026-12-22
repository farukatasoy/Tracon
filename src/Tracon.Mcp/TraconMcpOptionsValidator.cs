using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Validates <see cref="TraconMcpOptions"/> when the application starts.
/// </summary>
/// <remarks>
/// This validation is handwritten. <c>ValidateDataAnnotations()</c> uses reflection
/// and produces <c>IL2026</c>.
/// </remarks>
internal sealed class TraconMcpOptionsValidator : IValidateOptions<TraconMcpOptions>
{
    // The shortest poll wait. Below it a server that suggests nothing, or zero, would be asked ten times a second or more
    // for as long as TaskTimeout lasts.
    private static readonly TimeSpan SmallestPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly IOptions<TraconOptions>? _coreOptions;

    /// <summary>Creates the validator.</summary>
    /// <param name="coreOptions">The core options; a task may not be given less time than any other tool call.</param>
    public TraconMcpOptionsValidator(IOptions<TraconOptions>? coreOptions = null) => _coreOptions = coreOptions;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TraconMcpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string>? failures = null;

        // Discovery waits RefreshInterval between passes with Task.Delay, inside
        // a hosted service. A negative value threw there and stopped the host
        // after startup; zero turned the loop into a busy loop against every
        // configured server. While discovery is off no loop runs.
        if (options.Enabled && !TimerPeriod.IsValid(options.RefreshInterval))
        {
            (failures ??= []).Add(TimerPeriod.Failure(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.RefreshInterval)}",
                options.RefreshInterval,
                $" when {nameof(TraconMcpOptions.Enabled)} is on"));
        }

        // Every connect, list, resource read, test connection and OAuth start
        // arms ConnectionTimeout with CancelAfter. Out of range, the connect and the
        // refresh threw outside their per-server handling and aborted discovery for
        // every tenant; zero made every server unreachable. The definition validator
        // and the test-connection endpoint use it while discovery is off too.
        if (!TimerPeriod.IsValid(options.ConnectionTimeout))
        {
            (failures ??= []).Add(TimerPeriod.Failure(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.ConnectionTimeout)}",
                options.ConnectionTimeout));
        }

        // A limit of zero or less refuses every response, the handshake included, and the server reads as unreachable
        // with no word of the limit.
        if (options.MaxResponseBytes < 1)
        {
            (failures ??= []).Add(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.MaxResponseBytes)} must be at least 1. " +
                $"Actual value: {options.MaxResponseBytes}.");
        }

        // Zero or less kept no tool (the loop stopped at the first one, with a warning that quoted the limit) and trimmed
        // every resource to nothing, with no word at start. The two limits that count resources and prompts document that
        // a value below one keeps none, so a host can say "no resources" with them; these three have no such meaning.
        AddWhenBelowOne(options.MaxToolsPerServer, nameof(TraconMcpOptions.MaxToolsPerServer), ref failures);
        AddWhenBelowOne(options.MaxSkillsPerServer, nameof(TraconMcpOptions.MaxSkillsPerServer), ref failures);
        AddWhenBelowOne(options.MaxResourceBytesPerResource, nameof(TraconMcpOptions.MaxResourceBytesPerResource), ref failures);
        AddWhenBelowOne(options.MaxResourceBytesTotal, nameof(TraconMcpOptions.MaxResourceBytesTotal), ref failures);

        // The documentation says "must be greater than zero" and nothing checked it: the cache refused the entry or kept it
        // for no time, and the server asked for authorization again at every refresh, with no word of the setting.
        if (options.OAuthTokenSlidingLifetime <= TimeSpan.Zero)
        {
            (failures ??= []).Add(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.OAuthTokenSlidingLifetime)} must be greater than zero. " +
                $"Actual value: {options.OAuthTokenSlidingLifetime}.");
        }

        // The callback address of a server is this address and a relative path. Without the trailing slash the last path segment
        // is replaced, so a provider that was given the address with the prefix refuses the redirect and nothing says why.
        // Refused rather than completed: completing it would change the address a provider was registered with, unannounced.
        if (options.OAuthCallbackBaseUri is { IsAbsoluteUri: true } callbackBase
            && !callbackBase.AbsolutePath.EndsWith('/'))
        {
            var resolved = new Uri(callbackBase, "api/mcp-servers/NAME/oauth/callback").AbsoluteUri
                .Replace("NAME", "{name}", StringComparison.Ordinal);

            (failures ??= []).Add(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.OAuthCallbackBaseUri)} must end with a slash. " +
                $"Actual value: {callbackBase}. Without it the callback of a server is {resolved}, which drops the last path " +
                $"segment. Write {callbackBase.GetLeftPart(UriPartial.Path)}/ and register that address with the provider.");
        }

        // Compared with the age of the last good listing; it arms no timer.
        if (options.StaleToolRetention < TimeSpan.Zero)
        {
            (failures ??= []).Add(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.StaleToolRetention)} must not be negative. " +
                $"Actual value: {options.StaleToolRetention}.");
        }

        // Only while progress is on, for the same reason as the task values below.
        if (options.ToolProgress.Enabled)
        {
            ValidateToolProgress(options.ToolProgress, ref failures);
        }

        // Only while tasks are on: none of the four values is read otherwise, and a host whose DefaultTimeout is longer
        // than the default TaskTimeout must not stop for a feature it did not turn on.
        if (options.EnableTasks)
        {
            ValidateTasks(options, ref failures);
        }

        return failures is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private void ValidateTasks(TraconMcpOptions options, ref List<string>? failures)
    {
        if (!TimerPeriod.IsValid(options.TaskTimeout))
        {
            (failures ??= []).Add(TimerPeriod.Failure(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.TaskTimeout)}",
                options.TaskTimeout));
        }
        else if (_coreOptions?.Value.Tools.DefaultTimeout is { } toolTimeout && options.TaskTimeout < toolTimeout)
        {
            (failures ??= []).Add(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.TaskTimeout)} must be at least " +
                $"{nameof(TraconToolOptions)}.{nameof(TraconToolOptions.DefaultTimeout)} ({toolTimeout}). " +
                $"Actual value: {options.TaskTimeout}.");
        }

        if (!TimerPeriod.IsValid(options.TaskMaxPollInterval))
        {
            (failures ??= []).Add(TimerPeriod.Failure(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.TaskMaxPollInterval)}",
                options.TaskMaxPollInterval));
        }

        if (options.TaskMinPollInterval < SmallestPollInterval)
        {
            (failures ??= []).Add(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.TaskMinPollInterval)} must be at least " +
                $"{SmallestPollInterval.TotalMilliseconds} milliseconds. Actual value: {options.TaskMinPollInterval}.");
        }
        else if (options.TaskMinPollInterval > options.TaskMaxPollInterval)
        {
            (failures ??= []).Add(
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.TaskMinPollInterval)} must not be longer than " +
                $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.TaskMaxPollInterval)} ({options.TaskMaxPollInterval}). " +
                $"Actual value: {options.TaskMinPollInterval}.");
        }
    }

    private static void ValidateToolProgress(McpToolProgressOptions progress, ref List<string>? failures)
    {
        const string Prefix = $"{nameof(TraconMcpOptions)}.{nameof(TraconMcpOptions.ToolProgress)}.";

        if (progress.MaxEventsPerCall < 1)
        {
            (failures ??= []).Add(
                $"{Prefix}{nameof(McpToolProgressOptions.MaxEventsPerCall)} must be at least 1. " +
                $"Actual value: {progress.MaxEventsPerCall}.");
        }

        // Zero writes each value as it arrives; anything else is the pause of a timer.
        if (progress.MinInterval != TimeSpan.Zero && !TimerPeriod.IsValid(progress.MinInterval))
        {
            (failures ??= []).Add(TimerPeriod.Failure(
                $"{Prefix}{nameof(McpToolProgressOptions.MinInterval)}",
                progress.MinInterval));
        }
    }

    private static void AddWhenBelowOne(int value, string memberName, ref List<string>? failures)
    {
        if (value < 1)
        {
            (failures ??= []).Add($"{nameof(TraconMcpOptions)}.{memberName} must be at least 1. Actual value: {value}.");
        }
    }
}
