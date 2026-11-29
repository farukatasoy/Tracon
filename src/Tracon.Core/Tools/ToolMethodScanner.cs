using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Finds methods marked with <see cref="TraconToolAttribute"/> on a type and
/// converts them to <see cref="AIFunction"/> instances.
/// </summary>
/// <remarks>
/// <para>
/// Scanning uses reflection. Every caller is therefore marked with
/// <see cref="RequiresUnreferencedCodeAttribute"/> and
/// <see cref="RequiresDynamicCodeAttribute"/>; warnings are propagated rather
/// than suppressed. Applications targeting AOT should use
/// <see cref="TraconBuilderExtensions.AddTool(ITraconBuilder, AIFunction, Action{ToolRegistrationOptions})"/>.
/// </para>
/// <para>
/// A static method binds directly. An instance method is called on an object that every call resolves
/// from its own service scope, or builds from that scope when the container does not hold it; the
/// registration wraps it in <see cref="ScopedAIFunction"/> for that scope (see
/// <see cref="ScannedTool.CreateRegistration"/>). Microsoft Agent Framework passes an empty provider as
/// <see cref="AIFunctionArguments.Services"/>, which is why the scope has to come from Tracon. The type
/// that holds an instance method must be a concrete, non-generic class with exactly one public
/// constructor; a type that is not is refused during <see cref="Scan"/>, the earliest run-time point,
/// with the text of the build diagnostic the source generator reports for the same mistake.
/// </para>
/// </remarks>
internal static class ToolMethodScanner
{
    /// <summary>Finds marked methods and converts them to tool registrations.</summary>
    /// <param name="type">The type to scan.</param>
    /// <returns>The discovered tools, each able to create its registration.</returns>
    /// <exception cref="TraconException">
    /// No marked methods exist, or a marked method cannot convert to a tool.
    /// </exception>
    [RequiresUnreferencedCode("Tool scanning uses reflection; method metadata can be removed from trimmed applications.")]
    [RequiresDynamicCode("Tool scanning can require run-time code generation.")]
    public static List<ScannedTool> Scan(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        const BindingFlags Flags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        var tools = new List<ScannedTool>();

        foreach (var method in type.GetMethods(Flags))
        {
            var attribute = method.GetCustomAttribute<TraconToolAttribute>(inherit: false);

            if (attribute is null)
            {
                continue;
            }

            tools.Add(new ScannedTool(CreateFunction(type, method, attribute), isScoped: !method.IsStatic, attribute));
        }

        if (tools.Count == 0)
        {
            throw new TraconException(
                $"Type '{type.FullName}' has no methods marked with [TraconTool]. " +
                "Mark methods to expose as tools, or register each one with `AddTool(...)`.");
        }

        return tools;
    }

    [RequiresUnreferencedCode("Tool scanning uses reflection; method metadata can be removed from trimmed applications.")]
    [RequiresDynamicCode("Tool scanning can require run-time code generation.")]
    private static AIFunction CreateFunction(Type type, MethodInfo method, TraconToolAttribute attribute)
    {
        if (method.IsGenericMethodDefinition)
        {
            throw new TraconException(
                $"Method '{type.FullName}.{method.Name}' is marked with [TraconTool] but is generic. " +
                "Tool methods cannot be generic; write a concrete wrapper method.");
        }

        var options = new AIFunctionFactoryOptions
        {
            Name = attribute.Name ?? method.Name,
            Description = attribute.Description,
        };

        if (!method.IsStatic)
        {
            if (TargetProblem(type) is { } problem)
            {
                throw new TraconException(
                    $"Method '{type.FullName}.{method.Name}' is an instance method, but its target object cannot be created: {problem}. " +
                    "Every call resolves the target from its own service scope, or builds it from the scope when the container does not hold it, " +
                    "so its type must be a concrete, non-generic class with exactly one public constructor. " +
                    "Fix the type, make the method `static`, or register the tool by hand with `AddScopedTool(AIFunctionFactory.Create(...))`.");
            }

            // Read for its name, description and schema only: every call binds the method to the object
            // it resolved for that call (InstanceMethodAIFunction), so this one never runs.
            var template = AIFunctionFactory.Create(
                method,
                static _ => throw new InvalidOperationException("A tool's metadata function is never invoked."),
                options);

            return new InstanceMethodAIFunction(template, method, options, type);
        }

        return AIFunctionFactory.Create(method, target: null, options);
    }

    /// <summary>
    /// A <c>required</c> member (declared on the type or on a base class) has to be set by an object initializer or by a
    /// constructor marked <c>[SetsRequiredMembers]</c>. Reflection would build the object without setting it and
    /// run the tool on a half-made one, so the type is refused as the source generator refuses it.
    /// </summary>
    private static bool HasRequiredMemberLeftUnset(Type type, ConstructorInfo constructor)
    {
        if (constructor.IsDefined(typeof(System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute), inherit: false))
        {
            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsDefined(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), inherit: false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Why <paramref name="type"/> cannot be the target of an instance tool method, or
    /// <see langword="null"/> when it can. The source generator applies the same rule at build time and
    /// the reasons are worded the same.
    /// </summary>
    [RequiresUnreferencedCode("Tool scanning uses reflection; constructor metadata can be removed from trimmed applications.")]
    private static string? TargetProblem(Type type)
    {
        if (type.IsValueType)
        {
            return "the type is a struct";
        }

        if (type.IsAbstract)
        {
            return "the type is abstract or an interface";
        }

        for (var current = type; current is not null; current = current.DeclaringType)
        {
            if (current.IsGenericType)
            {
                return "the type is generic, or nested in a generic type";
            }
        }

        var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);

        if (constructors.Length == 0)
        {
            return "the type has no public constructor";
        }

        if (constructors.Length > 1)
        {
            return $"the type has {constructors.Length} public constructors, and exactly one is required";
        }

        if (HasRequiredMemberLeftUnset(type, constructors[0]))
        {
            return "the type has a required member that its constructor does not set";
        }

        foreach (var parameter in constructors[0].GetParameters())
        {
            var parameterType = parameter.ParameterType;

            if (parameterType.IsByRef)
            {
                return $"constructor parameter '{parameter.Name}' is passed by reference";
            }

            if (parameterType.IsPointer || parameterType.IsFunctionPointer || parameterType.IsByRefLike)
            {
                return $"constructor parameter '{parameter.Name}' has a type that a container cannot supply";
            }
        }

        return null;
    }
}
