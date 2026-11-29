using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Tracon.Generators;

/// <summary>How a target object the generated code builds itself is released after the call.</summary>
internal enum TargetDisposal
{
    /// <summary>The type holds nothing to release.</summary>
    None,

    /// <summary>The type implements <c>IDisposable</c>.</summary>
    Sync,

    /// <summary>The type implements <c>IAsyncDisposable</c>.</summary>
    Async,
}

/// <summary>One parameter of a target type's constructor, resolved from the call's service scope.</summary>
/// <param name="TypeDisplay">The fully qualified type the container is asked for.</param>
/// <param name="IsOptional">The parameter has a default value, so a missing registration is not an error.</param>
/// <param name="DefaultLiteral">The source text of the default value; set only when <paramref name="IsOptional"/> is true.</param>
internal sealed record TargetConstructorParameter(string TypeDisplay, bool IsOptional, string? DefaultLiteral);

/// <summary>
/// The type an instance tool method belongs to: what the generated code needs to resolve it from the
/// call's service scope, or to build it when the container does not hold it.
/// </summary>
/// <remarks>Carries no Roslyn symbol, so it takes part in the incremental generator's cache.</remarks>
internal sealed record ToolTargetModel(
    string TypeDisplay,
    EquatableArray<TargetConstructorParameter> Parameters,
    TargetDisposal Disposal);

/// <summary>Decides whether a type can be the target of an instance tool method.</summary>
/// <remarks>
/// The rule is the one the reflection path applies (<c>AddToolsFrom</c>) with the same reason text:
/// a concrete, non-generic class with exactly one public constructor whose parameters a container can supply.
/// </remarks>
internal static class ToolTargetAnalyzer
{
    private const string DisposableDisplay = "global::System.IDisposable";
    private const string AsyncDisposableDisplay = "global::System.IAsyncDisposable";

    /// <summary>Reads the target model of <paramref name="type"/>.</summary>
    /// <param name="type">The type that declares the instance tool method.</param>
    /// <param name="problem">Why the type cannot be a target; empty when the result is not <see langword="null"/>.</param>
    /// <returns>The model, or <see langword="null"/> when the type cannot be a target.</returns>
    public static ToolTargetModel? TryCreate(INamedTypeSymbol type, out string problem)
    {
        problem = string.Empty;

        if (type.TypeKind == TypeKind.Struct)
        {
            problem = "the type is a struct";
            return null;
        }

        if (type.IsAbstract)
        {
            problem = "the type is abstract or an interface";
            return null;
        }

        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsGenericType)
            {
                problem = "the type is generic, or nested in a generic type";
                return null;
            }
        }

        var constructors = type.InstanceConstructors
            .Where(static constructor => constructor.DeclaredAccessibility == Accessibility.Public)
            .ToList();

        if (constructors.Count == 0)
        {
            problem = "the type has no public constructor";
            return null;
        }

        if (constructors.Count > 1)
        {
            problem = $"the type has {constructors.Count} public constructors, and exactly one is required";
            return null;
        }

        var parameters = ImmutableArray.CreateBuilder<TargetConstructorParameter>();

        foreach (var parameter in constructors[0].Parameters)
        {
            if (parameter.RefKind != RefKind.None)
            {
                problem = $"constructor parameter '{parameter.Name}' is passed by reference";
                return null;
            }

            if (parameter.Type is IPointerTypeSymbol or IFunctionPointerTypeSymbol ||
                parameter.Type.IsRefLikeType ||
                parameter.Type.TypeKind is TypeKind.TypeParameter or TypeKind.Dynamic or TypeKind.Error)
            {
                problem = $"constructor parameter '{parameter.Name}' has a type that a container cannot supply";
                return null;
            }

            var typeDisplay = parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            parameters.Add(parameter.HasExplicitDefaultValue
                ? new TargetConstructorParameter(typeDisplay, IsOptional: true, DefaultLiteral: DefaultLiteral(parameter, typeDisplay))
                : new TargetConstructorParameter(typeDisplay, IsOptional: false, DefaultLiteral: null));
        }

        return new ToolTargetModel(
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            parameters.ToImmutable(),
            ClassifyDisposal(type));
    }

    private static string DefaultLiteral(IParameterSymbol parameter, string typeDisplay)
        => parameter.ExplicitDefaultValue is null
            ? $"default({typeDisplay})"
            : ParameterTypeValidator.RenderDefaultValueLiteral(parameter.ExplicitDefaultValue, parameter.Type);

    private static TargetDisposal ClassifyDisposal(INamedTypeSymbol type)
    {
        var disposal = TargetDisposal.None;

        foreach (var implemented in type.AllInterfaces)
        {
            var display = implemented.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            if (string.Equals(display, AsyncDisposableDisplay, StringComparison.Ordinal))
            {
                // A type with both releases asynchronously: that is the form a caller awaiting it expects.
                return TargetDisposal.Async;
            }

            if (string.Equals(display, DisposableDisplay, StringComparison.Ordinal))
            {
                disposal = TargetDisposal.Sync;
            }
        }

        return disposal;
    }
}
