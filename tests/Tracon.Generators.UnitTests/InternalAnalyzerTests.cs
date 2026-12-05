using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Tracon.InternalAnalyzers;

namespace Tracon.Generators.UnitTests;

/// <summary>
/// Unit tests for the repository-internal build-time Roslyn analyzers
/// (<see cref="AsyncAmbientScopeAnalyzer"/> and <see cref="SqlQueriesCompletenessAnalyzer"/>).
/// </summary>
public sealed class InternalAnalyzerTests
{
    [Fact]
    public async Task Async_helper_returning_ambient_tenant_scope_reports_TRCI001()
    {
        const string Source = """
            using System;
            using System.Threading.Tasks;
            using Tracon;

            namespace Sample;

            internal sealed class Helper
            {
                public async Task<IDisposable> OpenAsync(string tenantId)
                {
                    await Task.Yield();
                    return AmbientTenantScope.Begin(tenantId);
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        var hit = diagnostics.ShouldHaveSingleItem();
        hit.Id.ShouldBe("TRCI001");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("OpenAsync");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("AmbientTenantScope.Begin");
    }

    [Fact]
    public async Task Async_helper_returning_activity_from_StartActivity_reports_TRCI001()
    {
        const string Source = """
            using System.Diagnostics;
            using System.Threading.Tasks;

            namespace Sample;

            internal sealed class Tracer
            {
                private static readonly ActivitySource Source = new("Test");

                public async Task<Activity?> BeginSpanAsync()
                {
                    await Task.Yield();
                    return Source.StartActivity("work");
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        var hit = diagnostics.ShouldHaveSingleItem();
        hit.Id.ShouldBe("TRCI001");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("BeginSpanAsync");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("ActivitySource.StartActivity");
    }

    [Fact]
    public async Task Async_helper_writing_AsyncLocal_without_finally_restore_reports_TRCI001()
    {
        const string Source = """
            using System.Threading;
            using System.Threading.Tasks;

            namespace Sample;

            internal sealed class Holder
            {
                private static readonly AsyncLocal<string?> Slot = new();

                public async Task SetForCallerAsync(string value)
                {
                    await Task.Yield();
                    Slot.Value = value;
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        var hit = diagnostics.ShouldHaveSingleItem();
        hit.Id.ShouldBe("TRCI001");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("SetForCallerAsync");
    }

    [Fact]
    public async Task Async_method_owning_scope_with_using_declaration_reports_nothing()
    {
        const string Source = """
            using System.Diagnostics;
            using System.Threading.Tasks;
            using Tracon;

            namespace Sample;

            internal sealed class Worker
            {
                private static readonly ActivitySource Source = new("Test");

                public async Task ExecuteAsync(string tenantId)
                {
                    using var tenant = AmbientTenantScope.Begin(tenantId);
                    using var activity = Source.StartActivity("work");
                    await Task.Yield();
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task Async_method_disposing_activity_in_finally_reports_nothing()
    {
        const string Source = """
            using System.Diagnostics;
            using System.Threading.Tasks;

            namespace Sample;

            internal sealed class Worker
            {
                private static readonly ActivitySource Source = new("Test");

                public async Task ExecuteAsync()
                {
                    var activity = Source.StartActivity("work");
                    try
                    {
                        await Task.Yield();
                    }
                    finally
                    {
                        activity?.Dispose();
                    }
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task Async_method_restoring_AsyncLocal_in_finally_reports_nothing()
    {
        const string Source = """
            using System.Threading;
            using System.Threading.Tasks;

            namespace Sample;

            internal sealed class Holder
            {
                private static readonly AsyncLocal<string?> Slot = new();

                public async Task RunScopedAsync(string value)
                {
                    var previous = Slot.Value;
                    Slot.Value = value;
                    try
                    {
                        await Task.Yield();
                    }
                    finally
                    {
                        Slot.Value = previous;
                    }
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task Synchronous_helper_returning_scope_and_async_iterator_report_nothing()
    {
        const string Source = """
            using System;
            using System.Collections.Generic;
            using System.Diagnostics;
            using System.Threading.Tasks;
            using Tracon;

            namespace Sample;

            internal sealed class ValidShapes
            {
                private static readonly ActivitySource Source = new("Test");

                public IDisposable OpenSync(string tenantId) => AmbientTenantScope.Begin(tenantId);

                public Activity? StartSync() => Source.StartActivity("work");

                public async IAsyncEnumerable<int> StreamAsync()
                {
                    using var span = Source.StartActivity("stream");
                    await Task.Yield();
                    yield return 1;
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task Concrete_SqlQueriesBase_subclass_missing_property_assignment_reports_TRCI002()
    {
        const string Source = """
            namespace Tracon;

            internal abstract partial class SqlQueriesBase
            {
                public string SharedQuery { get; protected set; } = string.Empty;
                public string DialectQuery { get; protected set; } = string.Empty;
                public string ForgottenQuery { get; protected set; } = string.Empty;

                protected SqlQueriesBase()
                {
                    SharedQuery = "SELECT 1";
                }
            }

            internal sealed partial class CustomQueries : SqlQueriesBase
            {
                public CustomQueries()
                {
                    DialectQuery = "SELECT 2";
                }
            }
            """;

        var diagnostics = await RunAsync(new SqlQueriesCompletenessAnalyzer(), Source);

        var hit = diagnostics.ShouldHaveSingleItem();
        hit.Id.ShouldBe("TRCI002");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("CustomQueries");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("ForgottenQuery");
    }

    [Fact]
    public async Task Concrete_SqlQueriesBase_subclass_assigning_all_queries_across_partials_reports_nothing()
    {
        const string BaseFile = """
            namespace Tracon;

            internal abstract partial class SqlQueriesBase
            {
                public string SharedQuery { get; protected set; } = string.Empty;
                public string DialectQuery { get; protected set; } = string.Empty;

                protected SqlQueriesBase()
                {
                    SharedQuery = "SELECT 1";
                }
            }
            """;

        const string DerivedPart1 = """
            namespace Tracon;

            internal sealed partial class CustomQueries : SqlQueriesBase
            {
                public CustomQueries()
                {
                    InitializeDialect();
                }
            }
            """;

        const string DerivedPart2 = """
            namespace Tracon;

            internal sealed partial class CustomQueries
            {
                private void InitializeDialect()
                {
                    DialectQuery = "SELECT 2";
                }
            }
            """;

        var diagnostics = await RunAsync(new SqlQueriesCompletenessAnalyzer(), BaseFile, DerivedPart1, DerivedPart2);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task Async_helper_opening_scope_inside_unrelated_using_body_reports_TRCI001()
    {
        const string Source = """
            using System;
            using System.IO;
            using System.Threading.Tasks;
            using Tracon;

            namespace Sample;

            internal sealed class Helper
            {
                public async Task<IDisposable> OpenInsideOtherUsingAsync(string tenantId)
                {
                    using (new MemoryStream())
                    {
                        await Task.Yield();
                        var scope = AmbientTenantScope.Begin(tenantId);
                        return scope;
                    }
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        var hit = diagnostics.ShouldHaveSingleItem();
        hit.Id.ShouldBe("TRCI001");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("OpenInsideOtherUsingAsync");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("AmbientTenantScope.Begin");
    }

    [Fact]
    public async Task Async_helper_calling_McpTaskRunAmbient_SetCurrent_without_subsequent_await_reports_TRCI001()
    {
        const string Source = """
            using System.Threading.Tasks;

            namespace Tracon
            {
                internal static class McpTaskRunAmbient
                {
                    public static void SetCurrent(object? value) { }
                }
            }

            namespace Sample
            {
                internal sealed class Helper
                {
                    public async Task SetWithoutAwaitAsync()
                    {
                        await Task.Yield();
                        Tracon.McpTaskRunAmbient.SetCurrent(null);
                    }
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        var hit = diagnostics.ShouldHaveSingleItem();
        hit.Id.ShouldBe("TRCI001");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("SetWithoutAwaitAsync");
        hit.GetMessage(CultureInfo.InvariantCulture).ShouldContain("McpTaskRunAmbient.SetCurrent");
    }

    [Fact]
    public async Task Async_method_with_await_foreach_or_await_using_after_AsyncLocal_write_reports_nothing()
    {
        const string Source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Sample;

            internal sealed class AsyncResource : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }

            internal sealed class Consumer
            {
                private static readonly AsyncLocal<string?> Slot = new();

                public async Task ConsumeStreamAsync(IAsyncEnumerable<int> items)
                {
                    Slot.Value = "scoped";
                    await foreach (var _ in items)
                    {
                    }
                }

                public async Task UseResourceAsync()
                {
                    Slot.Value = "scoped";
                    await using var res = new AsyncResource();
                }
            }
            """;

        var diagnostics = await RunAsync(new AsyncAmbientScopeAnalyzer(), Source);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task Concrete_SqlQueriesBase_subclass_ignores_computed_getter_only_string_properties()
    {
        const string Source = """
            namespace Tracon;

            internal abstract partial class SqlQueriesBase
            {
                public string SharedQuery { get; protected set; } = string.Empty;
                public string ComputedHelper => SharedQuery + ";";

                protected SqlQueriesBase()
                {
                    SharedQuery = "SELECT 1";
                }
            }

            internal sealed partial class CustomQueries : SqlQueriesBase
            {
            }
            """;

        var diagnostics = await RunAsync(new SqlQueriesCompletenessAnalyzer(), Source);

        diagnostics.ShouldBeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAsync(
        DiagnosticAnalyzer analyzer,
        params string[] sources)
    {
        var compilation = CSharpCompilation.Create(
            "InternalAnalyzerSubject",
            sources.Select(static s => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Latest))),
            AnalyzerTestHelper.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create(analyzer));

        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }
}
