namespace Tracon.Cli;

/// <summary>Reads <c>--name value</c> style arguments by hand — a handful of commands do not need a full parser library.</summary>
internal static class CliArgs
{
    /// <summary>Returns the value following <paramref name="name"/>, or <see langword="null"/> if absent.</summary>
    public static string? GetOption(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    /// <summary>Returns every value that follows <paramref name="name"/>, in order, for an option that may repeat.</summary>
    public static IReadOnlyList<string> GetOptions(IReadOnlyList<string> args, string name)
    {
        var values = new List<string>();

        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal))
            {
                values.Add(args[i + 1]);
            }
        }

        return values;
    }

    /// <summary>
    /// Refuses, before anything is done with any of them, the arguments a command does not take: an unknown option, a
    /// word that belongs to no option, an option given twice and an option without its value. Every command asks this
    /// first: an argument that is skipped changes which database a command works on, or turns a quality gate off.
    /// </summary>
    /// <param name="args">The arguments that follow the command.</param>
    /// <param name="valueOptions">The options that are followed by a value.</param>
    /// <param name="flags">The options that stand alone.</param>
    /// <param name="repeatable">The options of <paramref name="valueOptions"/> that may be given more than once.</param>
    /// <exception cref="CliArgumentException">
    /// An argument is refused. The message names an option and never repeats a value: a value can be a connection string.
    /// </exception>
    public static void RequireKnown(IReadOnlyList<string> args, string[] valueOptions, string[] flags, string[]? repeatable = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Count; i++)
        {
            var separator = args[i].IndexOf('=', StringComparison.Ordinal);
            var name = separator < 0 ? args[i] : args[i][..separator];
            var takesValue = valueOptions.Contains(name, StringComparer.Ordinal);

            if (!takesValue && !flags.Contains(name, StringComparer.Ordinal))
            {
                throw new CliArgumentException(DescribeUnknown(args, i, name, valueOptions, flags));
            }

            if (!seen.Add(name) && repeatable?.Contains(name, StringComparer.Ordinal) != true)
            {
                throw new CliArgumentException($"'{name}' is given more than once.");
            }

            if (separator >= 0)
            {
                throw new CliArgumentException(takesValue
                    ? $"Write '{name} <value>'; the '{name}=value' form is not read."
                    : $"{name} takes no value.");
            }

            if (!takesValue)
            {
                continue;
            }

            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new CliArgumentException($"{name} needs a value.");
            }

            i++;
        }
    }

    /// <summary>
    /// Returns whether a value is short and plain enough to repeat in a message. A connection string is neither, and one
    /// given where a name belongs must not be printed.
    /// </summary>
    public static bool IsPlainName(string value) =>
        value.Length is > 0 and <= 64 && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string DescribeUnknown(IReadOnlyList<string> args, int index, string name, string[] valueOptions, string[] flags)
    {
        // Only what has the shape of a long option is repeated. Anything else can be a value, or the rest of one that a
        // shell split at a space.
        if (name.Length > 2 && name.StartsWith("--", StringComparison.Ordinal) &&
            name.Skip(2).All(static c => char.IsAsciiLetter(c) || c == '-'))
        {
            return $"Unknown option '{name}' for this command. Run 'tracon --help' for usage.";
        }

        if (string.Equals(name, "status", StringComparison.Ordinal) && valueOptions.Contains("--provider", StringComparer.Ordinal))
        {
            return "'status' goes right after 'migrate': tracon migrate status --provider ...";
        }

        if (index > 0 && flags.Contains(args[index - 1], StringComparer.Ordinal))
        {
            return $"{args[index - 1]} takes no value.";
        }

        return $"Argument {index + 1} after the command belongs to no option, so it is not shown. " +
            "Quote a value that holds spaces.";
    }

    /// <summary>Returns whether a bare flag (no value) is present.</summary>
    public static bool HasFlag(IReadOnlyList<string> args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.Ordinal));

    /// <summary>
    /// Returns <paramref name="name"/>'s value, falling back to <paramref name="environmentVariable"/>
    /// when the flag is absent. Throws <see cref="CliArgumentException"/> when neither is set.
    /// </summary>
    /// <remarks>
    /// A secret (connection string, token) is read ONLY from a command line
    /// argument or an environment variable - never from a configuration file.
    /// </remarks>
    public static string RequireOption(IReadOnlyList<string> args, string name, string? environmentVariable = null)
    {
        var value = GetOption(args, name);
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (environmentVariable is not null)
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrEmpty(fromEnvironment))
            {
                return fromEnvironment;
            }
        }

        var suffix = environmentVariable is null ? "." : $", or set the {environmentVariable} environment variable.";
        throw new CliArgumentException($"Missing required option '{name}'{suffix}");
    }
}
