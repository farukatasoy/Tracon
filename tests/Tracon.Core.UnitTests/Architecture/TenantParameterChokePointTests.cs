using System.Text;
using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Every <c>tenant_id</c> command parameter is bound through the canonical
/// choke point.
/// </summary>
/// <remarks>
/// <para>
/// 🚨 The rule: the tenant identifier is matched case-insensitively by
/// normalizing the <em>value</em>. A store that binds the raw value is
/// case-sensitive while the rest of the product is not — the same tenant then
/// reaches two different row sets on PostgreSQL and SQLite, and two tenants
/// reach one row on SQL Server's case-insensitive default collation.
/// </para>
/// <para>
/// This is a gate, not a snapshot, and it exists because the conversion that
/// introduced the rule touched 155 call sites at once. Converting 155 sites by
/// hand makes forgetting the 156th the likeliest way this rule dies — the same
/// class of defect as a hand-repeated sum gaining a term. The gate
/// costs one text scan and closes it permanently.
/// </para>
/// <para>
/// Accepted forms: <c>DbHelpers.AddTenant(...)</c>, which normalizes, or an
/// explicit <see cref="AmbientTenantScope.Normalize"/> /
/// <see cref="AmbientTenantScope.NormalizeOrNull"/> on the same line for the
/// nullable and provider-specific parameter shapes.
/// </para>
/// </remarks>
public sealed class TenantParameterChokePointTests
{
    private static readonly string[] ScanRoots =
    [
        Path.Combine("src", "Tracon.Sql.Shared"),
        Path.Combine("src", "Tracon.PostgreSql"),
        Path.Combine("src", "Tracon.SqlServer"),
        Path.Combine("src", "Tracon.Sqlite"),
    ];

    /// <summary>
    /// A line that names the <c>tenant_id</c> parameter must also fold it.
    /// </summary>
    private static readonly Regex TenantParameterLine = new(
        "\"tenant_id\"",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// The forms that carry the fold. <c>AddTenant</c> applies it inside;
    /// the others apply it on the line itself.
    /// </summary>
    private static readonly string[] AcceptedForms =
    [
        "AddTenant(",
        "AmbientTenantScope.Normalize(",
        "AmbientTenantScope.NormalizeOrNull(",
    ];

    /// <summary>
    /// A form that is accepted in one file only. The retention policy parameter may carry the <c>"*"</c> default
    /// that no other table holds; that fold lives in one helper, so any other file that names it is a second place
    /// where a tenant could be bound as the default.
    /// </summary>
    private static readonly (string File, string Form)[] FileScopedForms =
    [
        ("src/Tracon.Sql.Shared/Internal/DbHelpers.cs", "RetentionPolicyTenant.Normalize("),
    ];

    /// <summary>
    /// The one construct that names the column without binding a value to it:
    /// the run query's column descriptor, which says which table a column is
    /// read from. Kept as a named exception rather than by narrowing the scan
    /// to today's binding shapes — a gate that only knows the shapes it was
    /// written against misses the next one.
    /// </summary>
    private static readonly string[] NotParameterBindings =
    [
        "RunColumnSource.",

        // The retention registry asks the dialect for the text of the tenant condition and names the column it applies to;
        // the value is bound by the retention store through AddTenant.
        "TenantPredicate(",
    ];

    [Fact]
    public void No_store_binds_a_raw_tenant_id_parameter()
    {
        var offenders = new List<string>();

        foreach (var root in ScanRoots)
        {
            var absoluteRoot = Path.Combine(RepositoryRoot, root);

            if (!Directory.Exists(absoluteRoot))
            {
                continue;
            }

            foreach (var file in RepositorySourceSnapshot.EnumerateFiles(absoluteRoot, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(RepositoryRoot, file).Replace('\\', '/');
                var lines = RepositorySourceSnapshot.ReadAllLines(file);

                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];

                    if (!TenantParameterLine.IsMatch(line) || IsAllowed(relative, line))
                    {
                        continue;
                    }

                    offenders.Add($"{relative}:{i + 1}: {line.Trim()}");
                }
            }
        }

        if (offenders.Count == 0)
        {
            return;
        }

        var message = new StringBuilder()
            .AppendLine("A tenant_id command parameter is bound without the canonical fold.")
            .AppendLine("Use DbHelpers.AddTenant(command, value), or AmbientTenantScope.Normalize /")
            .AppendLine("NormalizeOrNull on the same line when the parameter shape needs it.")
            .AppendLine()
            .AppendLine(string.Join(Environment.NewLine, offenders))
            .ToString();

        Assert.Fail(message);
    }

    [Fact]
    public void Only_the_retention_policy_store_binds_the_default_policy_tenant()
    {
        // AddPolicyTenant lets "*" through, the default policy of every tenant. A store that binds a tenant with it
        // would read and write that policy as if "*" were a tenant, and the scan above would not see it: the line
        // never names the parameter.
        var allowed = new[]
        {
            "src/Tracon.Sql.Shared/Internal/DbHelpers.cs",
            "src/Tracon.Sql.Shared/Stores/SqlRetentionPolicyStore.cs",
        };

        var offenders = new List<string>();

        foreach (var root in ScanRoots)
        {
            var absoluteRoot = Path.Combine(RepositoryRoot, root);

            if (!Directory.Exists(absoluteRoot))
            {
                continue;
            }

            foreach (var file in RepositorySourceSnapshot.EnumerateFiles(absoluteRoot, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(RepositoryRoot, file).Replace('\\', '/');

                if (allowed.Contains(relative, StringComparer.Ordinal))
                {
                    continue;
                }

                var lines = RepositorySourceSnapshot.ReadAllLines(file);

                for (var i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Contains("AddPolicyTenant(", StringComparison.Ordinal))
                    {
                        offenders.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
                    }
                }
            }
        }

        offenders.ShouldBeEmpty("AddPolicyTenant binds the '*' default policy; only the retention policy store may call it");
    }

    private static bool IsAllowed(string file, string line)
    {
        // A comment or an XML doc line may name the parameter without binding it.
        var trimmed = line.TrimStart();

        if (trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("///", StringComparison.Ordinal)
            || trimmed.StartsWith('*'))
        {
            return true;
        }

        foreach (var form in AcceptedForms)
        {
            if (line.Contains(form, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var (scopedFile, form) in FileScopedForms)
        {
            if (string.Equals(file, scopedFile, StringComparison.Ordinal) && line.Contains(form, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var form in NotParameterBindings)
        {
            if (line.Contains(form, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string RepositoryRoot { get; } = FindRepositoryRoot();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tracon.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException(
                $"Repository root not found. Searched upwards from '{AppContext.BaseDirectory}' for Tracon.slnx.");
    }
}
