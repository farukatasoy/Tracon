using Microsoft.AspNetCore.Http;

namespace Tracon;

/// <summary>
/// Checks the attribution an <see cref="IRunAttributionContext"/> resolved
/// before a run starts, and produces a <c>400</c> when it breaks a limit.
/// </summary>
/// <remarks>
/// <para>
/// The limits on <see cref="RunLabels"/> are enforced by REJECTING the
/// request, never by trimming it. A trimmed label set still reads as a complete
/// measurement to whoever queries the cost report later, so silently dropping
/// the ninth label would corrupt the data it is meant to describe.
/// </para>
/// <para>
/// The check is called <strong>explicitly</strong> at every endpoint that starts
/// a run rather than being an endpoint filter, for the same reason
/// <see cref="QuotaGate"/> is: the endpoints that start runs do not share one
/// route shape.
/// </para>
/// <para>
/// This is the LOUD boundary. The recording path has a second, quiet guard that
/// drops an oversized attribution and logs it, because observability must not
/// break a run that is already under way — reaching that one means the request
/// never passed through here.
/// </para>
/// </remarks>
internal static class RunAttributionGate
{
    /// <summary>Checks the current attribution; produces the response to return if it is invalid.</summary>
    /// <param name="attribution">
    /// The attribution context. When <see langword="null"/> no check is
    /// performed, which is also the outcome for an application that registers
    /// nothing.
    /// </param>
    /// <returns>
    /// The <c>400</c> response to return when a limit is broken; otherwise
    /// <see langword="null"/>.
    /// </returns>
    public static IResult? Check(IRunAttributionContext? attribution)
        => Validate(attribution) is { } detail
            ? Results.Problem(
                title: "Invalid run attribution",
                detail: detail,
                statusCode: StatusCodes.Status400BadRequest)
            : null;

    /// <summary>Checks the current attribution; produces the reason it is invalid.</summary>
    /// <param name="attribution">The attribution context, or <see langword="null"/> when none is registered.</param>
    /// <returns>
    /// The sentence a <c>400</c> carries when a limit is broken; otherwise
    /// <see langword="null"/>. An endpoint with its own error shape (the
    /// OpenAI-compatible ones) wraps the sentence itself.
    /// </returns>
    public static string? Validate(IRunAttributionContext? attribution)
    {
        if (attribution is null)
        {
            return null;
        }

        string? userId;
        IReadOnlyDictionary<string, string>? labels;

        try
        {
            userId = attribution.UserId;
            labels = attribution.Labels;
        }
        catch (Exception)
        {
            // No filter: the getters take no token, so no OperationCanceledException
            // they throw is a cancellation of ours.
            //
            // A consumer implementation reaches into its own identity pipeline
            // and can fail there. That failure is not the caller's fault and
            // must not turn into a 400; the recording path logs it and records
            // the run with no attribution.
            return null;
        }

        if (RunLabels.Validate(string.IsNullOrWhiteSpace(userId) ? null : userId, labels) is not { } error)
        {
            return null;
        }

        return error +
               $" At most {RunLabels.MaxCount} labels are allowed, keys are at most " +
               $"{RunLabels.MaxKeyLength} characters and values at most {RunLabels.MaxValueLength}. " +
               "The run did not start; labels are never trimmed to fit.";
    }

    /// <summary>
    /// Splits a <c>label=key:value</c> query parameter.
    /// </summary>
    /// <param name="label">The raw query value, or <see langword="null"/>.</param>
    /// <returns>
    /// The key and value to filter on. Both are <see langword="null"/> when no
    /// filter was requested; the value alone is <see langword="null"/> when only
    /// a key was given, which matches any value of that key.
    /// </returns>
    /// <remarks>
    /// The split is on the FIRST colon only, so a value may itself contain
    /// colons (a URN or a timestamp, for example). A trailing bare key such as
    /// <c>label=team</c> is legal and means "carries this key at all".
    /// </remarks>
    public static (string? Key, string? Value) ParseLabelFilter(string? label)
    {
        if (label is not { Length: > 0 })
        {
            return (null, null);
        }

        var separator = label.IndexOf(':', StringComparison.Ordinal);

        if (separator < 0)
        {
            return (label, null);
        }

        var key = label[..separator];

        return key.Length == 0 ? (null, null) : (key, label[(separator + 1)..]);
    }

    /// <summary>
    /// Turns the <c>label</c> query parameters of a run list into label filters.
    /// </summary>
    /// <param name="labels">The raw values, one for each <c>label=</c> in the query string; <see langword="null"/> when there are none.</param>
    /// <returns>
    /// The filters, or <see langword="null"/> when no usable <c>label</c> was given; and the sentence a <c>400</c>
    /// carries when a limit is broken, otherwise <see langword="null"/>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Each value is split like <see cref="ParseLabelFilter"/> does. Values of the same key are alternatives
    /// (<c>label=team:payments&amp;label=team:billing</c> is <c>team IN (payments, billing)</c>), and different keys are
    /// all required. A bare key among the values of one key matches any value of it: the alternatives are an OR, and
    /// "carries the key" already contains every value.
    /// </para>
    /// <para>
    /// A value is never split on a comma, so a value may hold one. An entry with no key (<c>label=</c> or
    /// <c>label=:x</c>) names no label and is ignored, as it was for the single-value form.
    /// </para>
    /// </remarks>
    public static (IReadOnlyList<RunLabelFilter>? Filters, string? Problem) ParseLabelFilters(IEnumerable<string>? labels)
    {
        if (labels is null)
        {
            return (null, null);
        }

        var order = new List<string>();
        var wanted = new Dictionary<string, List<string>?>(StringComparer.Ordinal);

        foreach (var raw in labels)
        {
            var (key, value) = ParseLabelFilter(raw);

            if (key is null)
            {
                continue;
            }

            if (!wanted.TryGetValue(key, out var values))
            {
                order.Add(key);
                wanted[key] = value is null ? null : [value];
            }
            else if (value is null)
            {
                // The key on its own contains every value of it.
                wanted[key] = null;
            }
            else if (values is not null && !values.Contains(value, StringComparer.Ordinal))
            {
                values.Add(value);
            }
        }

        if (order.Count == 0)
        {
            return (null, null);
        }

        var filters = new List<RunLabelFilter>(order.Count);

        foreach (var key in order)
        {
            var values = wanted[key];

            var problem = RunLabelFilter.CheckKey(key) ?? (values is null ? null : RunLabelFilter.CheckValues(values));

            if (problem is not null)
            {
                return (null, problem);
            }

            filters.Add(new RunLabelFilter { Key = key, Values = values });
        }

        return RunLabelFilter.CheckList(filters) is { } listProblem ? (null, listProblem) : (filters, null);
    }
}
