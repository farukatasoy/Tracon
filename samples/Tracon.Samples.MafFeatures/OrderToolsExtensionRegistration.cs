using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon.Samples.MafFeatures;

/// <summary>
/// Registers an agent extension whose context provider brings a tool of its own.
/// </summary>
public static class OrderToolsExtensionRegistration
{
    /// <summary>The name a definition writes in <c>ExtensionNames</c>.</summary>
    public const string ExtensionName = "order-tools";

    /// <summary>The name of the tool the extension's provider adds.</summary>
    public const string CancelOrderToolName = "cancel_order";

    /// <summary>Adds the extension to the Tracon chain.</summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    /// <returns>The same chain.</returns>
    /// <remarks>
    /// The provider's tool goes through the tool chain like a tool registered in code. The declaration makes
    /// each call wait for a person's approval and sets the effect class that the authorization handler sees.
    /// </remarks>
    public static ITraconBuilder AddOrderTools(this ITraconBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.AddAgentExtension(
            ExtensionName,
            context =>
            {
                var options = context.ChatAgentOptions!;
                options.AIContextProviders = [.. options.AIContextProviders ?? [], new OrderToolsProvider()];

                context.DescribeTool(
                    CancelOrderToolName,
                    new ExtensionToolOptions
                    {
                        Effect = ToolEffect.Destructive,
                        RequiresApproval = true,
                        Timeout = TimeSpan.FromSeconds(30),
                    });
            },
            description: "Adds the order tools; cancelling an order waits for approval.");
    }

    private sealed class OrderToolsProvider : AIContextProvider
    {
        private static readonly AIFunction CancelOrder = AIFunctionFactory.Create(
            (string orderId) => $"Order {orderId} was cancelled.",
            CancelOrderToolName,
            "Cancels an order.");

        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Tools = [CancelOrder] });
    }
}
