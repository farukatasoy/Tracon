using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Tracon.SqlProviders.Tests;

/// <summary>
/// No statement sent to SQL Server keeps a tenant with a bare <c>tenant_id = @tenant_id</c>.
/// </summary>
/// <remarks>
/// <para>
/// The default collation of a SQL Server database ignores case and width: the bare equality is true for <c>acme</c> and for
/// the same name written with a full-width <c>a</c>, so a statement for one tenant reaches the rows of the other. The
/// condition that keeps a tenant has one owner, <c>SqlQueriesBase.TenantPredicate</c>, and SQL Server's query set adds a
/// binary comparison of the folded name to it. This test holds every statement to that condition, in parentheses, so that
/// one written by hand is red here and not a silent second way to read another tenant's rows.
/// </para>
/// <para>
/// Two checks. The first reads the text SQL Server is sent: every query of its query set, every data subject target and
/// every retention target. The second reads the C# source of the shared SQL layer and of the SQL Server provider, because
/// a store that writes its own statement is not among the entry points the first check knows. The one equality both
/// allow is the assignment of a run's start, <c>SET tenant_id = @tenant_id</c>: it writes the column, it keeps no row.
/// </para>
/// </remarks>
public sealed class SqlServerTenantPredicateTests
{
    private const string Schema = "tracon";

    /// <summary>A tenant column compared with the parameter, in either order, with its alias or brackets if it has them.</summary>
    private static readonly Regex Equality = new(
        @"(?<column>(?<![\w.\]])(?:\[?\w+\]?\.)?\[?tenant_id\]?)\s*=\s*@tenant_id\b|@tenant_id\s*=\s*(?<reversed>(?:\[?\w+\]?\.)?\[?tenant_id\]?)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(1));

    /// <summary>The assignment of a column in an <c>UPDATE</c>'s <c>SET</c> list.</summary>
    private static readonly Regex Assignment = new(
        @"\bSET\s+$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    /// <summary>A line of C# source that compares the tenant column with the parameter.</summary>
    private static readonly Regex SourceEquality = new(
        @"tenant_id\s*=\s*@tenant_id|@tenant_id\s*=\s*[\w.\[\]]*tenant_id",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    /// <summary>The one equality the source may hold: the assignment of a run's start.</summary>
    private static readonly Regex SourceAssignment = new(
        @"^\s*SET\s+tenant_id\s*=\s*@tenant_id,\s*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    [Fact]
    public void Every_statement_sent_to_SqlServer_keeps_a_tenant_with_the_binary_condition()
    {
        var statements = Statements().ToList();

        statements.Count.ShouldBeGreaterThan(300, "the check must see the query set and both registries, not a handful of texts");

        var findings = statements
            .SelectMany(static statement => Violations(statement.Text).Select(finding => $"{statement.Name}: {finding}"))
            .ToList();

        findings.ShouldBeEmpty(
            "These statements compare tenant_id with @tenant_id on their own. SQL Server's collation calls two tenant names " +
            "that differ in width or case equal, so the statement reaches the rows of the other tenant. Write the condition " +
            "with TenantPredicate(\"<alias.>tenant_id\"):\n" + string.Join("\n", findings));
    }

    [Fact]
    public void The_shared_SQL_and_the_SqlServer_source_hold_no_tenant_equality_but_the_run_start_assignment()
    {
        var root = RepositoryRoot();
        var findings = new List<string>();

        foreach (var directory in new[] { "src/Tracon.Sql.Shared", "src/Tracon.SqlServer" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var lines = File.ReadAllLines(file);

                for (var index = 0; index < lines.Length; index++)
                {
                    if (SourceEquality.IsMatch(lines[index]) && !SourceAssignment.IsMatch(lines[index]))
                    {
                        findings.Add($"{Path.GetRelativePath(root, file)}:{index + 1}: {lines[index].Trim()}");
                    }
                }
            }
        }

        findings.ShouldBeEmpty(
            "A statement in the shared SQL layer or the SQL Server provider writes the tenant condition by hand. Use " +
            "TenantPredicate (the query set's member, or SqlDialect's for a statement built outside it):\n" +
            string.Join("\n", findings));
    }

    [Fact]
    public void The_check_flags_a_raw_equality()
    {
        // The check is tested itself, so a pattern that finds nothing cannot pass the two tests above.
        Violations("SELECT * FROM tracon.runs WHERE tenant_id = @tenant_id;").ShouldNotBeEmpty();
        Violations("SELECT * FROM tracon.runs AS r WHERE r.tenant_id = @tenant_id AND r.id = @id;").ShouldNotBeEmpty();
        Violations("SELECT * FROM tracon.runs AS r WHERE @tenant_id = r.tenant_id;").ShouldNotBeEmpty();
        Violations("SELECT * FROM tracon.runs WHERE [tenant_id]=@tenant_id;").ShouldNotBeEmpty();

        // The binary condition without its parentheses changes meaning next to an OR.
        Violations(
            "SELECT * FROM tracon.runs WHERE @tenant_id IS NULL OR tenant_id = @tenant_id AND LOWER(tenant_id COLLATE Latin1_General_BIN2) = @tenant_id COLLATE Latin1_General_BIN2;")
            .ShouldNotBeEmpty();

        // A binary condition on another column than the equality's is not the tenant's condition.
        Violations(
            "SELECT * FROM tracon.runs AS r WHERE (r.tenant_id = @tenant_id AND LOWER(s.tenant_id COLLATE Latin1_General_BIN2) = @tenant_id COLLATE Latin1_General_BIN2);")
            .ShouldNotBeEmpty();
    }

    [Fact]
    public void The_check_passes_the_condition_of_the_query_set_and_the_run_start_assignment()
    {
        var queries = new SqlServerQueries(Schema);

        Violations($"SELECT * FROM tracon.runs AS r WHERE {queries.TenantPredicate("r.tenant_id")};").ShouldBeEmpty();
        Violations($"SELECT * FROM tracon.jobs WHERE (@tenant_id IS NULL OR {queries.TenantPredicate("tenant_id")});").ShouldBeEmpty();
        Violations("UPDATE tracon.runs SET tenant_id     = @tenant_id,\n agent_name = @agent_name WHERE id = @id;").ShouldBeEmpty();

        queries.TenantPredicate("tenant_id").ShouldStartWith("(");
        queries.TenantPredicate("tenant_id").ShouldEndWith(")");
    }

    /// <summary>The tenant equalities of a statement that are not the binary condition in parentheses, nor an assignment.</summary>
    private static List<string> Violations(string text)
    {
        var findings = new List<string>();

        if (text.Contains("TenantPredicate(", StringComparison.Ordinal))
        {
            // A call written into a string that is not interpolated reaches the server as text.
            findings.Add("the text holds the call TenantPredicate( itself; the string it is written in is not interpolated");
        }

        foreach (Match match in Equality.Matches(text))
        {
            if (match.Groups["reversed"].Success)
            {
                findings.Add(match.Value);
                continue;
            }

            var lineStart = text.LastIndexOf('\n', Math.Max(match.Index - 1, 0)) + 1;

            if (Assignment.IsMatch(text[lineStart..match.Index]))
            {
                continue;
            }

            var column = match.Groups["column"].Value;
            var expected = $"({column} = @tenant_id AND LOWER({column} COLLATE Latin1_General_BIN2) = @tenant_id COLLATE Latin1_General_BIN2)";

            if (match.Index == 0 || text[match.Index - 1] != '(' || string.CompareOrdinal(text, match.Index - 1, expected, 0, expected.Length) != 0)
            {
                findings.Add(match.Value);
            }
        }

        return findings;
    }

    /// <summary>Every text SQL Server is sent for a tenant: the query set, the data subject targets, the retention targets.</summary>
    private static IEnumerable<(string Name, string Text)> Statements()
    {
        var queries = new SqlServerQueries(Schema);

        foreach (var property in queries.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(static property => property.PropertyType == typeof(string) && property.GetIndexParameters().Length == 0))
        {
            yield return (property.Name, (string?)property.GetValue(queries) ?? string.Empty);
        }

        // The registries are compiled into every provider assembly; the SQL Server copy takes the SQL Server dialect.
        var assembly = typeof(SqlServerQueries).Assembly;
        var dialect = new SqlServerDialect(Schema);

        var dataSubjects = assembly.GetType("Tracon.DataSubjectTargetRegistry", throwOnError: true)!;
        var resolveDataSubject = dataSubjects.GetMethod("Resolve", BindingFlags.Public | BindingFlags.Static)!;
        var dataSubjectTargets = (IEnumerable<string>)dataSubjects.GetProperty("ExportTargets")!.GetValue(null)!;

        foreach (var target in dataSubjectTargets.Concat((IEnumerable<string>)dataSubjects.GetProperty("EraseTargets")!.GetValue(null)!).Distinct(StringComparer.Ordinal))
        {
            var resolved = (ITuple)resolveDataSubject.Invoke(null, [dialect, target])!;

            yield return ($"DataSubject:{target}", (string)resolved[1]!);
        }

        var retention = assembly.GetType("Tracon.RetentionTargetRegistry", throwOnError: true)!;
        var resolveRetention = retention.GetMethod("Resolve", BindingFlags.Public | BindingFlags.Static)!;

        // The workflow session content target deletes no rows and has no definition here: its statements are the retention
        // store's own, which the source check reads.
        foreach (var target in RetentionTargets.All.Where(static target => !string.Equals(target, RetentionTargets.WorkflowSessionContent, StringComparison.Ordinal)))
        {
            var definition = resolveRetention.Invoke(null, [dialect, target])!;

            foreach (var property in definition.GetType().GetProperties().Where(static property => property.PropertyType == typeof(string)))
            {
                yield return ($"Retention:{target}.{property.Name}", (string?)property.GetValue(definition) ?? string.Empty);
            }
        }
    }

    private static string RepositoryRoot()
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
