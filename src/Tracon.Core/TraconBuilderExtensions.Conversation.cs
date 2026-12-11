using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tracon;

public static partial class TraconBuilderExtensions
{
    /// <summary>Registers the <c>end_conversation</c> tool, with which an agent ends the conversation it is having.</summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    /// <returns>The chain, for further configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// The tool takes effect for an agent that lists <c>end_conversation</c> in its <c>ToolNames</c>; registering it opens
    /// nothing by itself. It works the same way on every channel. When the answer that carries the call has already said
    /// goodbye, the call ends the model's turn and the model is not asked again; when it has said nothing yet, the tool's
    /// result asks the model for a short goodbye. The call and its result are part of the run, so a chat client that reads
    /// the stream (an AG-UI front end, for example) sees that the agent ended the conversation and can close it.
    /// </para>
    /// <para>
    /// In a voice conversation of <c>UseVoiceConversation()</c> the call also closes the connection, after the answer has
    /// been spoken. <c>UseVoiceConversation()</c> registers the tool itself; calling this method as well, in any order or
    /// more than once, registers it once. A host that registers its own tool named <c>end_conversation</c> does not call
    /// this method: two tools with one name stop the host at start-up.
    /// </para>
    /// <example>
    /// <code>
    /// builder.AddTracon()
    ///        .AddEndConversationTool()
    ///        .AddAgent(new AgentDefinition
    ///        {
    ///            Name = "tutor",
    ///            Instructions = "When the lesson is done, say a short goodbye first, then call end_conversation.",
    ///            Model = new ModelBinding { Provider = "openai", Model = "your-model" },
    ///            ToolNames = ["end_conversation"],
    ///        });
    /// </code>
    /// </example>
    /// </remarks>
    public static ITraconBuilder AddEndConversationTool(this ITraconBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var services = builder.Services;

        // The registry stands for the tool: it is registered only here, so its presence means the tool is registered too.
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(VoiceConversationEndRegistry)))
        {
            return builder;
        }

        services.TryAddSingleton<VoiceConversationEndRegistry>();

        // The tool is built with the registry at setup time: the tool's own service provider is empty at call time.
        return builder.AddTool(static provider => new EndConversationTool(provider.GetRequiredService<VoiceConversationEndRegistry>()));
    }
}
