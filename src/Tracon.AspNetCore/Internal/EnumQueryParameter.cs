using System.Globalization;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Tracon;

/// <summary>
/// Refuses a value that names no member of an enum parameter, for every endpoint of the group it is added to: a number
/// the binder accepted, and a text the binder rejected.
/// </summary>
/// <remarks>
/// <para>
/// The binder parses an enum parameter with <c>Enum.TryParse</c>, which accepts any integer, so <c>?status=99</c> binds
/// to a value that is in no member. Text that names no member never reaches a handler: the binder rejects it and the
/// request delegate marks the request 400 before the filters run. A nullable parameter is rejected without a word (the
/// request delegate generator neither logs nor throws for it, so no exception reaches the parameter middleware), which
/// left a bare 400 in every environment. The filter names the parameter and the members, as it does for a number, which
/// is the same mistake spelled differently. A handler whose value feeds a <c>switch</c> that throws on the unknown
/// member ended in a 500, and one that filters on it answered 200 with an empty page.
/// </para>
/// <para>
/// The check is one endpoint filter factory on the group, so an endpoint added tomorrow is covered without its author
/// knowing the binder's rule: the factory reads the handler's own signature once, when the endpoint is built, and an
/// endpoint with no enum parameter pays nothing at run time.
/// </para>
/// </remarks>
internal static class EnumQueryParameter
{
    /// <summary>The filter factory to add to a route group with <c>AddEndpointFilterFactory</c>.</summary>
    /// <param name="context">What the framework knows about the handler.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <returns>The pipeline, with the check in front when the handler has an enum parameter.</returns>
    public static EndpointFilterDelegate Filter(EndpointFilterFactoryContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var parameters = context.MethodInfo.GetParameters();
        List<(int Index, Type Type, string Name, bool IsArray)>? enums = null;

        for (var index = 0; index < parameters.Length; index++)
        {
            var parameterType = parameters[index].ParameterType;

            // A repeated query parameter binds to an array of the enum (`status=Failed&status=Running`).
            var isArray = parameterType.IsArray && parameterType.GetElementType()!.IsEnum;
            var type = isArray
                ? parameterType.GetElementType()!
                : Nullable.GetUnderlyingType(parameterType) ?? parameterType;

            if (!type.IsEnum)
            {
                continue;
            }

            var name = parameters[index].GetCustomAttribute<FromQueryAttribute>()?.Name ?? parameters[index].Name;

            if (name is { Length: > 0 })
            {
                (enums ??= []).Add((index, type, name, isArray));
            }
        }

        if (enums is null)
        {
            return next;
        }

        var checks = enums.ToArray();

        return invocationContext =>
        {
            var httpContext = invocationContext.HttpContext;
            var bindingFailed = httpContext.Response.StatusCode == StatusCodes.Status400BadRequest && !httpContext.Response.HasStarted;

            foreach (var (index, type, name, isArray) in checks)
            {
                // `Enum.TryParse` reads `Failed,Completed` as the two members OR-ed together, which names a third member or
                // none: the binder accepts it and the request is answered with the wrong set. Only a flags enum is written
                // as a list.
                if (!type.IsDefined(typeof(FlagsAttribute), inherit: false) && ContainsComma(httpContext, name))
                {
                    return ValueTask.FromResult<object?>(Problem(name, type, commaSeparated: true));
                }

                if (bindingFailed && NamesNoMember(httpContext, type, name, isArray))
                {
                    return ValueTask.FromResult<object?>(Problem(name, type));
                }

                if (isArray)
                {
                    // Each element of a repeated parameter is a member, or the request names a number the binder accepted.
                    if (invocationContext.Arguments[index] is Array values && values.Cast<object>().Any(value => !IsMember(type, value)))
                    {
                        return ValueTask.FromResult<object?>(Problem(name, type));
                    }
                }
                else if (invocationContext.Arguments[index] is { } value && !IsMember(type, value))
                {
                    return ValueTask.FromResult<object?>(Problem(name, type));
                }
            }

            return next(invocationContext);
        };
    }

    /// <summary>Says whether any text the caller sent for the parameter holds a comma.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="name">The parameter name.</param>
    /// <returns><see langword="true"/> when a query value or the route value holds a comma.</returns>
    private static bool ContainsComma(HttpContext httpContext, string name)
    {
        if (httpContext.Request.Query.TryGetValue(name, out var values))
        {
            foreach (var text in values)
            {
                if (text is not null && text.Contains(',', StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return httpContext.Request.RouteValues.TryGetValue(name, out var route)
            && Convert.ToString(route, CultureInfo.InvariantCulture) is { } routeText
            && routeText.Contains(',', StringComparison.Ordinal);
    }

    /// <summary>Says whether the caller sent a text for the parameter that names no member of its enum.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="type">The enum.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="isArray">Whether the parameter takes every value the query repeats, not the first.</param>
    /// <returns><see langword="true"/> when a text names no member.</returns>
    private static bool NamesNoMember(HttpContext httpContext, Type type, string name, bool isArray)
    {
        if (!isArray)
        {
            return RawText(httpContext, name) is { Length: > 0 } text && !Enum.TryParse(type, text, ignoreCase: false, out _);
        }

        if (!httpContext.Request.Query.TryGetValue(name, out var values))
        {
            return false;
        }

        foreach (var text in values)
        {
            if (text is { Length: > 0 } && !Enum.TryParse(type, text, ignoreCase: false, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gets the text the caller sent for a parameter: the first query value, or the route value of that name.</summary>
    /// <param name="httpContext">The current request.</param>
    /// <param name="name">The parameter name.</param>
    /// <returns>The text, or <see langword="null"/> when the request carries none.</returns>
    internal static string? RawText(HttpContext httpContext, string name)
    {
        if (httpContext.Request.Query.TryGetValue(name, out var query) && query.Count > 0)
        {
            return query[0];
        }

        return httpContext.Request.RouteValues.TryGetValue(name, out var route)
            ? Convert.ToString(route, CultureInfo.InvariantCulture)
            : null;
    }

    private static bool IsMember(Type type, object value)
    {
        if (Enum.IsDefined(type, value))
        {
            return true;
        }

        // A flags enum names a combination by the members it is made of.
        if (!type.IsDefined(typeof(FlagsAttribute), inherit: false))
        {
            return false;
        }

        var all = 0UL;

        foreach (var member in Enum.GetValues(type))
        {
            all |= Convert.ToUInt64(member, System.Globalization.CultureInfo.InvariantCulture);
        }

        var bits = unchecked((ulong)Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));

        return (bits & ~all) == 0;
    }

    private static ProblemHttpResult Problem(string name, Type type, bool commaSeparated = false)
        => TypedResults.Problem(
            title: JsonBindingProblemMiddleware.ParameterProblemTitle,
            detail: $"'{name}' must be one of: {string.Join(", ", Enum.GetNames(type))}."
                + (commaSeparated ? $" Send one value for each '{name}' parameter; a comma does not separate values." : string.Empty),
            statusCode: StatusCodes.Status400BadRequest);
}
