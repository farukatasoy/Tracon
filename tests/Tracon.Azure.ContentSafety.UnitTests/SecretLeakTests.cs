using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>
/// The API key, the inspected content and the resource address stay out of every error and log line.
/// </summary>
public sealed class SecretLeakTests
{
    private const string Content = "the-inspected-sentence-4d1e";

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task An_error_and_its_log_carry_neither_the_key_nor_the_content_nor_the_address(HttpStatusCode status)
    {
        using var server = new LogRecorder();
        using var metrics = new AzureContentSafetyMetrics(meterFactory: null);
        var options = new AzureContentSafetyOptions
        {
            Endpoint = new Uri("https://private-resource.example.test/"),
            ApiKey = GuardHarness.Key,
            MaxRetries = 0,
        };
        using var client = new AzureContentSafetyClient(
            options,
            configuration: null,
            new ManualClock(),
            metrics,
            server,
            new ScriptedHandler(_ => ScriptedHandler.Answer(
                status, $"{{\"error\":{{\"code\":\"x\",\"message\":\"{Content} {GuardHarness.Key}\"}}}}")));

        var exception = await Should.ThrowAsync<TraconException>(
            () => client.AnalyzeTextAsync(Content, TestContext.Current.CancellationToken));

        var everything = exception + Environment.NewLine + string.Join(Environment.NewLine, server.Lines);

        everything.ShouldNotContain(GuardHarness.Key);
        everything.ShouldNotContain(Content);
        everything.ShouldNotContain("private-resource");
        everything.ShouldContain($"HTTP {(int)status}");
    }

    [Fact]
    public void A_validation_failure_names_neither_the_key_nor_the_address()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddTracon().AddAzureContentSafetyGuard(options =>
        {
            options.Endpoint = new Uri("ftp://private-resource.example.test/");
            options.ApiKey = GuardHarness.Key + "\n\"quoted\"";
        });
        using var provider = services.BuildServiceProvider();

        var exception = Should.Throw<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<AzureContentSafetyOptions>>().Value);

        exception.ToString().ShouldNotContain(GuardHarness.Key);
        exception.ToString().ShouldNotContain("private-resource");
    }

    [Fact]
    public void The_options_type_does_not_print_its_values()
        => ((object)new AzureContentSafetyOptions { ApiKey = GuardHarness.Key }).ToString()
            .ShouldBe(typeof(AzureContentSafetyOptions).FullName);

    private sealed class LogRecorder : ILogger, IDisposable
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
