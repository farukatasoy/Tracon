using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>Which tenant scope a call opens.</summary>
internal enum TenantScopeCallKind
{
    /// <summary><c>AmbientTenantScope.Begin(...)</c>: Tracon's own ambient tenant.</summary>
    Ambient,

    /// <summary>The application's own scope: <c>hostTenantScope.Begin(...)</c>, <c>HostScopes?.Begin(...)</c>, <c>HostTenantScopeGuard.TryBegin(...)</c>.</summary>
    Host,
}

/// <summary>One tenant scope call and the member that holds it.</summary>
/// <param name="Member"><c>Type.Member</c>; a nested type is <c>Outer.Inner.Member</c>, a constructor <c>Type..ctor</c>, and an
/// overloaded name carries its parameter types as written (<c>Type.Write(string,int)</c>).</param>
/// <param name="Kind">Which scope the call opens.</param>
internal readonly record struct TenantScopeCall(string Member, TenantScopeCallKind Kind);

/// <summary>
/// Finds the tenant scope calls in C# source by its syntax tree, so a comment, a documentation comment or a string that
/// spells a call is not one.
/// </summary>
/// <remarks>
/// A call belongs to the nearest member around it: a lambda, an anonymous method or a local function is not a member, so
/// a call inside one belongs to the method that holds it. That is where the scope is opened for the work the member runs.
/// </remarks>
internal static partial class TenantScopeCallScanner
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

    /// <summary>The tenant scope calls in <paramref name="source"/>, in source order.</summary>
    /// <param name="source">The text of one C# file.</param>
    /// <returns>Every call with the member that holds it.</returns>
    public static IReadOnlyList<TenantScopeCall> Scan(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source, ParseOptions).GetRoot();

        return root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Select(static invocation => (Invocation: invocation, Kind: KindOf(invocation)))
            .Where(static call => call.Kind is not null && MemberOf(call.Invocation) is not null)
            .Select(static call => new TenantScopeCall(KeyOf(MemberOf(call.Invocation)!), call.Kind!.Value))
            .ToList();
    }

    private static TenantScopeCallKind? KindOf(InvocationExpressionSyntax invocation)
    {
        // receiver.Name(...) or receiver?.Name(...): the receiver of a conditional call is the expression the
        // ConditionalAccessExpression around the member binding tests for null.
        var (receiver, name) = invocation.Expression switch
        {
            MemberAccessExpressionSyntax access => (access.Expression, access.Name.Identifier.ValueText),
            MemberBindingExpressionSyntax binding when ConditionalReceiver(invocation) is { } tested
                => (tested, binding.Name.Identifier.ValueText),
            _ => (null, null),
        };

        if (receiver is null || RightmostName(receiver) is not { } receiverName)
        {
            return null;
        }

        return (receiverName, name) switch
        {
            ("AmbientTenantScope", "Begin") => TenantScopeCallKind.Ambient,
            ("HostTenantScopeGuard", "TryBegin") => TenantScopeCallKind.Host,
            (_, "Begin") when HostScopeReceiver().IsMatch(receiverName.TrimStart('_')) => TenantScopeCallKind.Host,
            _ => null,
        };
    }

    private static ExpressionSyntax? ConditionalReceiver(InvocationExpressionSyntax invocation)
        => invocation.Parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == invocation
            ? conditional.Expression
            : null;

    private static string? RightmostName(ExpressionSyntax expression)
        => expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            _ => null,
        };

    private static MemberDeclarationSyntax? MemberOf(SyntaxNode node)
        => node.Ancestors()
            .OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(static member => member is not BaseTypeDeclarationSyntax and not BaseNamespaceDeclarationSyntax);

    private static string KeyOf(MemberDeclarationSyntax member)
    {
        var types = member.Ancestors()
            .OfType<BaseTypeDeclarationSyntax>()
            .Reverse()
            .Select(static type => type.Identifier.ValueText);

        var name = NameOf(member);

        // An overloaded name would merge two members into one key, and a host call in one would answer for the other.
        if (member.Parent is TypeDeclarationSyntax owner
            && owner.Members.Count(other => string.Equals(NameOf(other), name, StringComparison.Ordinal)) > 1)
        {
            name += $"({ParameterTypes(member)})";
        }

        return string.Join('.', types.Append(name));
    }

    private static string NameOf(MemberDeclarationSyntax member)
        => member switch
        {
            MethodDeclarationSyntax method => method.Identifier.ValueText,
            ConstructorDeclarationSyntax => ".ctor",
            DestructorDeclarationSyntax => "Finalize",
            PropertyDeclarationSyntax property => property.Identifier.ValueText,
            IndexerDeclarationSyntax => "this[]",
            EventDeclarationSyntax @event => @event.Identifier.ValueText,
            OperatorDeclarationSyntax @operator => $"operator {@operator.OperatorToken.ValueText}",
            ConversionOperatorDeclarationSyntax conversion => $"operator {conversion.Type}",
            BaseFieldDeclarationSyntax field => string.Join(',', field.Declaration.Variables.Select(static variable => variable.Identifier.ValueText)),
            _ => member.Kind().ToString(),
        };

    private static string ParameterTypes(MemberDeclarationSyntax member)
    {
        var parameters = member switch
        {
            BaseMethodDeclarationSyntax method => method.ParameterList.Parameters,
            IndexerDeclarationSyntax indexer => indexer.ParameterList.Parameters,
            _ => default,
        };

        return string.Join(',', parameters.Select(static parameter => parameter.Type?.ToString() ?? "?"));
    }

    [GeneratedRegex(@"^[hH]ost\w*Scopes?$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 5000)]
    private static partial Regex HostScopeReceiver();
}
