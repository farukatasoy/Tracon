using System.ComponentModel;

namespace Tracon.Api;

/// <summary>
/// A scoped dependency: a new instance for every tool call, standing in for the repository or
/// <c>DbContext</c> a real application would inject.
/// </summary>
internal sealed class OrderLedger
{
    /// <summary>Gets the identity of this instance; two calls that report different identities got different ledgers.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Looks an order up on this ledger.</summary>
    /// <param name="orderId">The order number.</param>
    /// <returns>A sentence that names the order and this ledger.</returns>
    public string Describe(string orderId) => $"{orderId} is booked on ledger {Id:N}.";
}

/// <summary>
/// An instance-method tool. The class takes its dependency in the constructor, and every call builds a new
/// <see cref="OrderLedgerTools"/> inside a dependency-injection scope of its own, so <c>ledger</c> is the call's
/// own <see cref="OrderLedger"/> and is released when the call ends.
/// </summary>
/// <remarks>
/// <c>AddGeneratedTools()</c> registers it like a static tool. The class is not registered in the container: the
/// generated code builds it from its single public constructor, taking <see cref="OrderLedger"/> from the same scope.
/// </remarks>
/// <param name="ledger">The ledger of this call.</param>
internal sealed class OrderLedgerTools(OrderLedger ledger)
{
    /// <summary>The name of the tool.</summary>
    public const string ToolName = "lookup_order_ledger";

    /// <summary>Looks an order up on the ledger of this call.</summary>
    /// <param name="orderId">The order number.</param>
    /// <returns>A sentence that names the order and the ledger that answered.</returns>
    [TraconTool(ToolName, "Looks an order up on the ledger of this call.")]
    public string LookupOrderLedger([Description("The order number.")] string orderId) => ledger.Describe(orderId);
}
