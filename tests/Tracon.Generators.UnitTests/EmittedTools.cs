using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Tracon.Generators.UnitTests.InstanceProbes;

namespace Tracon.Generators.UnitTests;

/// <summary>
/// A compilation the generator ran on, emitted and loaded, so what it wrote can be called. The
/// text of the output proves what the generator wrote; this proves what the writing does.
/// </summary>
public sealed class EmittedTools : IDisposable
{
    private static readonly MetadataReference ProbeReference = MetadataReference.CreateFromFile(typeof(ScopedProbe).Assembly.Location);

    private readonly AssemblyLoadContext _context;

    private EmittedTools(AssemblyLoadContext context, Assembly assembly)
    {
        _context = context;
        Assembly = assembly;
    }

    /// <summary>The emitted assembly.</summary>
    public Assembly Assembly { get; }

    /// <summary>
    /// Runs the generator on <paramref name="source"/> with the probe types in reach, then emits and loads the result.
    /// </summary>
    /// <param name="source">The source of the assembly the generator reads.</param>
    /// <returns>The loaded assembly.</returns>
    public static EmittedTools Compile(string source)
    {
        var result = GeneratorTestHelper.Run(source, "InstanceToolSubject", ProbeReference);

        result.Diagnostics.ShouldBeEmpty(string.Join('\n', result.Diagnostics));

        using var stream = new MemoryStream();
        var emit = result.OutputCompilation.Emit(stream);
        emit.Success.ShouldBeTrue(string.Join('\n', emit.Diagnostics.Select(static d => d.ToString())));

        stream.Position = 0;
        var context = new AssemblyLoadContext(nameof(EmittedTools), isCollectible: true);

        return new EmittedTools(context, context.LoadFromStream(stream));
    }

    /// <summary>A type the emitted assembly declares.</summary>
    /// <param name="fullName">The full name of the type.</param>
    /// <returns>The type.</returns>
    public Type Type(string fullName) => Assembly.GetType(fullName, throwOnError: true)!;

    /// <summary>Calls the generated <c>AddGeneratedTools</c> on a builder.</summary>
    /// <param name="builder">The Tracon configuration chain.</param>
    public void AddGeneratedTools(ITraconBuilder builder)
        => Type("Tracon.TraconGeneratedToolsBuilderExtensions")
            .GetMethod("AddGeneratedTools", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [builder]);

    /// <summary>A container that holds the probe log, a scoped probe and every tool the assembly registers.</summary>
    /// <param name="configure">Adds what a test registers on top.</param>
    /// <returns>The container, and the services it was built from.</returns>
    public ServiceProvider BuildProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        var tracon = services.AddTracon();

        services.AddSingleton<ProbeLog>();
        services.AddScoped<ScopedProbe>();
        configure?.Invoke(services);
        AddGeneratedTools(tracon);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });
    }

    /// <inheritdoc />
    public void Dispose() => _context.Unload();
}
