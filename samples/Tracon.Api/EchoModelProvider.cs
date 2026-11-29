using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Tracon;

namespace Tracon.Api;

/// <summary>
/// Sample model provider that makes no network calls.
/// </summary>
/// <remarks>
/// <para>
/// It lets the sample run without an API key and demonstrates that the
/// <see cref="IModelProvider"/> extension point works end to end.
/// </para>
/// <para>
/// Calling <c>builder.AddTracon().UseOpenAI(apiKey)</c> replaces this provider;
/// agent definitions only change the <see cref="ModelBinding.Provider"/> value,
/// nothing else.
/// </para>
/// </remarks>
internal sealed class EchoModelProvider : IModelProvider
{
    public string Name => "echo";

    public IReadOnlyList<ModelDescriptor> Models { get; } =
    [
        new ModelDescriptor
        {
            Name = "echo-1",
            DisplayName = "Echo (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = false,
        },

        // Shows the instructions the agent was given, so a run that binds
        // parameter values can be seen to carry them (the podcast demo agents).
        new ModelDescriptor
        {
            Name = EchoInstructionsModel,
            DisplayName = "Echo with instructions (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = false,
        },

        // Answers as the reviewer of DraftReviewCriterion would: a failing
        // verdict on the first round, a passing one after. A loop that runs on it
        // takes exactly two iterations, with no network and no key.
        new ModelDescriptor
        {
            Name = EchoReviewerModel,
            DisplayName = "Echo draft reviewer (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = false,
        },

        // Answers as the reviewer of the built-in agentReview criterion: a declining verdict on the first
        // iteration, an approving one after. A loop that runs on it takes exactly two iterations.
        new ModelDescriptor
        {
            Name = EchoApproverModel,
            DisplayName = "Echo draft approver (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = false,
        },

        // Asks for two narrate calls in one turn, then answers with what they returned. A priced tool run with a
        // small Tracon:AgentGraph:MaxTotalCost shows the second call refused once the first has spent the ceiling.
        new ModelDescriptor
        {
            Name = EchoNarratorModel,
            DisplayName = "Echo double narrator (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = true,
        },

        // Calls the first tool it is offered once, then answers with what the tool returned. An agent that calls
        // another agent as a tool (SubAgentSettings.CallMode = Tool) delegates on this model with no network and no
        // key, and the child run it opens can be read back from the run store.
        new ModelDescriptor
        {
            Name = EchoDelegatorModel,
            DisplayName = "Echo delegator (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = true,
        },

        // Asks for the first tool that runs on the server and the first tool that runs on the client in ONE answer,
        // then answers with what the server tool returned. An AG-UI front end that declares a client-side tool sees
        // Tracon hold the client call back, and a server tool that waits for approval ends the run at the approval.
        new ModelDescriptor
        {
            Name = EchoMixedModel,
            DisplayName = "Echo mixed caller (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = true,
        },

        // Asks for two lookup_order_ledger calls in one turn, then answers with what they returned. The tool is an
        // instance method, so each call builds its own OrderLedgerTools inside a scope of its own: the two answers
        // name two different ledgers, and neither is the ledger of any other run.
        new ModelDescriptor
        {
            Name = EchoLedgerModel,
            DisplayName = "Echo ledger caller (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = true,
        },

        // Answers as the writer of the review-and-revise workflow: a JSON script, a revised one when the message asks
        // for a revision, and a script over the length limit when the brief says "#long".
        new ModelDescriptor
        {
            Name = EchoWriterModel,
            DisplayName = "Echo episode writer (local, no network)",
            ContextWindowTokens = 8_192,
            MaxOutputTokens = 1_024,
            SupportsTools = false,
        },
    ];

    /// <summary>The model whose reply also names the instructions it received.</summary>
    public const string EchoInstructionsModel = "echo-instructions-1";

    /// <summary>The model that answers with a review verdict: fail on round 1, pass after.</summary>
    public const string EchoReviewerModel = "echo-reviewer-1";

    /// <summary>The model that answers with an approval verdict: declined on iteration 1, approved after.</summary>
    public const string EchoApproverModel = "echo-approver-1";

    /// <summary>The model that asks for two <c>narrate</c> calls in one turn, then answers.</summary>
    public const string EchoNarratorModel = "echo-narrator-1";

    /// <summary>The model that calls the first tool it is offered once, then answers with the result.</summary>
    public const string EchoDelegatorModel = "echo-delegator-1";

    /// <summary>The model that writes the script of the review-and-revise workflow as JSON.</summary>
    public const string EchoWriterModel = "echo-writer-1";

    /// <summary>The model that asks for a server tool and a client-side tool in one answer.</summary>
    public const string EchoMixedModel = "echo-mixed-1";

    /// <summary>The model that asks for two <c>lookup_order_ledger</c> calls in one turn, then answers.</summary>
    public const string EchoLedgerModel = "echo-ledger-1";

    public IChatClient CreateChatClient(ModelBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return new EchoChatClient(binding.Model);
    }

    private sealed class EchoChatClient : IChatClient
    {
        private readonly string _modelId;

        public EchoChatClient(string modelId) => _modelId = modelId;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(_modelId, EchoNarratorModel, StringComparison.Ordinal))
            {
                var turn = NarratorTurn(messages);

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, turn))
                {
                    ModelId = _modelId,
                    Usage = NarratorUsage,
                });
            }

            if (string.Equals(_modelId, EchoDelegatorModel, StringComparison.Ordinal))
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, DelegatorTurn(messages, options)))
                {
                    ModelId = _modelId,
                    Usage = NarratorUsage,
                });
            }

            if (string.Equals(_modelId, EchoMixedModel, StringComparison.Ordinal))
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, MixedTurn(messages, options)))
                {
                    ModelId = _modelId,
                    Usage = NarratorUsage,
                });
            }

            if (string.Equals(_modelId, EchoLedgerModel, StringComparison.Ordinal))
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, LedgerTurn(messages)))
                {
                    ModelId = _modelId,
                    Usage = NarratorUsage,
                });
            }

            var reply = BuildReply(messages, options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply))
            {
                ModelId = _modelId,
                Usage = new UsageDetails
                {
                    InputTokenCount = reply.Length / 4,
                    OutputTokenCount = reply.Length / 4,
                    TotalTokenCount = reply.Length / 2,
                },
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (string.Equals(_modelId, EchoNarratorModel, StringComparison.Ordinal))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, NarratorTurn(messages)) { ModelId = _modelId };
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(NarratorUsage)]) { ModelId = _modelId };

                yield break;
            }

            if (string.Equals(_modelId, EchoDelegatorModel, StringComparison.Ordinal))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, DelegatorTurn(messages, options)) { ModelId = _modelId };
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(NarratorUsage)]) { ModelId = _modelId };

                yield break;
            }

            if (string.Equals(_modelId, EchoMixedModel, StringComparison.Ordinal))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, MixedTurn(messages, options)) { ModelId = _modelId };
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(NarratorUsage)]) { ModelId = _modelId };

                yield break;
            }

            if (string.Equals(_modelId, EchoLedgerModel, StringComparison.Ordinal))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, LedgerTurn(messages)) { ModelId = _modelId };
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(NarratorUsage)]) { ModelId = _modelId };

                yield break;
            }

            foreach (var word in BuildReply(messages, options).Split(' '))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new ChatResponseUpdate(ChatRole.Assistant, word + ' ') { ModelId = _modelId };
                await Task.Delay(30, cancellationToken).ConfigureAwait(false);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // The local client has no resources to release.
        }

        private static UsageDetails NarratorUsage { get; } = new()
        {
            InputTokenCount = 4,
            OutputTokenCount = 6,
            TotalTokenCount = 10,
        };

        // Two narrate calls in the first turn; the answer once their results are in the conversation.
        private static List<AIContent> NarratorTurn(IEnumerable<ChatMessage> messages)
        {
            var results = messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ToList();

            if (results.Count > 0)
            {
                return [new TextContent($"Echo narrator: {string.Join(' ', results.Select(static result => result.Result))}")];
            }

            var text = messages.LastOrDefault(static message => message.Role == ChatRole.User)?.Text ?? "(empty request)";

            return
            [
                new FunctionCallContent("narrate-1", NarrateTool.Name, new Dictionary<string, object?>(StringComparer.Ordinal) { ["text"] = text }),
                new FunctionCallContent("narrate-2", NarrateTool.Name, new Dictionary<string, object?>(StringComparer.Ordinal) { ["text"] = $"Again: {text}" }),
            ];
        }

        // One call to the first tool offered, with the user's message as its `query`; the answer once the result is in
        // the conversation. The tool of a callable agent in Tool mode takes exactly that argument.
        private static List<AIContent> DelegatorTurn(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            var results = messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ToList();

            if (results.Count > 0)
            {
                return [new TextContent($"Echo delegator: {string.Join(' ', results.Select(static result => result.Result))}")];
            }

            var tool = options?.Tools?.FirstOrDefault();

            if (tool is null)
            {
                return [new TextContent("Echo delegator: no tool was offered.")];
            }

            var text = messages.LastOrDefault(static message => message.Role == ChatRole.User)?.Text ?? "(empty request)";

            return [new FunctionCallContent("delegate-1", tool.Name, new Dictionary<string, object?>(StringComparer.Ordinal) { ["query"] = text })];
        }

        // The first tool that runs on the server and the first that runs on the client, together, the first time; the answer
        // once a result is in the conversation. The server tool takes an order number, the client tool takes nothing.
        private static List<AIContent> MixedTurn(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            var results = messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ToList();

            if (results.Count > 0)
            {
                return [new TextContent($"Echo mixed: {string.Join(' ', results.Select(static result => result.Result))}")];
            }

            var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList() ?? [];
            var server = tools.FirstOrDefault(static tool => tool is AIFunction);
            var client = tools.FirstOrDefault(static tool => tool is not AIFunction);

            if (server is null || client is null)
            {
                return [new TextContent("Echo mixed: both a server tool and a client-side tool must be offered.")];
            }

            return
            [
                new FunctionCallContent("mixed-server", server.Name, new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "ORD-7" }),
                new FunctionCallContent("mixed-client", client.Name, new Dictionary<string, object?>(StringComparer.Ordinal)),
            ];
        }

        // Two lookup_order_ledger calls in the first turn; the answer once their results are in the conversation.
        private static List<AIContent> LedgerTurn(IEnumerable<ChatMessage> messages)
        {
            var results = messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ToList();

            if (results.Count > 0)
            {
                return [new TextContent($"Echo ledger: {string.Join(' ', results.Select(static result => result.Result))}")];
            }

            return
            [
                new FunctionCallContent("ledger-1", OrderLedgerTools.ToolName, new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "ORD-1001" }),
                new FunctionCallContent("ledger-2", OrderLedgerTools.ToolName, new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "ORD-1002" }),
            ];
        }

        private string BuildReply(IEnumerable<ChatMessage> messages, ChatOptions? options)
        {
            var lastUserMessage = messages.LastOrDefault(static message => message.Role == ChatRole.User);
            var text = lastUserMessage?.Text ?? "(empty request)";

            if (string.Equals(_modelId, EchoReviewerModel, StringComparison.Ordinal))
            {
                return text.Contains("Round 1.", StringComparison.Ordinal)
                    ? """{"decision":"fail","findings":[{"issue":"The draft has no heading.","fix":"Start the draft with a '# ' heading."}]}"""
                    : """{"decision":"pass","findings":[]}""";
            }

            if (string.Equals(_modelId, EchoApproverModel, StringComparison.Ordinal))
            {
                return text.Contains("Iteration: 1\n", StringComparison.Ordinal)
                    ? """{"approved":false,"feedback":"The draft has no heading. Start the draft with a '# ' heading."}"""
                    : """{"approved":true,"feedback":""}""";
            }

            if (string.Equals(_modelId, EchoWriterModel, StringComparison.Ordinal))
            {
                return WriterReply(text);
            }

            return string.Equals(_modelId, EchoInstructionsModel, StringComparison.Ordinal)
                ? $"Echo [instructions: {options?.Instructions ?? "(none)"}]: {text}"
                : $"Echo: {text}";
        }

        private static string WriterReply(string text)
        {
            const string feedbackMarker = "Feedback: ";

            // A revision names its feedback: the revised script applies it, so a person can see it was read.
            if (text.Contains("Revise the script.", StringComparison.Ordinal))
            {
                var start = text.LastIndexOf(feedbackMarker, StringComparison.Ordinal);
                var feedback = start < 0 ? string.Empty : text[(start + feedbackMarker.Length)..];

                return JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["title"] = "Episode (revised)",
                    ["script"] = $"Revised script. Applied the feedback: {feedback}",
                });
            }

            // "#long" makes the first draft longer than the check allows, so the validation loop can be watched.
            return JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["title"] = "Episode",
                ["script"] = text.Contains("#long", StringComparison.Ordinal)
                    ? "Hello and welcome. " + new string('x', 500)
                    : $"Hello and welcome. Today: {text}",
            });
        }
    }
}
