using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tracon.InternalAnalyzers;

/// <summary>
/// Catches async helpers that open an <c>Activity</c> or <c>AsyncLocal</c>-backed
/// ambient scope meant to outlive the async method or flow back to its caller.
/// </summary>
/// <remarks>
/// <para>
/// An <c>async</c> method runs inside a copy-on-write <see cref="ExecutionContext"/>:
/// writing <see cref="System.Diagnostics.Activity.Current"/> or an
/// <see cref="System.Threading.AsyncLocal{T}"/> flows down to awaited callees inside
/// the same method, never back up to the caller.
/// </para>
/// <para>
/// This analyzer reports <c>TRCI001</c> for two defect shapes inside non-iterator
/// <c>async</c> methods and local functions:
/// </para>
/// <list type="number">
/// <item><description>
/// Opening an <c>Activity</c> or ambient scope (<c>ActivitySource.StartActivity</c>,
/// <c>AmbientTenantScope.Begin</c>, <c>AmbientRunAttributionScope.Begin</c>,
/// <c>AmbientJobAttempt.Begin</c>, <c>SqlStoreContext.LendTransaction</c>) and
/// returning it — directly or through a local variable — to the caller, or leaving
/// it unowned with no subsequent <c>await</c> in the method body.
/// </description></item>
/// <item><description>
/// Writing <c>TraconRunContext.SetCurrent</c>, <c>McpTaskRunAmbient.SetCurrent</c>,
/// or <c>AsyncLocal&lt;T&gt;.Value</c> with no subsequent <c>await</c> in the same
/// <c>async</c> body (outside a <c>finally</c> restoration), where the write cannot
/// reach any awaited work and vanishes on return.
/// </description></item>
/// </list>
/// <para>
/// Async iterators (<c>IAsyncEnumerable&lt;T&gt;</c>) are excluded because they
/// follow their own per-step rewrite contract checked by <c>TRC0501</c>.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AsyncAmbientScopeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [InternalDiagnostics.AsyncHelperAmbientScope];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeMethod, SyntaxKind.MethodDeclaration);
        context.RegisterSyntaxNodeAction(AnalyzeLocalFunction, SyntaxKind.LocalFunctionStatement);
    }

    private static void AnalyzeMethod(SyntaxNodeAnalysisContext context)
    {
        var declaration = (MethodDeclarationSyntax)context.Node;

        if (!declaration.Modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            return;
        }

        SyntaxNode? body = (SyntaxNode?)declaration.Body ?? declaration.ExpressionBody;

        if (body is null)
        {
            return;
        }

        if (context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not IMethodSymbol method ||
            IsAsyncEnumerable(method.ReturnType))
        {
            return;
        }

        AnalyzeAsyncBody(context, method.Name, body);
    }

    private static void AnalyzeLocalFunction(SyntaxNodeAnalysisContext context)
    {
        var declaration = (LocalFunctionStatementSyntax)context.Node;

        if (!declaration.Modifiers.Any(SyntaxKind.AsyncKeyword))
        {
            return;
        }

        SyntaxNode? body = (SyntaxNode?)declaration.Body ?? declaration.ExpressionBody;

        if (body is null)
        {
            return;
        }

        if (context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken) is not IMethodSymbol method ||
            IsAsyncEnumerable(method.ReturnType))
        {
            return;
        }

        AnalyzeAsyncBody(context, method.Name, body);
    }

    private static void AnalyzeAsyncBody(SyntaxNodeAnalysisContext context, string enclosingMethodName, SyntaxNode body)
    {
        var cancellationToken = context.CancellationToken;
        var model = context.SemanticModel;
        var ownNodes = OwnBodyNodes(body).ToList();
        var awaitPositions = CollectAwaitPositions(ownNodes);

        foreach (var node in ownNodes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (node is InvocationExpressionSyntax invocation)
            {
                if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol target)
                {
                    continue;
                }

                if (IsScopedAmbientFactory(target))
                {
                    if (IsOwnedByUsing(invocation, body))
                    {
                        continue;
                    }

                    if (EscapesViaReturn(invocation, body, ownNodes) ||
                        !HasSubsequentAwait(invocation.Span.End, awaitPositions))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            InternalDiagnostics.AsyncHelperAmbientScope,
                            invocation.GetLocation(),
                            enclosingMethodName,
                            FormatTarget(target)));
                    }

                    continue;
                }

                if (IsDirectAmbientSetter(target) &&
                    !IsInsideFinally(invocation, body) &&
                    !HasSubsequentAwait(invocation.Span.End, awaitPositions))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InternalDiagnostics.AsyncHelperAmbientScope,
                        invocation.GetLocation(),
                        enclosingMethodName,
                        FormatTarget(target)));
                }
            }
            else if (node is AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Value" } targetExpr } assignment &&
                     model.GetSymbolInfo(targetExpr, cancellationToken).Symbol is IPropertySymbol { Name: "Value" } property &&
                     IsAsyncLocalType(property.ContainingType) &&
                     !IsInsideFinally(assignment, body) &&
                     !HasSubsequentAwait(assignment.Span.End, awaitPositions))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InternalDiagnostics.AsyncHelperAmbientScope,
                    assignment.GetLocation(),
                    enclosingMethodName,
                    "AsyncLocal<T>.Value"));
            }
        }
    }

    private static IEnumerable<SyntaxNode> OwnBodyNodes(SyntaxNode body)
        => body.DescendantNodes(descendIntoChildren: node =>
            ReferenceEquals(node, body) ||
            node is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax);

    private static int[] CollectAwaitPositions(List<SyntaxNode> ownNodes)
    {
        var positions = new List<int>();

        foreach (var node in ownNodes)
        {
            switch (node)
            {
                case AwaitExpressionSyntax awaitExpr:
                    positions.Add(awaitExpr.SpanStart);
                    break;
                case CommonForEachStatementSyntax { AwaitKeyword.RawKind: not 0 } awaitForEach:
                    positions.Add(awaitForEach.AwaitKeyword.SpanStart);
                    break;
                case LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: not 0 } awaitUsingDecl:
                    positions.Add(awaitUsingDecl.AwaitKeyword.SpanStart);
                    break;
                case UsingStatementSyntax { AwaitKeyword.RawKind: not 0 } awaitUsingStmt:
                    positions.Add(awaitUsingStmt.AwaitKeyword.SpanStart);
                    break;
            }
        }

        return positions.ToArray();
    }

    private static bool HasSubsequentAwait(int position, int[] awaitPositions)
    {
        for (var i = 0; i < awaitPositions.Length; i++)
        {
            if (awaitPositions[i] > position)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOwnedByUsing(InvocationExpressionSyntax invocation, SyntaxNode body)
    {
        for (var current = invocation.Parent; current is not null && !ReferenceEquals(current, body); current = current.Parent)
        {
            if (current is UsingStatementSyntax usingStatement)
            {
                return (usingStatement.Declaration?.Span.Contains(invocation.Span) ?? false) ||
                       (usingStatement.Expression?.Span.Contains(invocation.Span) ?? false);
            }

            if (current is LocalDeclarationStatementSyntax localDecl)
            {
                return !localDecl.UsingKeyword.IsKind(SyntaxKind.None);
            }

            if (current is ReturnStatementSyntax
                or ArrowExpressionClauseSyntax
                or ArgumentSyntax
                or TupleExpressionSyntax
                or InitializerExpressionSyntax)
            {
                return false;
            }
        }

        return false;
    }

    private static bool EscapesViaReturn(InvocationExpressionSyntax invocation, SyntaxNode body, List<SyntaxNode> ownNodes)
    {
        string? assignedLocal = null;

        for (var current = invocation.Parent; current is not null && !ReferenceEquals(current, body); current = current.Parent)
        {
            if (current is ReturnStatementSyntax or ArrowExpressionClauseSyntax)
            {
                return true;
            }

            if (current is VariableDeclaratorSyntax declarator &&
                declarator.Initializer is not null &&
                declarator.Initializer.Span.Contains(invocation.Span))
            {
                assignedLocal = declarator.Identifier.ValueText;
                break;
            }

            if (current is AssignmentExpressionSyntax { Left: IdentifierNameSyntax left } assignment &&
                assignment.Right.Span.Contains(invocation.Span))
            {
                assignedLocal = left.Identifier.ValueText;
                break;
            }
        }

        if (assignedLocal is null)
        {
            return false;
        }

        foreach (var node in ownNodes)
        {
            if (node is ReturnStatementSyntax { Expression: { } expr } &&
                expr.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(id =>
                    string.Equals(id.Identifier.ValueText, assignedLocal, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInsideFinally(SyntaxNode node, SyntaxNode body)
    {
        for (var current = node.Parent; current is not null && !ReferenceEquals(current, body); current = current.Parent)
        {
            if (current is FinallyClauseSyntax)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsScopedAmbientFactory(IMethodSymbol method)
    {
        if (method.ContainingType is not { } containingType)
        {
            return false;
        }

        var fullName = FullName(containingType);

        return (string.Equals(fullName, "System.Diagnostics.ActivitySource", StringComparison.Ordinal) &&
                string.Equals(method.Name, "StartActivity", StringComparison.Ordinal)) ||
               (string.Equals(fullName, "Tracon.AmbientTenantScope", StringComparison.Ordinal) &&
                string.Equals(method.Name, "Begin", StringComparison.Ordinal)) ||
               (string.Equals(fullName, "Tracon.AmbientRunAttributionScope", StringComparison.Ordinal) &&
                string.Equals(method.Name, "Begin", StringComparison.Ordinal)) ||
               (string.Equals(fullName, "Tracon.AmbientJobAttempt", StringComparison.Ordinal) &&
                string.Equals(method.Name, "Begin", StringComparison.Ordinal)) ||
               (string.Equals(fullName, "Tracon.SqlStoreContext", StringComparison.Ordinal) &&
                string.Equals(method.Name, "LendTransaction", StringComparison.Ordinal));
    }

    private static bool IsDirectAmbientSetter(IMethodSymbol method)
    {
        if (method.ContainingType is not { } containingType)
        {
            return false;
        }

        var fullName = FullName(containingType);

        return (string.Equals(fullName, "Tracon.TraconRunContext", StringComparison.Ordinal) &&
                string.Equals(method.Name, "SetCurrent", StringComparison.Ordinal)) ||
               (string.Equals(fullName, "Tracon.McpTaskRunAmbient", StringComparison.Ordinal) &&
                string.Equals(method.Name, "SetCurrent", StringComparison.Ordinal));
    }

    private static bool IsAsyncLocalType(INamedTypeSymbol? type)
        => type is not null &&
           string.Equals(type.OriginalDefinition.ToDisplayString(), "System.Threading.AsyncLocal<T>", StringComparison.Ordinal);

    private static bool IsAsyncEnumerable(ITypeSymbol type)
        => type is INamedTypeSymbol named &&
           string.Equals(named.OriginalDefinition.ToDisplayString(), "System.Collections.Generic.IAsyncEnumerable<T>", StringComparison.Ordinal);

    private static string FullName(ISymbol symbol)
        => symbol.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? $"{ns.ToDisplayString()}.{symbol.Name}"
            : symbol.Name;

    private static string FormatTarget(IMethodSymbol method)
        => method.ContainingType is { } containingType
            ? $"{containingType.Name}.{method.Name}"
            : method.Name;
}
