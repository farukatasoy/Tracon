using System.Text.RegularExpressions;

namespace Tracon.Generators.UnitTests.Examples;

/// <summary>
/// Wraps one extracted C# block in the declarations a shipped example assumes
/// but never states - the surrounding application a consumer would already have.
/// </summary>
/// <remarks>
/// <para>
/// The variable placeholders are measured, not guessed: across the 45 C#
/// blocks (49 total minus 4 JSON configuration fragments), <c>builder</c> (an
/// <see cref="IHostApplicationBuilder"/>) is the free name in 36 and <c>app</c>
/// (an <see cref="IEndpointRouteBuilder"/>) in 6; the rest recur once to five
/// times each. A placeholder is only emitted when the block does not already
/// declare that name itself - one block writes its own <c>var builder = ...</c>,
/// and emitting the placeholder unconditionally would double-declare it (CS0128).
/// </para>
/// <para>
/// A handful of blocks name a type that exists only to illustrate an extension
/// point (<c>OnPremiseModelProvider</c>, <c>OrderTools</c>, <c>IOrderGateway</c>,
/// <c>IOrderRepository</c>, <c>NightlyReportJobHandler</c>, <c>GitAgentSource</c>, <c>GitAgentDefinitionSource</c>,
/// <c>ResponseQualityJudge</c>, <c>AuditingAgentDecorator</c>, <c>PolicyContextExtension</c>, <c>ModelCallLogChatClient</c>,
/// <c>OrderDeskAuthorization</c>, <c>LoggingEvaluatorFactory</c>, <c>TtsSettings</c>,
/// <c>StudioSpeechSynthesizer</c>, <c>OnPremiseTranscriber</c>, <c>StudioTextToSpeechClient</c>, <c>StudioSpeechToTextClient</c>, <c>NarrationSettings</c>, <c>IHostTenantCatalog</c>): "a
/// provider/tool/service/repository/handler/source/judge/decorator/authorization you wrote yourself". Those get a
/// minimal stub here for the same reason - a real consumer would have written
/// one, and the doc text stays untouched.
/// </para>
/// <para>
/// One block IS a type declaration (a worked <c>[TraconTool]</c> class), not
/// a statement; it is placed at namespace scope directly, alongside the stub
/// types above, instead of inside a method body.
/// </para>
/// </remarks>
internal static class ExamplePrelude
{
    internal static readonly (string Type, string Name, string Value)[] Placeholders =
    [
        ("IHostApplicationBuilder", "builder", "null!"),
        ("IEndpointRouteBuilder", "app", "null!"),
        ("ITraconBuilder", "tracon", "null!"),
        ("string", "apiKey", "\"api-key\""),
        ("string", "connectionString", "\"Data Source=tracon.db\""),
        ("IConfiguration", "configuration", "null!"),
        ("AIFunction", "refundTool", "null!"),
        ("Uri", "endpoint", "null!"),
        ("SpeechAudio", "audio", "null!"),
        ("SpeechRequest", "request", "null!"),
        ("decimal?", "price", "null"),
        ("string[]", "args", "[]"),
    ];

    private static readonly Regex SelfDeclaredVariablePattern = new(
        @"\bvar\s+(?<name>[A-Za-z_]\w*)\s*=",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex TypeDeclarationPattern = new(
        @"^(?:(?:public|internal|private|protected|static|sealed|abstract|partial)\s+)*(?:class|struct|record|interface|enum)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    internal const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Drawing;
        using System.IO;
        using System.Text.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.AI;
        using Microsoft.Extensions.AI.Evaluation;
        using Microsoft.Extensions.AI.Evaluation.Quality;
        using Microsoft.Extensions.Configuration;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Hosting;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Routing;
        using Microsoft.Agents.AI;
        using Microsoft.Agents.AI.Workflows;
        using Azure.Identity;
        using Tracon;
        using Tracon.Client;
        using Tracon.Testing;
        """;

    private const string StubTypes = """
        // Stands in for "a provider you wrote yourself" - the shipped example
        // names it to show the extension point, not to ship the type.
        internal sealed class OnPremiseModelProvider(Uri endpoint) : IModelProvider
        {
            public string Name => "on-premise";

            public IReadOnlyList<ModelDescriptor> Models { get; } = [];

            public IChatClient CreateChatClient(ModelBinding binding) => null!;
        }

        // Stands in for "a chat client your host already builds", named in one <example> only.
        internal sealed class OnPremiseChatClient(Uri endpoint) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => null!;

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => null!;

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }

        // Stands in for "your own settings type", named in one <example> only: the
        // function's code declares the shape and an operator fills in values for it.
        internal sealed record TtsSettings
        {
            public required string Voice { get; init; }

            public double LoudnessLufs { get; init; } = -16;
        }

        // Stands in for "a speech engine you wrote yourself" - the named speech
        // provider examples register it to show the extension point.
        internal sealed class StudioSpeechSynthesizer(string? apiKey = null) : ISpeechSynthesizer
        {
            public string? ApiKey => apiKey;

            public string ProviderName => "studio";

            public int MaxCharactersPerRequest => 5000;

            public ValueTask<SpeechAudio> SynthesizeAsync(SpeechRequest request, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeStreamingAsync(SpeechRequest request, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public ValueTask<IReadOnlyList<VoiceDescriptor>> ListVoicesAsync(CancellationToken cancellationToken = default)
                => ValueTask.FromResult<IReadOnlyList<VoiceDescriptor>>([]);
        }

        // Stands in for "a Microsoft.Extensions.AI speech client you registered" (experimental, MEAI001).
        #pragma warning disable MEAI001
        internal sealed class StudioTextToSpeechClient(string? apiKey = null) : ITextToSpeechClient
        {
            public string? ApiKey => apiKey;

            public Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }

        internal sealed class StudioSpeechToTextClient(string? apiKey = null) : ISpeechToTextClient
        {
            public string? ApiKey => apiKey;

            public Task<SpeechToTextResponse> GetTextAsync(System.IO.Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(System.IO.Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
        #pragma warning restore MEAI001

        // Stands in for "a speech-to-text engine you run yourself".
        internal sealed class OnPremiseTranscriber(Uri endpoint) : ISpeechTranscriber
        {
            public string ProviderName => endpoint.Host;

            public ValueTask<SpeechTranscript> TranscribeAsync(System.IO.Stream audio, string mediaType, SpeechTranscriptionOptions? options = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
        }

        // Stands in for "your own node settings type" that names a speech engine.
        internal sealed record NarrationSettings
        {
            public string? Provider { get; init; }
        }

        // Stands in for "your own DI service", named in one <example> only.
        internal interface IOrderGateway;

        internal sealed class OrderGateway : IOrderGateway;

        // Stands in for "your own scoped repository", named in one <example> only.
        internal interface IOrderRepository
        {
            Task<string> GetAsync(string orderId);
        }

        // Stands in for "your own tenant catalog" (the multi-tenant framework's tenant repository), named in two <example>s.
        public interface IHostTenantCatalog
        {
            IAsyncEnumerable<string> ListTenantKeysAsync(CancellationToken cancellationToken);

            Task<IReadOnlyList<HostTenant>> ListAsync(CancellationToken cancellationToken);
        }

        // One tenant of that catalog: its key and the name people know it by.
        public sealed record HostTenant(string Key, string? Name);

        // Stands in for "your own scheduled job", named in one <example> only.
        internal sealed class NightlyReportJobHandler : IJobHandler
        {
            public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        }

        // Stands in for "your own content guard", named in one <example> only.
        internal sealed class CustomerNameGuard : IContentGuard
        {
            public string Name => "customer-name";

            public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(ContentGuardResult.Allow);
        }

        // Stands in for "your own media content guard", named in one <example> only.
        internal sealed class ImageSizeGuard : IMediaContentGuard
        {
            public string Name => "image-size";

            public ValueTask<ContentGuardResult> InspectAsync(MediaGuardContext context, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(ContentGuardResult.Allow);
        }

        // Stands in for "your own agent source", named in one <example> only.
        internal sealed class GitAgentSource : IAgentSource
        {
            public string Name => "git";

            public int Priority => 0;

            public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default) => default;

            public ValueTask<AIAgent?> ResolveAsync(string agentName, string? culture = null, CancellationToken cancellationToken = default) => default;
        }

        // Stands in for "your own agent definition source", named in one <example> only.
        internal sealed class GitAgentDefinitionSource : IAgentDefinitionSource
        {
            public string Name => "git";

            public int Priority => 0;

            public ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(CancellationToken cancellationToken = default) => default;

            public ValueTask<AgentDefinition?> GetAsync(string agentName, CancellationToken cancellationToken = default) => default;
        }

        // Stands in for "your own run/session authorization handler", named in
        // one <example> only.
        internal sealed class OrderDeskAuthorization : IRunAuthorizationHandler
        {
            public ValueTask<RunAuthorizationResult> AuthorizeRunAsync(RunAuthorizationRequest request, CancellationToken cancellationToken = default) => default;

            public ValueTask<RunAuthorizationResult> AuthorizeSessionAsync(SessionAuthorizationRequest request, CancellationToken cancellationToken = default) => default;
        }

        // Stands in for "your own run judge", named in one <example> only.
        internal sealed class ResponseQualityJudge : IRunJudge
        {
            public string Name => "response-quality";

            public ValueTask<RunJudgment> JudgeAsync(RunJudgeContext context, CancellationToken cancellationToken = default) => default;
        }

        // Stands in for "your own eval-evaluator factory", named in two <example> blocks.
        internal sealed class LoggingEvaluatorFactory : IEvalEvaluatorFactory
        {
            public IAgentEvaluator Create(IReadOnlyList<EvalCheck> checks) => new LocalEvaluator([.. checks]);
        }

        // Stands in for "your own agent decorator", named in two <example> blocks.
        internal sealed class AuditingAgentDecorator(IAuditLog auditLog) : IAgentDecorator
        {
            public int Order => 5;

            public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor) => agent;
        }

        // Stands in for "your own agent extension", named in one <example> block.
        internal sealed class PolicyContextExtension : IAgentExtension
        {
            public string Name => "policy-context";

            public string? Description => null;

            public void Configure(AgentExtensionContext context)
            {
            }
        }

        // Stands in for "your own context provider", named in one <example> block.
        internal sealed class HousePolicyProvider : AIContextProvider
        {
            protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
                => new(new AIContext { Instructions = "House policy." });
        }

        // Stands in for "your own chat client ring", named in one <example> block.
        internal sealed class ModelCallLogChatClient(IChatClient inner) : DelegatingChatClient(inner);
        """;

    /// <summary>The running "order status" tool shown across several unrelated examples.</summary>
    /// <remarks>
    /// Not <c>static</c>: a static class cannot be a generic type argument, and
    /// <c>AddToolsFrom&lt;OrderTools&gt;()</c> (a different block) names this same
    /// type that way. The tool method itself stays <c>static</c>, as in the other shipped
    /// examples: an instance method is a tool too, but only a class with one public
    /// constructor can hold it, and this stub has none to inject into.
    /// </remarks>
    private const string OrderToolsStub = """
        internal class OrderTools
        {
            [TraconTool("get_order_status", "Returns an order's shipping status.")]
            public static string GetOrderStatus(string orderId) => "shipped";
        }
        """;

    public static string Wrap(string code)
    {
        if (TypeDeclarationPattern.IsMatch(code.TrimStart()))
        {
            // The block IS the declaration (a worked [TraconTool] class):
            // placed directly at namespace scope, no surrounding method or
            // OrderTools stub - the block supplies that type itself.
            return $$"""
                {{Usings}}

                namespace Tracon.Generators.UnitTests.Examples.Harness;

                {{StubTypes}}

                {{code}}
                """;
        }

        var selfDeclared = SelfDeclaredVariablePattern.Matches(code)
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);

        var declarations = string.Join(
            '\n',
            Placeholders
                .Where(placeholder => !selfDeclared.Contains(placeholder.Name))
                .Select(placeholder => $"        {placeholder.Type} {placeholder.Name} = {placeholder.Value};"));

        // AddToolsFrom<OrderTools>() and the [TraconTool] example both name
        // "OrderTools"; only the latter declares it, so every other block gets
        // this stub instead of redeclaring what that one block already supplies.
        var orderTools = code.Contains("class OrderTools", StringComparison.Ordinal) ? string.Empty : OrderToolsStub;

        return $$"""
            {{Usings}}

            namespace Tracon.Generators.UnitTests.Examples.Harness;

            {{StubTypes}}

            {{orderTools}}

            internal static class Harness
            {
                private static void Body()
                {
                    // Stands in for "a workflow graph you built", named in one <example> only.
                    static Workflow BuildTriageGraph(IServiceProvider provider) => null!;

            {{declarations}}

            {{Indent(code)}}
                }
            }
            """;
    }

    private static string Indent(string code)
        => string.Join('\n', code.Split('\n').Select(line => line.Length == 0 ? line : "        " + line));
}
