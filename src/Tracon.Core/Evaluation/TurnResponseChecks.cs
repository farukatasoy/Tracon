using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// The <c>toolCalled</c>, <c>toolCallsPresent</c> and <c>hasImageContent</c> checks over the response of the
/// turn an item judges (<see cref="EvalTurnResponse"/>).
/// </summary>
/// <remarks>
/// MAF's checks of the same names read the item's whole conversation, which for a later turn holds every
/// earlier turn. On a single-turn item the conversation is the response, so each check here answers exactly
/// what MAF's answers: the same result, the same reason and the same check name.
/// </remarks>
internal static class TurnResponseChecks
{
    /// <summary>The tools <paramref name="toolNames"/> were called: all of them, or any of them.</summary>
    /// <param name="mode">Whether every name or one name is enough.</param>
    /// <param name="toolNames">The tool names, compared without regard to letter case.</param>
    public static EvalCheck ToolCalled(ToolCalledMode mode, string[] toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);

        return item =>
        {
            var called = CalledTools(item);

            if (mode == ToolCalledMode.Any)
            {
                var found = toolNames.Where(called.Contains).ToList();

                return new EvalCheckResult(
                    found.Count > 0,
                    found.Count > 0
                        ? "Called: " + string.Join(", ", found)
                        : "None of expected tools called: " + string.Join(", ", toolNames),
                    "tool_called_check");
            }

            var missing = toolNames.Where(name => !called.Contains(name)).ToList();

            return new EvalCheckResult(
                missing.Count == 0,
                missing.Count == 0
                    ? "All tools called: " + string.Join(", ", toolNames)
                    : "Missing tool calls: " + string.Join(", ", missing),
                "tool_called_check");
        };
    }

    /// <summary>At least one tool was called.</summary>
    public static EvalCheck ToolCallsPresent()
        => static item =>
        {
            var called = CalledTools(item);

            return new EvalCheckResult(
                called.Count > 0,
                called.Count > 0 ? "Tools called: " + string.Join(", ", called) : "No tool calls found in conversation",
                "tool_calls_present");
        };

    /// <summary>The response holds at least one image.</summary>
    public static EvalCheck HasImageContent()
        => static item =>
        {
            var hasImage = EvalTurnResponse.Of(item).Any(static message => message.Contents.Any(static content =>
                content switch
                {
                    DataContent data => data.HasTopLevelMediaType("image"),
                    UriContent uri => uri.HasTopLevelMediaType("image"),
                    _ => false,
                }));

            return new EvalCheckResult(
                hasImage,
                hasImage ? "Conversation contains image content" : "No image content found in conversation",
                "has_image_content");
        };

    // MAF's set, built the same way: the names keep the order they were first seen in.
    private static HashSet<string> CalledTools(EvalItem item)
    {
        var called = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var message in EvalTurnResponse.Of(item))
        {
            foreach (var content in message.Contents)
            {
                if (content is FunctionCallContent call)
                {
                    called.Add(call.Name);
                }
            }
        }

        return called;
    }
}
