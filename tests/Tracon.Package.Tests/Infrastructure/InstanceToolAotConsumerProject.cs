namespace Tracon.Package.Tests.Infrastructure;

/// <summary>
/// Writes a standalone, Native-AOT-published consumer project whose one tool is an INSTANCE method, taken from a
/// real <c>PackageReference</c>: proves what a generator unit test cannot - that the code written for an instance
/// method (the lookup in the call's scope and the <c>new</c> expression over the constructor) needs no reflection
/// once trimmed, and that the registration through the scope wrapper runs in the published executable.
/// </summary>
internal static class InstanceToolAotConsumerProject
{
    public const string ExitedOkPrefix = "OK ";

    /// <param name="version">The packed version of every Tracon package (shared across the solution).</param>
    /// <param name="directory">Target directory; must already exist.</param>
    public static async Task WriteAsync(string version, string directory)
    {
        await TemplateFixture.WriteLocalNuGetConfigAsync(directory);

        await File.WriteAllTextAsync(Path.Combine(directory, "Consumer.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <InvariantGlobalization>true</InvariantGlobalization>
                <PublishAot>true</PublishAot>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Tracon.Core" Version="{version}" />
              </ItemGroup>

            </Project>
            """);

        await File.WriteAllTextAsync(Path.Combine(directory, "LedgerTools.cs"), """
            using System.ComponentModel;
            using Tracon;

            namespace Consumer;

            /// <summary>A scoped dependency: a new one for every tool call.</summary>
            internal sealed class Ledger
            {
                /// <summary>Gets the identity of this ledger.</summary>
                public Guid Id { get; } = Guid.NewGuid();
            }

            /// <summary>
            /// An instance tool. The container does not hold it: the generated code builds it from its one
            /// public constructor, taking the ledger from the scope of the call.
            /// </summary>
            internal sealed class LedgerTools
            {
                private readonly Ledger _ledger;

                /// <summary>Creates the tool object of one call.</summary>
                /// <param name="ledger">The ledger of the call.</param>
                public LedgerTools(Ledger ledger) => _ledger = ledger;

                /// <summary>Looks an order up on the ledger of this call.</summary>
                /// <param name="orderId">The order number.</param>
                /// <returns>The order number and the ledger that answered.</returns>
                [TraconTool("ledger_lookup", "Looks an order up on the ledger of this call.")]
                public string Lookup([Description("The order number.")] string orderId)
                    => string.Concat(orderId, " via ", _ledger.Id.ToString("N"));
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(directory, "Program.cs"), """
            using System.Text.Json;
            using Consumer;
            using Microsoft.Extensions.AI;
            using Microsoft.Extensions.DependencyInjection;
            using Tracon;

            var services = new ServiceCollection();

            // A factory registration, not AddScoped<Ledger>(): the type is only ever made here, and a strict
            // analyzer reads a type that nothing visibly instantiates as dead code.
            services.AddScoped(_ => new Ledger());
            services.AddTracon().AddGeneratedTools();

            await using var provider = services.BuildServiceProvider();

            var registration = provider.GetServices<TraconToolRegistration>()
                .Single(r => string.Equals(r.Function.Name, "ledger_lookup", StringComparison.Ordinal));
            var tool = (AIFunction)registration.Function;

            var first = await tool.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal) { ["orderId"] = JsonDocument.Parse("\"A\"").RootElement });
            var second = await tool.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal) { ["orderId"] = JsonDocument.Parse("\"B\"").RootElement });

            var firstText = first?.ToString() ?? string.Empty;
            var secondText = second?.ToString() ?? string.Empty;

            if (!firstText.StartsWith("A via ", StringComparison.Ordinal) || !secondText.StartsWith("B via ", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected tool results: {firstText} / {secondText}");
            }

            // Two calls, two scopes, two ledgers.
            if (string.Equals(firstText["A via ".Length..], secondText["B via ".Length..], StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Both calls saw the same ledger.");
            }

            Console.WriteLine($"OK {firstText} | {secondText}");
            """);
    }
}
