using System.Collections.Concurrent;

namespace Tracon.Testing.Internal;

/// <summary>An ordered response queue for a model, and the fallback used once it is drained.</summary>
/// <remarks>
/// The queue is consumed <strong>once</strong>: each call pops the next step in
/// line. Once the queue is empty, every call returns the fallback — it never
/// reads from the queue again. This is a lasting, predictable behavior for the
/// provider's lifetime, unlike the real provider fakes (RoutingModelProvider,
/// ScriptedModelProvider) that try to infer "which tool was already called" by
/// scanning message history — here the state lives in the provider ITSELF.
/// <para>
/// One provider serves every run of a host, and runs call the model at the same moment (the job worker runs several
/// jobs at once), so the queue is a concurrent one: each step goes to exactly one call.
/// </para>
/// </remarks>
internal sealed class FakeModelScript
{
    private readonly ConcurrentQueue<FakeStep> _queue = new();

    /// <summary>Text produced once the queue is drained. Defaults to a fixed response.</summary>
    public string FallbackText { get; set; } = "fake response";

    /// <summary>The kind of response produced once the queue is drained.</summary>
    public FakeFallbackKind Fallback { get; set; } = FakeFallbackKind.StaticText;

    /// <summary>Prefix prepended to the text for <see cref="FakeFallbackKind.EchoLastToolResult"/>.</summary>
    public string FallbackPrefix { get; set; } = string.Empty;

    /// <summary>Token usage reported alongside the fallback response. Empty in most scenarios.</summary>
    public FakeUsage? FallbackUsage { get; set; }

    /// <summary>Enqueues a step.</summary>
    public void Enqueue(FakeStep step) => _queue.Enqueue(step);

    /// <summary>Pops the next step; <see langword="null"/> if the queue is empty.</summary>
    public FakeStep? Dequeue() => _queue.TryDequeue(out var step) ? step : null;
}

/// <summary>The kind of response produced once the queue is drained.</summary>
internal enum FakeFallbackKind
{
    /// <summary><see cref="FakeModelScript.FallbackText"/> is returned as-is.</summary>
    StaticText,

    /// <summary>The last incoming user message is echoed.</summary>
    EchoUserMessage,

    /// <summary>The last tool result in history is returned (with <see cref="FakeModelScript.FallbackPrefix"/> if set).</summary>
    EchoLastToolResult,
}

/// <summary>A single step in the queue: plain text, one tool call, or several tool calls at once.</summary>
internal sealed record FakeStep
{
    public string? Text { get; init; }

    public string? ToolName { get; init; }

    public object? ToolArguments { get; init; }

    /// <summary>
    /// Several tool calls returned together in the SAME turn. Unlike
    /// <see cref="ToolName"/>/<see cref="ToolArguments"/> (one call per
    /// dequeued step), this is the only way a fake turn can produce more than
    /// one <c>FunctionCallContent</c> at once — the shape a real concurrent
    /// tool-call loop (<c>FunctionInvokingChatClient.AllowConcurrentInvocation</c>) needs.
    /// </summary>
    public IReadOnlyList<(string ToolName, object? Arguments)>? ToolCalls { get; init; }

    /// <summary>
    /// Token usage reported as soon as this step is returned, whether the step answers with text or asks for tools.
    /// Empty in most steps.
    /// </summary>
    public FakeUsage? Usage { get; init; }
}

/// <summary>Token usage reported alongside a step.</summary>
internal sealed record FakeUsage(int InputTokens, int OutputTokens);
