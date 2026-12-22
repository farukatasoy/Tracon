using System.Globalization;
using Microsoft.Extensions.AI;

namespace Tracon.Api;

/// <summary>
/// A server-side tool whose result is the new shared state of an AG-UI front end: the number of items in its cart
/// (<c>Tracon:Demo:AGUIState</c>).
/// </summary>
internal static class CartTool
{
    /// <summary>The tool name an agent definition lists in <c>ToolNames</c>.</summary>
    public const string Name = "set_cart";

    /// <summary>Builds the tool.</summary>
    /// <returns>The tool.</returns>
    public static AIFunction Create()
        => AIFunctionFactory.Create(
            (int quantity) => string.Create(CultureInfo.InvariantCulture, $$"""{"cart":{{quantity}}}"""),
            Name,
            "Sets the number of items in the shopping cart and returns the new cart.");
}
