using Microsoft.CodeAnalysis;

namespace Tracon.InternalAnalyzers;

/// <summary>
/// Diagnostic descriptors for Tracon's repository-internal build-time analyzers.
/// </summary>
internal static class InternalDiagnostics
{
    private const string Category = "Tracon.Internal";

    public static readonly DiagnosticDescriptor AsyncHelperAmbientScope = new(
        "TRCI001",
        "An async method opens an ambient scope without owning its lifetime",
        "Async method '{0}' calls '{1}' without owning its disposal or restoration in the same body. Because an async method runs on a copy-on-write ExecutionContext, ambient state written here cannot flow back to the caller. Open the scope in the caller's own body (or use a synchronous helper).",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Ambient scopes (ActivitySource.StartActivity, Ambient*Scope.Begin, SqlStoreContext.LendTransaction, TraconRunContext.SetCurrent, AsyncLocal<T>.Value) opened inside an async method must be disposed or restored in that same method's body.");

    public static readonly DiagnosticDescriptor MissingSqlDialectQuery = new(
        "TRCI002",
        "SQL dialect query table leaves a query property unassigned",
        "SQL query class '{0}' does not assign SqlQueriesBase property '{1}'. Unassigned queries stay empty until runtime; assign '{1}' in '{0}' or build it in SqlQueriesBase.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Every concrete subclass of Tracon.SqlQueriesBase must ensure every public string query property is assigned during construction.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);
}
