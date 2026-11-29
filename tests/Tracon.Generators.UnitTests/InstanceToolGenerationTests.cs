using System.Globalization;

namespace Tracon.Generators.UnitTests;

/// <summary>
/// What the generator writes for a <c>[TraconTool]</c> method that is an instance method: a wrapper that
/// finds its target in the call's service scope, registered through the scope wrapper, never through a
/// scope of its own. The run-time behavior of the same output is <see cref="InstanceToolRuntimeTests"/>.
/// </summary>
public sealed class InstanceToolGenerationTests
{
    private const string OrderTools = """
        using System.ComponentModel;
        using System.Threading;
        using System.Threading.Tasks;
        using Tracon;

        namespace MyApp;

        public interface IOrderRepository
        {
            Task<string> GetAsync(string id);
        }

        internal sealed class OrderTools(IOrderRepository orders)
        {
            [TraconTool("get_order", "Gets an order.")]
            public Task<string> GetOrderAsync([Description("The order id.")] string id, CancellationToken cancellationToken)
                => orders.GetAsync(id);
        }
        """;

    [Fact]
    public void An_instance_method_gets_a_wrapper_that_resolves_its_target_from_the_call_scope()
    {
        var result = GeneratorTestHelper.Run(OrderTools);

        result.Diagnostics.ShouldBeEmpty();
        result.OutputErrors().ShouldBeEmpty(string.Join('\n', result.OutputErrors()));

        var wrapper = result.SingleWrapperFile();

        wrapper.ShouldContain("arguments.Services ?? throw new global::System.InvalidOperationException(");
        wrapper.ShouldContain("ServiceProviderServiceExtensions.GetService<global::MyApp.OrderTools>(traconServices)");
        wrapper.ShouldContain("traconTarget ??= new global::MyApp.OrderTools(");
        wrapper.ShouldContain("ServiceProviderServiceExtensions.GetRequiredService<global::MyApp.IOrderRepository>(traconServices)");
        wrapper.ShouldContain("await traconTarget.GetOrderAsync(@id, cancellationToken).ConfigureAwait(false)");
        wrapper.ShouldNotContain("global::MyApp.OrderTools.GetOrderAsync(");
    }

    [Fact]
    public void The_wrapper_never_opens_a_scope_of_its_own()
    {
        // The scope wrapper the registration puts around the tool owns the scope. A second scope in
        // the same call is a second DbContext, and the target would not see the scope the call opened.
        var wrapper = GeneratorTestHelper.Run(OrderTools).SingleWrapperFile();

        wrapper.ShouldNotContain("CreateScope");
        wrapper.ShouldNotContain("CreateAsyncScope");
        wrapper.ShouldNotContain("IServiceScopeFactory");
        wrapper.ShouldNotContain("ActivatorUtilities");
        wrapper.ShouldNotContain("typeof(global::MyApp.OrderTools)");
    }

    [Fact]
    public void An_instance_tool_is_registered_through_AddScopedTool_and_left_out_of_the_singleton_list()
    {
        var aggregate = GeneratorTestHelper.Run(OrderTools).GeneratedFiles()["TraconGeneratedTools.g.cs"];

        aggregate.ShouldContain("global::Tracon.TraconBuilderExtensions.AddScopedTool(");
        aggregate.ShouldContain("new global::Tracon.Generated.GetOrderAsync_");
        aggregate.ShouldContain("options.RequiresApproval = false;");
        aggregate.ShouldContain("options.Effect = (global::Tracon.ToolEffect)0;");
        aggregate.ShouldContain("options.Timeout = null;");
        aggregate.ShouldContain("options.MaxOutputBytes = null;");

        // Create() lists the singleton registrations only; the tool is not among them.
        var create = aggregate[..aggregate.IndexOf("namespace Tracon\n", StringComparison.Ordinal)];
        create.ShouldNotContain("GetOrderAsync_");
    }

    [Fact]
    public void A_static_tool_beside_an_instance_tool_keeps_its_singleton_registration()
    {
        const string Source = """
            using System.ComponentModel;
            using Tracon;

            namespace MyApp;

            internal sealed class InstanceTools
            {
                [TraconTool("instance_tool", "Instance.")]
                public string Get() => "i";
            }

            internal static class StaticTools
            {
                [TraconTool("static_tool", "Static.")]
                public static string Get() => "s";
            }
            """;

        var result = GeneratorTestHelper.Run(Source);

        result.Diagnostics.ShouldBeEmpty();
        result.OutputErrors().ShouldBeEmpty(string.Join('\n', result.OutputErrors()));

        var aggregate = result.GeneratedFiles()["TraconGeneratedTools.g.cs"];
        var create = aggregate[..aggregate.IndexOf("namespace Tracon\n", StringComparison.Ordinal)];

        create.ShouldContain("new(new Get_");
        create.Split("new(new ").Length.ShouldBe(2, "one singleton registration: the static tool");
        aggregate.Split("AddScopedTool(").Length.ShouldBe(2, "one scoped registration: the instance tool");
    }

    [Fact]
    public void An_assembly_with_only_instance_tools_still_gets_an_empty_singleton_list_that_compiles()
    {
        var result = GeneratorTestHelper.Run(OrderTools);

        result.OutputErrors().ShouldBeEmpty(string.Join('\n', result.OutputErrors()));
    }

    [Theory]
    [MemberData(nameof(AcceptedTargets))]
    public void A_concrete_class_with_one_public_constructor_is_a_target(string name, string source)
    {
        var result = GeneratorTestHelper.Run(source);

        result.DiagnosticsWithId("TRC0007").ShouldBeEmpty(name);
        result.Diagnostics.ShouldBeEmpty(name);
        result.OutputErrors().ShouldBeEmpty(name + ": " + string.Join('\n', result.OutputErrors()));
        result.GeneratedFiles().Count.ShouldBe(2, name);
    }

    public static TheoryData<string, string> AcceptedTargets() => new()
    {
        {
            "implicit parameterless constructor",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """
        },
        {
            "positional record",
            """
            using Tracon;
            namespace MyApp;
            public interface IRepo;
            internal sealed record Tools(IRepo Repo)
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """
        },
        {
            "public class",
            """
            using Tracon;
            namespace MyApp;
            public sealed class Tools
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """
        },
        {
            "nested in a non-generic type",
            """
            using Tracon;
            namespace MyApp;
            internal static class Outer
            {
                internal sealed class Tools
                {
                    [TraconTool("t", "Tool.")]
                    public string Get() => "x";
                }
            }
            """
        },
        {
            "one public constructor beside non-public ones and a static constructor",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                static Tools() { }
                public Tools(int count) { }
                private Tools() { }
                internal Tools(string text) { }
                protected Tools(long id) { }

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """
        },
        {
            "optional constructor parameter",
            """
            using Tracon;
            namespace MyApp;
            public interface IClock;
            internal sealed class Tools(IClock? clock = null, int retries = 3)
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """
        },
        {
            "optional constructor parameter of a nullable value type",
            """
            using System;
            using Tracon;
            namespace MyApp;
            internal sealed class Tools(TimeSpan? timeout = null, int? max = null, long? cap = 5)
            {
                [TraconTool("t", "Tool.")]
                public string Get() => (timeout, max, cap).ToString() ?? "x";
            }
            """
        },
        {
            "required member set by the constructor",
            """
            using System.Diagnostics.CodeAnalysis;
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                [SetsRequiredMembers]
                public Tools() => Name = "x";

                public required string Name { get; init; }

                [TraconTool("t", "Tool.")]
                public string Get() => Name;
            }
            """
        },
        {
            "disposable target",
            """
            using System;
            using Tracon;
            namespace MyApp;
            internal sealed class Tools : IDisposable
            {
                public void Dispose() { }

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """
        },
        {
            "async disposable target",
            """
            using System;
            using System.Threading.Tasks;
            using Tracon;
            namespace MyApp;
            internal sealed class Tools : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => default;

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """
        },
    };

    [Theory]
    [MemberData(nameof(RejectedTargets))]
    public void A_type_that_cannot_be_built_from_a_scope_is_reported_as_TRC0007(string name, string source, string reason)
    {
        var result = GeneratorTestHelper.Run(source);

        var diagnostic = result.DiagnosticsWithId("TRC0007").ShouldHaveSingleItem(name);
        diagnostic.Severity.ShouldBe(Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).ShouldContain(reason, customMessage: name);
        result.GeneratedFiles().ShouldBeEmpty(name);
    }

    public static TheoryData<string, string, string> RejectedTargets() => new()
    {
        {
            "abstract class",
            """
            using Tracon;
            namespace MyApp;
            internal abstract class Tools
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "abstract or an interface"
        },
        {
            "interface",
            """
            using Tracon;
            namespace MyApp;
            internal interface ITools
            {
                [TraconTool("t", "Tool.")]
                string Get();
            }
            """,
            "abstract or an interface"
        },
        {
            "generic class",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Tools<T>
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "generic, or nested in a generic type"
        },
        {
            "nested in a generic class",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Outer<T>
            {
                internal sealed class Tools
                {
                    [TraconTool("t", "Tool.")]
                    public string Get() => "x";
                }
            }
            """,
            "generic, or nested in a generic type"
        },
        {
            "struct",
            """
            using Tracon;
            namespace MyApp;
            internal struct Tools
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "the type is a struct"
        },
        {
            "record struct",
            """
            using Tracon;
            namespace MyApp;
            internal readonly record struct Tools(int Id)
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "the type is a struct"
        },
        {
            "two public constructors",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                public Tools() { }
                public Tools(int count) { }

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "2 public constructors, and exactly one is required"
        },
        {
            "no public constructor",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                private Tools() { }
                internal Tools(int count) { }

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "no public constructor"
        },
        {
            "by-reference constructor parameter",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                public Tools(ref int count) { }

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "constructor parameter 'count' is passed by reference"
        },
        {
            "required member the constructor does not set",
            """
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                public required string Name { get; init; }

                [TraconTool("t", "Tool.")]
                public string Get() => Name;
            }
            """,
            "the type has a required member that its constructor does not set"
        },
        {
            "required member inherited from a base class",
            """
            using Tracon;
            namespace MyApp;
            internal abstract class Base
            {
                public required string Name { get; init; }
            }
            internal sealed class Tools : Base
            {
                [TraconTool("t", "Tool.")]
                public string Get() => Name;
            }
            """,
            "the type has a required member that its constructor does not set"
        },
        {
            "ref struct constructor parameter",
            """
            using System;
            using Tracon;
            namespace MyApp;
            internal sealed class Tools
            {
                public Tools(Span<int> items) { }

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """,
            "constructor parameter 'items' has a type that a container cannot supply"
        },
    };

    [Fact]
    public void The_message_names_the_escapes_a_type_that_cannot_be_a_target_has()
    {
        const string Source = """
            using Tracon;

            namespace MyApp;

            internal abstract class Tools
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """;

        var message = GeneratorTestHelper.Run(Source).DiagnosticsWithId("TRC0007").ShouldHaveSingleItem()
            .GetMessage(CultureInfo.InvariantCulture);

        message.ShouldContain("exactly one public constructor");
        message.ShouldContain("make the method 'static'");
        message.ShouldContain("AddScopedTool(");
        message.ShouldNotContain("empty provider");
    }

    [Fact]
    public void An_optional_constructor_parameter_is_asked_of_the_container_without_requiring_it()
    {
        const string Source = """
            using Tracon;

            namespace MyApp;

            public interface IClock;

            internal sealed class Tools(IClock? clock = null, int retries = 3)
            {
                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """;

        var wrapper = GeneratorTestHelper.Run(Source).SingleWrapperFile();

        wrapper.ShouldContain("traconServices.GetService(typeof(global::MyApp.IClock)) is global::MyApp.IClock traconArgument0 ? traconArgument0 : default(global::MyApp.IClock)");
        wrapper.ShouldContain("traconServices.GetService(typeof(int)) is int traconArgument1 ? traconArgument1 : 3");
        wrapper.ShouldNotContain("GetRequiredService");
    }

    [Fact]
    public void A_target_the_generated_code_builds_is_released_after_the_call_and_one_the_container_holds_is_not()
    {
        const string Source = """
            using System;
            using Tracon;

            namespace MyApp;

            internal sealed class Tools : IDisposable
            {
                public void Dispose() { }

                [TraconTool("t", "Tool.")]
                public string Get() => "x";
            }
            """;

        var result = GeneratorTestHelper.Run(Source);
        result.OutputErrors().ShouldBeEmpty(string.Join('\n', result.OutputErrors()));

        var wrapper = result.SingleWrapperFile();

        wrapper.ShouldContain("var traconOwnsTarget = traconTarget is null;");
        wrapper.ShouldContain("finally");
        wrapper.ShouldContain("if (traconOwnsTarget)");
        wrapper.ShouldContain("((global::System.IDisposable)traconTarget).Dispose();");

        // Synchronous method, synchronous release: the body stays a plain ValueTask return.
        wrapper.ShouldNotContain("protected override async");
        wrapper.ShouldContain("return new global::System.Threading.Tasks.ValueTask<object?>(");
    }

    [Fact]
    public void An_async_disposable_target_turns_even_a_synchronous_method_into_an_async_body()
    {
        const string Source = """
            using System;
            using System.Threading.Tasks;
            using Tracon;

            namespace MyApp;

            internal sealed class Tools : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => default;

                [TraconTool("t", "Tool.")]
                public string Get() => "x";

                [TraconTool("n", "Nothing.")]
                public void Nothing() { }
            }
            """;

        var result = GeneratorTestHelper.Run(Source);
        result.OutputErrors().ShouldBeEmpty(string.Join('\n', result.OutputErrors()));

        foreach (var (name, text) in result.GeneratedFiles().Where(static pair => !string.Equals(pair.Key, "TraconGeneratedTools.g.cs", StringComparison.Ordinal)))
        {
            text.ShouldContain("protected override async global::System.Threading.Tasks.ValueTask<object?> InvokeCoreAsync(", customMessage: name);
            text.ShouldContain("await ((global::System.IAsyncDisposable)traconTarget).DisposeAsync().ConfigureAwait(false);", customMessage: name);
            text.ShouldNotContain("new global::System.Threading.Tasks.ValueTask<object?>(", customMessage: name);
        }
    }

    [Fact]
    public void A_target_without_anything_to_release_gets_no_ownership_bookkeeping()
    {
        var wrapper = GeneratorTestHelper.Run(OrderTools).SingleWrapperFile();

        wrapper.ShouldNotContain("traconOwnsTarget");
        wrapper.ShouldNotContain("finally");
    }

    [Fact]
    public void An_argument_that_does_not_bind_fails_before_a_target_is_built()
    {
        // Binding the arguments is cheap and can fail; building the target can open a connection.
        var wrapper = GeneratorTestHelper.Run(OrderTools).SingleWrapperFile();

        wrapper.IndexOf("var @id =", StringComparison.Ordinal)
            .ShouldBeLessThan(wrapper.IndexOf("var traconTarget =", StringComparison.Ordinal));
    }

    [Fact]
    public void A_wrapper_for_a_static_method_is_written_exactly_as_it_was_before_instance_methods_were_accepted()
    {
        const string Source = """
            using System.ComponentModel;
            using System.Threading;
            using System.Threading.Tasks;
            using Tracon;

            namespace MyApp;

            internal static class Tools
            {
                [TraconTool("get_order_status", "Returns the status of an order.", RequiresApproval = true, Effect = ToolEffect.Write, RequiredPermission = "orders.read", TimeoutSeconds = 5, SafeToRepeat = true, MaxOutputBytes = 2048)]
                public static async Task<string> GetOrderStatusAsync([Description("The order number.")] string orderId, [Description("How many.")] int count = 3, CancellationToken cancellationToken = default)
                {
                    await Task.Yield();
                    return orderId;
                }

                [TraconTool("ping", "Pings.")]
                public static string Ping() => "pong";

                [TraconTool("fire", "Fires and forgets.")]
                public static void Fire([Description("The tag.")] string tag) { }

                [TraconTool("later", "Awaits nothing.")]
                public static Task Later() => Task.CompletedTask;
            }
            """;

        var files = GeneratorTestHelper.Run(Source).GeneratedFiles();

        files["TraconGeneratedTools.g.cs"].ShouldBe(StaticToolGolden.Aggregate);
        files["GetOrderStatusAsync_5EF7890FTool.g.cs"].ShouldBe(StaticToolGolden.AsyncWrapper);
        files["Fire_BABAF2C8Tool.g.cs"].ShouldBe(StaticToolGolden.VoidWrapper);
    }
}
