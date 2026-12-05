; Unshipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
TRCI001 | Tracon.Internal | Warning | An async method opens an ambient scope or activity without owning its disposal in the same body
TRCI002 | Tracon.Internal | Warning | A SQL dialect query class leaves a SqlQueriesBase property unassigned
