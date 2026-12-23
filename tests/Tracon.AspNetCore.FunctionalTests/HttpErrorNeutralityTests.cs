using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An error a caller reads names no product, no C# type, no package call and no configuration key.
/// </summary>
/// <remarks>
/// <para>
/// A refusal or a failure that says which framework answered, which database driver threw or which setting would open the
/// installation tells a scanner more than the caller needs. The operator's detail goes to the log, under the correlation id
/// the caller is given.
/// </para>
/// <para>
/// Two halves. The source half reads every response producer of the HTTP and AG-UI packages and is the gate a new error
/// text meets; the published descriptions and the log lines are outside it. The functional half sends the requests and
/// reads the bodies: the refusals before authentication, a feature that is not enabled, and a stream that fails on a
/// foreign exception.
/// </para>
/// </remarks>
public sealed partial class HttpErrorNeutralityTests
{
    private const string RemoteAddress = "203.0.113.10";

    [Fact]
    public void No_response_producer_names_the_product_a_type_a_package_call_or_a_setting()
    {
        var offenders = new List<string>();
        var scanned = 0;

        foreach (var root in new[] { "src/Tracon.AspNetCore", "src/Tracon.AGUI" })
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(RepoRoot.Path, root), "*.cs", SearchOption.AllDirectories))
            {
                if (path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                var source = WithoutComments(File.ReadAllText(path));

                foreach (Match call in ResponseProducer().Matches(source))
                {
                    scanned++;

                    // A call reads to its closing parenthesis; an assignment reads to the end of its expression.
                    var arguments = call.Value.EndsWith('(')
                        ? Arguments(source, call.Index + call.Length)
                        : Assignment(source, call.Index + call.Length);

                    // A logger's category is not part of the answer.
                    arguments = LoggerCategory().Replace(arguments, string.Empty);

                    var leak = Leaks(arguments);

                    if (leak is not null)
                    {
                        var line = source.AsSpan(0, call.Index).Count('\n') + 1;
                        offenders.Add($"{Path.GetRelativePath(RepoRoot.Path, path)}:{line}: {leak}");
                    }
                }
            }
        }

        // 2026-12-08: about 330 producers. A scan that finds nothing would pass for the wrong reason.
        scanned.ShouldBeGreaterThan(200);
        offenders.ShouldBeEmpty(
            "A response tells the caller what it needs and nothing about the server: no product name, no C# type or " +
            "interface, no Use*()/Add*() call and no configuration key. Put the operator's detail in the log.");
    }

    [Theory]
    [InlineData("X-Forwarded-For", RemoteAddress)]
    [InlineData("Forwarded", "for=203.0.113.10;proto=https")]
    public async Task A_forwarded_request_refused_before_authentication_reads_a_neutral_403(string header, string value)
    {
        await using var host = await TraconTestHost.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/agents", UriKind.Relative));
        request.Headers.TryAddWithoutValidation(header, value);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        ShouldBeNeutral(body);
        host.Logs.AllText.ShouldContain(nameof(TraconEndpointOptions.AllowRemoteAccess));
    }

    [Fact]
    public async Task An_anonymous_remote_request_reads_a_neutral_401()
    {
        await using var host = await TraconTestHost.StartAsync(configureEndpoints: static options => options.AllowRemoteAccess = true);

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/agents", UriKind.Relative));
        request.Headers.Add(TraconTestHost.RemoteIpHeader, RemoteAddress);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        body.ShouldContain("Authentication is required for remote requests.");
        ShouldBeNeutral(body);
    }

    [Fact]
    public async Task A_feature_that_is_not_enabled_reads_a_neutral_501()
    {
        await using var host = await TraconTestHost.StartAsync(static builder => builder.AddAgent(TestData.Definition()));

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/workflows/chain/run", UriKind.Relative),
            new { message = "hello" },
            TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotImplemented);
        body.ShouldContain("Workflows are not enabled on this server.");
        ShouldBeNeutral(body);
    }

    [Fact]
    public async Task A_stream_that_fails_on_a_foreign_exception_reads_a_code_and_a_reference()
    {
        await using var host = await TraconTestHost.StartAsync(static builder => builder
            .AddAgent(TestData.Definition())
            .AddAgentDecorator(new FailingDecorator()));

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/kod-agent/run", UriKind.Relative),
            new AgentRunRequest { Message = "hello" },
            TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        body.ShouldContain("event: error");
        body.ShouldContain($"\"type\":\"{TraconErrorTypes.InternalError}\"", Case.Sensitive);
        body.ShouldContain("An internal error occurred. (ref: ", Case.Sensitive);
        body.ShouldNotContain("Npgsql", Case.Insensitive);
        body.ShouldNotContain("duplicate key", Case.Insensitive);
        ShouldBeNeutral(body);

        // The operator still finds the exception, by its type, in the log.
        host.Logs.AllText.ShouldContain(nameof(NpgsqlLikeException));
    }

    [Fact]
    public async Task A_stream_that_fails_on_a_Tracon_exception_with_no_code_of_its_own_reads_the_fixed_code()
    {
        // A plain Tracon exception reports its type's full name as its error type; the caller is told the fixed code.
        await using var host = await TraconTestHost.StartAsync(static builder => builder
            .AddAgent(TestData.Definition())
            .AddAgentDecorator(new FailingDecorator(static () => new TraconException("The step could not decide."))));

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/kod-agent/run", UriKind.Relative),
            new AgentRunRequest { Message = "hello" },
            TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain($"\"type\":\"{TraconErrorTypes.InternalError}\"", Case.Sensitive);
        body.ShouldContain("The step could not decide.", Case.Sensitive);
        ShouldBeNeutral(body);
    }

    [Fact]
    public async Task A_stream_whose_content_guard_fails_reads_its_code_and_none_of_the_guards_words()
    {
        await using var host = await TraconTestHost.StartAsync(static builder => builder
            .AddAgent(TestData.Definition())
            .AddContentGuard(new FailingGuard()));

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/kod-agent/run", UriKind.Relative),
            new AgentRunRequest { Message = "hello" },
            TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain($"\"type\":\"{TraconErrorTypes.ContentGuardFailed}\"", Case.Sensitive);
        body.ShouldNotContain("Npgsql", Case.Insensitive);
        body.ShouldNotContain("duplicate key", Case.Insensitive);
        ShouldBeNeutral(body);
    }

    private static void ShouldBeNeutral(string body)
    {
        body.ShouldNotContain("Tracon", Case.Sensitive);
        body.ShouldNotContain("Exception", Case.Sensitive);
        body.ShouldNotContain(nameof(TraconEndpointOptions.AuthToken), Case.Sensitive);
        body.ShouldNotContain(nameof(TraconEndpointOptions.AllowRemoteAccess), Case.Sensitive);
        body.ShouldNotContain(nameof(TraconEndpointOptions.RequireAuthorization), Case.Sensitive);
        UsePackageCall().IsMatch(body).ShouldBeFalse(body);
    }

    /// <summary>Returns what a literal of the call's arguments leaks, or <see langword="null"/>.</summary>
    private static string? Leaks(string arguments)
    {
        if (arguments.Contains("nameof(", StringComparison.Ordinal))
        {
            return "nameof(...) puts a C# member name in the answer";
        }

        foreach (Match literal in StringLiteral().Matches(arguments))
        {
            // An interpolation hole is a value, not text written here.
            var text = InterpolationHole().Replace(literal.Value, string.Empty);

            if (LeakingText().Match(text) is { Success: true } leak)
            {
                return $"'{leak.Value}' in {literal.Value}";
            }
        }

        return null;
    }

    /// <summary>Reads the argument list of a call whose opening parenthesis ends at <paramref name="start"/>.</summary>
    private static string Arguments(string source, int start)
    {
        var depth = 1;
        var index = start;

        while (depth > 0 && index < source.Length)
        {
            depth += source[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            index++;
        }

        return source[start..(index - 1)];
    }

    /// <summary>Reads an assigned expression that starts at <paramref name="start"/>, up to its <c>;</c> or a line-ending <c>,</c>.</summary>
    private static string Assignment(string source, int start)
    {
        var end = start;

        while (end < source.Length && source[end] != ';' && !(source[end] == ',' && NextIsLineEnd(source, end + 1)))
        {
            end++;
        }

        return source[start..end];
    }

    private static bool NextIsLineEnd(string source, int index)
    {
        while (index < source.Length && source[index] is ' ' or '\t' or '\r')
        {
            index++;
        }

        return index >= source.Length || source[index] == '\n';
    }

    private static string WithoutComments(string source) => Comment().Replace(source, string.Empty);

    [GeneratedRegex(@"^\s*//.*$", RegexOptions.Multiline, matchTimeoutMilliseconds: 10000)]
    private static partial Regex Comment();

    [GeneratedRegex(
        @"(?:Results|TypedResults)\.Problem\(|OpenAICompatSupport\.Error\(|OpenAIRefusalShape\.Refuse\(|(?<![\w.])(?:Error|Invalid|InvalidSchedule|Denied)\(|\b(?:TargetTenantRefused|WriteProblemAsync)\(|new Rejection\(|new ProblemDetails\s*\{|\b(?:Detail|Message|error)\s*=\s*(?=\$?"")", RegexOptions.None, matchTimeoutMilliseconds: 10000)]
    private static partial Regex ResponseProducer();

    [GeneratedRegex(@"CreateLogger\(""[^""]*""\)", RegexOptions.None, matchTimeoutMilliseconds: 10000)]
    private static partial Regex LoggerCategory();

    [GeneratedRegex(@"\$?@?""(?:[^""\\]|\\.)*""", RegexOptions.None, matchTimeoutMilliseconds: 10000)]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"\{[^{}]*\}", RegexOptions.None, matchTimeoutMilliseconds: 10000)]
    private static partial Regex InterpolationHole();

    [GeneratedRegex(
        @"Tracon|\bUse[A-Z]\w*\(|\bAdd[A-Z]\w*\(|\bI[A-Z][a-z]\w*(?:Store|Resolver|Handler|Service|Provider|Factory|Context|Scope)\b|\w+Options\.\w+", RegexOptions.None, matchTimeoutMilliseconds: 10000)]
    private static partial Regex LeakingText();

    [GeneratedRegex(@"\b(?:Use|Add)[A-Z]\w*\(", RegexOptions.None, matchTimeoutMilliseconds: 10000)]
    private static partial Regex UsePackageCall();

    /// <summary>A guard that fails the way a database driver does, with its own type and a message that quotes data.</summary>
    private sealed class FailingGuard : IContentGuard
    {
        public string Name => "failing";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => throw new NpgsqlLikeException();
    }

    /// <summary>A part of the agent that fails the same way, outside every part of Tracon that gives a failure a code.</summary>
    private sealed class FailingDecorator(Func<Exception>? failure = null) : IAgentDecorator
    {
        public int Order => 100;

        public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor) => new Failing(agent, failure);

        private sealed class Failing(AIAgent inner, Func<Exception>? failure) : DelegatingAIAgent(inner)
        {
            protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
                IEnumerable<ChatMessage> messages,
                AgentSession? session = null,
                AgentRunOptions? options = null,
                CancellationToken cancellationToken = default)
                => throw (failure?.Invoke() ?? new NpgsqlLikeException());
        }
    }

    private sealed class NpgsqlLikeException() : Exception("23505: duplicate key value violates unique constraint \"pk_runs\"");
}
