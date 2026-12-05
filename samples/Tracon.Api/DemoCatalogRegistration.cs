using System.Text.Json;
using CommunityToolkit.VectorData.PgVector;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation.Quality;
using Microsoft.Extensions.VectorData;
using OpenAI;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Tracon;

namespace Tracon.Api;

internal static partial class DemoCatalogRegistration
{
    public static void AddDemoCatalog(
        ITraconBuilder tracon,
        ModelBinding model,
        bool openAiEnabled,
        WebApplicationBuilder builder)
    {
        AddDemoAgents(tracon, model, openAiEnabled, builder);
        AddDemoWorkflows(tracon, model, openAiEnabled, builder);
    }

    private static void AddDemoAgents(
        ITraconBuilder tracon,
        ModelBinding model,
        bool openAiEnabled,
        WebApplicationBuilder builder)
    {
        _ = (openAiEnabled, builder);
        tracon
            // A declarative agent in code. Appears in the catalog with the "code"
            // source and takes precedence over a database definition with the same name.
            .AddAgent(new AgentDefinition
            {
                Name = "support",
                DisplayName = "Support Assistant",
                Description = "Answers order and shipping questions.",
                Instructions = "You are a support assistant. Answer briefly and clearly. " +
                               "Always use a tool for order questions. Use read_shopping_cart " +
                               "when asked about the customer's current cart. Use " +
                               "estimate_shipping_cost when asked for a shipping estimate.",
                Model = model,
                // cancel_order requires approval: when the model tries to call it, the
                // run pauses and an approval card appears in the UI. read_shopping_cart
                // is a client-side tool: the server never runs it, and the
                // model's call comes back to the caller as a pending FunctionCallContent.
                // estimate_shipping_cost takes an OBJECT parameter -
                // the model sends a nested JSON argument, not a scalar.
                ToolNames = ["get_order_status", "list_recent_orders", "cancel_order", "read_shopping_cart", "estimate_shipping_cost", "mark_preview_ready"],
            })

            // A harness-configured agent: context compaction and todo tracking are on.
            // File access is deliberately absent from HarnessSettings; in MAF it only
            // activates when a value is assigned, and Tracon never assigns one.
            .AddAgent(new AgentDefinition
            {
                Name = "researcher",
                DisplayName = "Researcher",
                Description = "Reviews order records and summarizes findings.",
                Instructions = "You are a researcher. Proceed step by step and summarize your findings.",
                Model = model,
                ToolNames = ["get_order_status"],
                Harness = new HarnessSettings
                {
                    MaxContextWindowTokens = 32_000,
                    MaximumIterationsPerRequest = 8,
                    DisableWebSearch = true,
                    DisableFileMemory = true,
                },
            })

            // Asks for a server tool and the client-side tool in ONE answer. Over AG-UI the client call is held back and the
            // stream says so with a CUSTOM `tracon.client_call_withheld` event; `get_order_status` carries no approval flag, so a
            // policy (Tracon:Demo:ToolApprovalPolicy=get_order_status=Required) is what makes the run wait.
            .AddAgent(new AgentDefinition
            {
                Name = "mixed-support",
                DisplayName = "Mixed Caller (held-back client call demo)",
                Description = "Asks for a server tool and a client-side tool in one answer.",
                Instructions = "Look the order up and read the cart.",
                Model = new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoMixedModel },
                ToolNames = ["get_order_status", "read_shopping_cart"],
            })

            // Asks for two priced `narrate` calls in one turn. With a small
            // Tracon:AgentGraph:MaxTotalCost the second call does not start.
            .AddAgent(new AgentDefinition
            {
                Name = "double-narrator",
                DisplayName = "Double Narrator (budget gate demo)",
                Description = "Asks for two narrate calls in one turn; a spent budget refuses the second.",
                Instructions = "Narrate the text twice.",
                Model = new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoNarratorModel },
                ToolNames = [NarrateTool.Name],
            })

            // Asks for two lookup_order_ledger calls in one turn. The tool is an instance method (OrderLedgerTools), so each call
            // builds its own tool object inside a scope of its own: the two answers name two different ledgers.
            .AddAgent(new AgentDefinition
            {
                Name = "ledger-caller",
                DisplayName = "Ledger Caller (instance tool demo)",
                Description = "Asks for two ledger lookups in one turn; each is answered by a ledger of its own.",
                Instructions = "Look both orders up on the ledger.",
                Model = new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoLedgerModel },
                ToolNames = [OrderLedgerTools.ToolName],
            })

            // A factory agent that declares its model. The factory builds the agent, so it owns the
            // instructions and the tools; Tracon builds the chat client for the declared model and hands it over as
            // context.ChatClient. That client carries the tenant's own provider key and egress policy, and the declared
            // model is the model of the run record, so the run is priced and a cost quota applies. The tool is the one
            // registered above with tracon.AddTool(provider => ...), taken from the tool registry so its approval,
            // timeout and usage report still apply.
            //
            //   POST /tracon/api/agents/factory-narrator/run  {"message":"Narrate this sentence."}
            //   GET  /tracon/api/runs/{id}         -> modelId is the declared model, cost is filled
            //   GET  /tracon/api/runs/{id}/tools   -> the narrate call
            .AddAgent(
                "factory-narrator",
                openAiEnabled ? model : new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoNarratorModel },
                context => context.ChatClient.AsAIAgent(new ChatClientAgentOptions
                {
                    Name = context.AgentName,
                    ChatOptions = new ChatOptions
                    {
                        Instructions = "Narrate the text the user sends with the narrate tool, then confirm in one sentence.",
                        Tools = [context.Services.GetRequiredService<IToolRegistry>().TryGet(NarrateTool.Name, out var narrate)
                            ? narrate
                            : throw new InvalidOperationException("The narrate tool is not registered.")],
                    },
                }),
                description: "A factory agent that declares its model and calls the narrate tool.")

            // Agent-calls-agent. The router itself does not use a tool; it hands the
            // work off to the specialist agent. Each hand-off produces a SEPARATE
            // `runs` row and appears as a tree in the UI's run detail view.
            //
            // Limits come from the Tracon:AgentGraph section (default: depth 3,
            // 200,000 tokens per tree, 25 sub-runs) and are shared across the whole
            // tree through a SINGLE budget object.
            //
            // "support" was chosen DELIBERATELY as the sub-agent, not "researcher":
            // the researcher uses a harness, and the harness defect (tool calls do not
            // connect) would also hit the sub-run. Working
            // samples come before samples that explain the architecture.
            .AddAgent(new AgentDefinition
            {
                Name = "router",
                DisplayName = "Router",
                Description = "Hands off an incoming request to the right specialist agent.",
                Instructions = "You are a router. Hand off order questions to the 'support' agent, " +
                               "wait for its result, and summarize it for the user. Do not call tools yourself.",
                Model = model,
                CallableAgents = ["support"],
            })

            // Two links for the Sequential chain. Neither uses a tool: the proof of
            // the chain is that each link sees the OUTPUT of the previous one, and a
            // tool call would blur that proof.
            .AddAgent(new AgentDefinition
            {
                Name = "summarizer",
                DisplayName = "Summarizer",
                Description = "Summarizes incoming text in three bullet points.",
                Instructions = "Summarize the incoming text in at most three short bullet points. Do not add commentary.",
                Model = model,
            })
            .AddAgent(new AgentDefinition
            {
                Name = "translator",
                DisplayName = "Translator",
                Description = "Translates incoming text into English.",
                Instructions = "Translate the incoming text into English. Return only the translated text.",
                Model = model,
            })

            // Structured response validation. Tracon:StructuredResponse:Enabled
            // is on below, so a response that is not a valid JSON document fails the run
            // with RunErrorClass.StructuredResponseInvalid instead of closing successfully.
            .AddAgent(new AgentDefinition
            {
                Name = "order-summary",
                DisplayName = "Order Summary (structured output demo)",
                Description = "Summarizes an order as a JSON document.",
                Instructions = "Reply with ONLY a JSON object of the shape " +
                               "{\"orderId\": string, \"summary\": string}. No prose, no markdown fences.",
                Model = model with
                {
                    ResponseFormat = new AgentResponseFormat { Kind = AgentResponseFormatKind.Json },
                },
                ToolNames = ["get_order_status"],
            })

            // Response caching and concurrent tool calls. The
            // SECOND identical run never reaches the model (usage is zero, no 'chat'
            // span) but the cached FunctionCallContent still runs get_order_status
            // again - a cache hit is not a shortcut around the tool loop.
            .AddAgent(new AgentDefinition
            {
                Name = "cached-support",
                DisplayName = "Cached Support (demo)",
                Description = "Same as 'support', with response caching and concurrent tool calls turned on.",
                Instructions = "You are a support assistant. Answer briefly and clearly. " +
                               "Always use a tool for order questions.",
                Model = model with
                {
                    ResponseCache = new ResponseCacheSettings { Enabled = true, Lifetime = TimeSpan.FromMinutes(10) },
                    ToolLoop = new ToolLoopSettings { AllowConcurrentToolCalls = true },
                },
                ToolNames = ["get_order_status", "list_recent_orders"],
            });

        // A loop stop criterion created from the application's services.
        // The factory takes the agent catalog: it runs on the first compilation of an
        // agent that names the kind, never at setup, where the catalog is still being
        // built. The console lists the kind with this description (GET
        // /api/loop-criteria), and an operator can put it into any agent's loop.
        // "reviewed-writer" below uses it; with no OpenAI key both agents run on the
        // local echo provider, whose reviewer fails round 1 and passes round 2.
        // "reviewed-writer-builtin" does the same job with the built-in agentReview
        // kind: the loop names a reviewer agent and nothing else.
#pragma warning disable MAAI001 // The loop types are "for evaluation purposes only".
        tracon.AddLoopEvaluator(
            DraftReviewCriterion.Kind,
            static services => new DraftReviewCriterion(services.GetRequiredService<IAgentCatalog>()),
            "The draft-reviewer agent approves the draft. A word count and a heading check are computed in code first.");
#pragma warning restore MAAI001

        // An agent extension: code the host registers once and a definition
        // selects by name. The console lists it in the agent editor (GET
        // /api/agent-extensions), and "house-style-demo" below names it. The agent keeps
        // the model ring, the tenant's provider credential, egress and cost, because it
        // still goes through the definition compiler.
        tracon.AddAgentExtension<HouseStyleExtension>();

        // An agent extension with a chat client ring: the ring sits inside the
        // tool-call loop and logs every model call of "house-style-demo" below.
        tracon.AddAgentExtension<ModelCallLoggingExtension>();

        tracon
            .AddAgent(new AgentDefinition
            {
                Name = DraftReviewCriterion.ReviewerAgent,
                DisplayName = "Draft Reviewer",
                Description = "Reviews a draft and answers with a JSON verdict.",
                Instructions = "Review the draft after the '---' line. The lines before it carry checks computed in code. " +
                               "Answer ONLY with a JSON object: {\"decision\": \"pass\" or \"fail\", " +
                               "\"findings\": [{\"issue\": string, \"fix\": string}]}. Pass a draft that starts with a " +
                               "'# ' heading and answers the request; list one finding per problem otherwise.",
                Model = openAiEnabled
                    ? model with
                    {
                        ResponseFormat = new AgentResponseFormat
                        {
                            Kind = AgentResponseFormatKind.JsonSchema,
                            SchemaName = "review_verdict",
                            Schema = JsonDocument.Parse(
                                """
                                {
                                  "type": "object",
                                  "properties": {
                                    "decision": { "type": "string", "enum": ["pass", "fail"] },
                                    "findings": {
                                      "type": "array",
                                      "items": {
                                        "type": "object",
                                        "properties": { "issue": { "type": "string" }, "fix": { "type": "string" } },
                                        "required": ["issue", "fix"],
                                        "additionalProperties": false
                                      }
                                    }
                                  },
                                  "required": ["decision", "findings"],
                                  "additionalProperties": false
                                }
                                """).RootElement.Clone(),
                        },
                    }
                    : new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoReviewerModel },
            })
            .AddAgent(new AgentDefinition
            {
                // The reviewer of the built-in agentReview kind. The criterion reads one shape, a JSON object
                // with a boolean "approved" and a string "feedback", so the reviewer's OWN definition carries it as its
                // response format. "draft-reviewer" above answers another shape for the criterion written in code; one
                // agent that served both would have to carry both, so this one stands apart.
                Name = "draft-approver",
                DisplayName = "Draft Approver",
                Description = "Approves or declines a draft and answers with a JSON verdict. The built-in agentReview criterion reads it.",
                Instructions = "You receive a request and a draft. Approve the draft when it starts with a '# ' heading " +
                               "and answers the request. Otherwise decline it and say in 'feedback' what to change. " +
                               "Answer ONLY with a JSON object: {\"approved\": true or false, \"feedback\": string}.",
                Model = openAiEnabled
                    ? model with
                    {
                        ResponseFormat = new AgentResponseFormat
                        {
                            Kind = AgentResponseFormatKind.JsonSchema,
                            SchemaName = "approval_verdict",
                            Schema = JsonDocument.Parse(
                                """
                                {
                                  "type": "object",
                                  "properties": {
                                    "approved": { "type": "boolean" },
                                    "feedback": { "type": "string" }
                                  },
                                  "required": ["approved", "feedback"],
                                  "additionalProperties": false
                                }
                                """).RootElement.Clone(),
                        },
                    }
                    : new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoApproverModel },
            })
            .AddAgent(new AgentDefinition
            {
                Name = "reviewed-writer-builtin",
                DisplayName = "Reviewed Writer (built-in review demo)",
                Description = "Writes a short draft and revises it until the draft-approver agent approves it. Its loop uses the built-in agentReview criterion.",
                Instructions = "Write a short draft that answers the request. Start it with a '# ' heading. " +
                               "When you receive the reviewer's feedback, revise the draft to fix it.",
                Model = model,
                Harness = new HarnessSettings
                {
                    // No harness tools: the loop needs none, and the echo model calls none.
                    DisableTodoProvider = true,
                    DisableAgentSkillsProvider = true,
                    DisableAgentModeProvider = true,
                    Loop = new LoopSettings
                    {
                        Criteria = [new LoopCriterion { Kind = "agentReview", ReviewerAgent = "draft-approver" }],
                        MaxIterations = 3,
                        OnExhausted = LoopOutcome.FailRun,
                    },
                },
            })
            .AddAgent(new AgentDefinition
            {
                Name = "reviewed-writer",
                DisplayName = "Reviewed Writer (loop demo)",
                Description = "Writes a short draft and revises it until the draft-reviewer agent approves it.",
                Instructions = "Write a short draft that answers the request. Start it with a '# ' heading. " +
                               "When you receive reviewer findings, revise the draft to fix every one.",
                Model = model,
                Harness = new HarnessSettings
                {
                    // No harness tools: the loop needs none, and the echo model calls none.
                    DisableTodoProvider = true,
                    DisableAgentSkillsProvider = true,
                    DisableAgentModeProvider = true,
                    Loop = new LoopSettings
                    {
                        Criteria = [new LoopCriterion { Kind = DraftReviewCriterion.Kind }],
                        MaxIterations = 3,
                        OnExhausted = LoopOutcome.FailRun,
                    },
                },
            });

        // A workflow defined in CODE. A free-form graph can only be built here -
        // the UI only defines ready-made patterns. This sample
        // uses the ready-made pattern factory; attaching custom `Executor` types
        // with `WorkflowBuilder` is also possible.
        tracon.AddWorkflow(
            "summarize-and-translate",
            static services => AgentWorkflowBuilder.BuildSequential(
                "summarize-and-translate",
                [
                    // 🚨 Agents a ready-made pattern hosts are attached with `GetWorkflowAgent`,
                    // never taken DIRECTLY from the catalog. An agent taken directly and run
                    // without a parent opens its own root `runs` row and the workflow tree
                    // appears empty. Measured: in the sample app the tree returned one row
                    // instead of three. A custom node that runs a catalog agent itself names
                    // the workflow's run as the parent: see "summarize-in-parallel" below.
                    services.GetWorkflowAgent("summarize-and-translate", "summarizer", "Summarizes incoming text in three bullet points."),
                    services.GetWorkflowAgent("summarize-and-translate", "translator", "Translates incoming text into English."),
                ]),
            "Summarizes text, then translates it into English. Defined in code.");

        // A custom node that runs two catalog agents at once and joins their answers. The node
        // resolves the agents itself and passes the workflow's own run as the parent: each agent
        // run becomes a child of the workflow (its root, depth 1, the workflow's budget), so the
        // workflow's treeUsage and treeCost count both, the quota counter counts one run, and
        // cancelling the workflow cancels them.
        tracon.AddWorkflow(
            "summarize-in-parallel",
            static services =>
            {
                var both = new FunctionExecutor<List<ChatMessage>, string>(
                    "summarize-and-translate-at-once",
                    async (messages, _, cancellationToken) =>
                    {
                        var catalog = services.GetRequiredService<IAgentCatalog>();
                        var parent = new TraconRunOptions { ParentRunId = TraconRunContext.CurrentRunId };
                        var summarizer = await catalog.ResolveAsync("summarizer", cancellationToken: cancellationToken).ConfigureAwait(false);
                        var translator = await catalog.ResolveAsync("translator", cancellationToken: cancellationToken).ConfigureAwait(false);

                        var answers = await Task.WhenAll(
                            summarizer!.RunAsync(messages, options: parent, cancellationToken: cancellationToken),
                            translator!.RunAsync(messages, options: parent, cancellationToken: cancellationToken)).ConfigureAwait(false);

                        return $"Summary: {answers[0].Text}{Environment.NewLine}English: {answers[1].Text}";
                    }).BindExecutor();

                return new WorkflowBuilder(both).WithOutputFrom(both).WithName("summarize-in-parallel").Build();
            },
            "Summarizes and translates the same text at once in one custom node. Defined in code.");

        // A workflow that waits for human input. When the graph reaches an EXTERNAL
        // REQUEST PORT, execution pauses, the state is written to a checkpoint, and
        // the run closes as `AwaitingInput`. The response is given through
        // `POST /api/workflows/runs/{runId}/respond` and opens a NEW run - the event
        // stream is append-only.
        tracon.AddWorkflow(
            "summarize-and-approve",
            static services => BuildSummarizeAndApprove(services, "summarize-and-approve"),
            "Summarizes text, then waits for human approval to publish. Defined in code.");

        // The same graph, taking ONE answer per request. A double click or a
        // retried call with the same answer follows the run the first answer started;
        // a different answer is refused with 409. Every answer that starts a run is
        // written to the audit trail ('workflow.respond') before the run starts. The
        // registration above keeps the default (Branch): every answer opens a new run.
        tracon.AddWorkflow(
            "summarize-and-approve-once",
            static services => BuildSummarizeAndApprove(services, "summarize-and-approve-once"),
            static options =>
            {
                options.Description = "Summarizes text, then waits for one approval to publish. Defined in code.";
                options.ResponseMode = WorkflowResponseMode.SingleAnswer;
            });

    }
}
