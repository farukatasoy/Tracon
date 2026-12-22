using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// What Tracon reads of a hosted tool search (<see cref="HostedToolKind.ToolSearch"/>): which function
/// tools it keeps out of the model request and under what namespace.
/// </summary>
// MEAI001: HostedToolSearchTool is "for evaluation purposes only". Tracon names the type only in this
// file, so a Microsoft.Extensions.AI change to it shows here, and no Tracon public signature carries it:
// a host builds the tool in its own AddHostedTool factory and suppresses the diagnostic there.
#pragma warning disable MEAI001
internal static class ToolSearchTools
{
    /// <summary>The name of the type the factory of a tool search returns, for an error message.</summary>
    public const string TypeName = nameof(HostedToolSearchTool);

    /// <summary>Gets whether <paramref name="tool"/> is a hosted tool search.</summary>
    /// <param name="tool">The tool.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    public static bool IsToolSearch(AITool tool) => tool is HostedToolSearchTool;

    /// <summary>Gets the names a tool search defers by name.</summary>
    /// <param name="tool">The tool.</param>
    /// <returns>
    /// The names, or <see langword="null"/> when <paramref name="tool"/> is no tool search or it defers
    /// every function tool of a request.
    /// </returns>
    public static IList<string>? DeferredNames(AITool tool) => (tool as HostedToolSearchTool)?.DeferredTools;

    /// <summary>Appends what a tool search puts on the wire to a description, for a cache key.</summary>
    /// <param name="text">The description being built.</param>
    /// <param name="tool">The tool; nothing is appended when it is no tool search.</param>
    public static void Describe(StringBuilder text, AITool tool)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (tool is not HostedToolSearchTool search)
        {
            return;
        }

        // A list that defers nothing and no list (defer everything) must not look alike, and free text is
        // written with its length, so no value can read as the start of the next one.
        text.Append(";deferred=");

        if (search.DeferredTools is { } deferred)
        {
            text.Append(deferred.Count.ToString(CultureInfo.InvariantCulture));

            foreach (var name in deferred)
            {
                AppendText(text, name);
            }
        }
        else
        {
            text.Append('*');
        }

        text.Append(";namespace=");
        AppendText(text, search.Namespace);
        text.Append(";namespace-description=");
        AppendText(text, search.NamespaceDescription);
    }

    private static void AppendText(StringBuilder text, string? value)
    {
        if (value is null)
        {
            text.Append('-');
            return;
        }

        text.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }
}
#pragma warning restore MEAI001
