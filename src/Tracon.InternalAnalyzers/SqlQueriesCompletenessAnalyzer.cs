using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Tracon.InternalAnalyzers;

/// <summary>
/// Verifies at compile time that every concrete subclass of <c>Tracon.SqlQueriesBase</c>
/// assigns every public string query property declared on <c>SqlQueriesBase</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SqlQueriesCompletenessAnalyzer : DiagnosticAnalyzer
{
    private const string SqlQueriesBaseFullName = "Tracon.SqlQueriesBase";

    private static readonly ImmutableDictionary<string, ImmutableHashSet<string>> ExemptByProvider =
        ImmutableDictionary<string, ImmutableHashSet<string>>.Empty
            .Add("SqliteQueries", ImmutableHashSet.Create(StringComparer.Ordinal, "UpgradeMigrationsTable"));

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [InternalDiagnostics.MissingSqlDialectQuery];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(StartCompilation);
    }

    private static void StartCompilation(CompilationStartAnalysisContext startContext)
    {
        var baseType = startContext.Compilation.GetTypeByMetadataName(SqlQueriesBaseFullName);

        if (baseType is null)
        {
            return;
        }

        var requiredProperties = new List<IPropertySymbol>();

        foreach (var member in baseType.GetMembers())
        {
            if (member is IPropertySymbol property &&
                property.DeclaredAccessibility == Accessibility.Public &&
                !property.IsStatic &&
                property.SetMethod is not null &&
                property.Parameters.Length == 0 &&
                property.Type.SpecialType == SpecialType.System_String)
            {
                requiredProperties.Add(property);
            }
        }

        if (requiredProperties.Count == 0)
        {
            return;
        }

        var concreteSubclasses = new ConcurrentBag<INamedTypeSymbol>();
        var assignedByType = new ConcurrentDictionary<INamedTypeSymbol, ConcurrentDictionary<string, byte>>(SymbolEqualityComparer.Default);

        startContext.RegisterSymbolAction(symbolContext =>
        {
            if (symbolContext.Symbol is INamedTypeSymbol type &&
                type.TypeKind == TypeKind.Class &&
                !type.IsAbstract &&
                InheritsFrom(type, baseType))
            {
                concreteSubclasses.Add(type);
            }
        }, SymbolKind.NamedType);

        startContext.RegisterOperationAction(operationContext =>
        {
            var assignment = (ISimpleAssignmentOperation)operationContext.Operation;

            if (assignment.Target is not IPropertyReferenceOperation propertyRef)
            {
                return;
            }

            var targetProperty = propertyRef.Property;

            if (!SymbolEqualityComparer.Default.Equals(targetProperty.ContainingType, baseType))
            {
                return;
            }

            if (operationContext.ContainingSymbol.ContainingType is not INamedTypeSymbol enclosingType)
            {
                return;
            }

            if (!SymbolEqualityComparer.Default.Equals(enclosingType, baseType) &&
                !InheritsFrom(enclosingType, baseType))
            {
                return;
            }

            var set = assignedByType.GetOrAdd(
                enclosingType,
                static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));

            set[targetProperty.Name] = 0;
        }, OperationKind.SimpleAssignment);

        startContext.RegisterCompilationEndAction(endContext =>
        {
            assignedByType.TryGetValue(baseType, out var baseAssigned);

            foreach (var subclass in concreteSubclasses)
            {
                endContext.CancellationToken.ThrowIfCancellationRequested();

                assignedByType.TryGetValue(subclass, out var subclassAssigned);

                var exempt = ExemptByProvider.TryGetValue(subclass.Name, out var providerExempt)
                    ? providerExempt
                    : ImmutableHashSet<string>.Empty;

                var location = subclass.Locations.FirstOrDefault(static loc => loc.IsInSource) ?? Location.None;

                foreach (var property in requiredProperties)
                {
                    if (exempt.Contains(property.Name) ||
                        (baseAssigned is not null && baseAssigned.ContainsKey(property.Name)) ||
                        (subclassAssigned is not null && subclassAssigned.ContainsKey(property.Name)))
                    {
                        continue;
                    }

                    endContext.ReportDiagnostic(Diagnostic.Create(
                        InternalDiagnostics.MissingSqlDialectQuery,
                        location,
                        subclass.Name,
                        property.Name));
                }
            }
        });
    }

    private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }
        }

        return false;
    }
}
