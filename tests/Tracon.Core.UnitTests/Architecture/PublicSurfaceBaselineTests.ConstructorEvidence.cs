using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Proves the reason of every public constructor entry: the entry names a file where a consumer
/// builds the type, and that file builds it in code.
/// </summary>
/// <remarks>
/// <para>
/// A reason says who builds the type, and the length check alone accepted a reason that named a
/// sample which never built it and a page that never mentioned it. Each entry of
/// <c>public-constructor-baseline.txt</c> therefore carries a typed proof between the key and the
/// reason: <c>&lt;package&gt;:&lt;type&gt; | &lt;kind&gt;:&lt;target&gt; | &lt;reason&gt;</c>.
/// </para>
/// <list type="table">
///   <item><term><c>doc:</c></term><description>A hand-written page under <c>docs-site/src/content/docs/</c>
///   (a generated reference page is not in source control and is refused). Only its C# fences are read.</description></item>
///   <item><term><c>sample:</c></term><description>A <c>.cs</c> file under <c>samples/</c>.</description></item>
///   <item><term><c>attribute:</c></term><description>For an attribute type: a sample file or a page that writes
///   <c>[Name(</c>, with or without the <c>Attribute</c> suffix.</description></item>
/// </list>
/// <para>
/// The proof is <c>new &lt;Name&gt;</c> in code. None of these counts, because none of them shows a
/// reader the type being built: a comment, a string or character literal (regular, verbatim, raw and
/// interpolated), prose, inline code, a fence inside an HTML comment, a target-typed <c>new(...)</c>,
/// an array <c>new Name[...]</c> and a nested type <c>new Name.Inner</c>. The scan is lexical, not a
/// parse: where it misreads, it drops code, which can only make the gate red, never quietly green. A
/// page or sample that moves makes the gate red too: the reason is stale at that moment.
/// </para>
/// </remarks>
public sealed partial class PublicSurfaceBaselineTests
{
    private const string EvidenceLineShape = "<package>:<type> | <kind>:<target> | <reason>";

    private const string SitePageRoot = "docs-site/src/content/docs/";

    private const string SampleRoot = "samples/";

    private const string Reason = "A consumer's own code builds the sample type and hands it to the seam under test.";

    private const string CSharpPage = "```csharp\nvar sample = new Sample();\n```\n";

    // Generated from the XML documentation, the OpenAPI document and CHANGELOG.md; none is in source control.
    private static readonly string[] GeneratedSitePrefixes = ["api/", "http-api/", "reference/changelog.md", "reference/releases/"];

    private static readonly Regex CSharpFenceOpening = new(
        @"^\s*```(?:csharp|cs)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(5));

    [Fact]
    public void Public_constructor_baseline_evidence_is_found_in_the_named_file()
    {
        File.Exists(ConstructorBaselinePath).ShouldBeTrue($"'{ConstructorBaselinePath}' is missing.");

        var failures = EvaluateConstructorEvidence(
            File.ReadAllLines(ConstructorBaselinePath),
            ReadRepositoryFile,
            ReadSiteExampleExceptions());

        failures.ShouldBeEmpty(
            customMessage: $"An entry of the public constructor baseline is not proved by the file it names.{Environment.NewLine}" +
                           $"{string.Join(Environment.NewLine, failures)}{Environment.NewLine}" +
                           $"Each entry is '{EvidenceLineShape}'. Point the proof at a compiled page block or sample that builds the type " +
                           "with 'new <Name>' in code, or write that code; a moved page or sample needs its new path here.");
    }

    [Fact]
    public void Entry_without_an_evidence_field_is_red()
    {
        var failures = Evaluate("Tracon.Abstractions:Tracon.Sample | " + Reason, Files());

        failures.ShouldHaveSingleItem().ShouldContain("no proof field", Case.Sensitive);
    }

    [Theory]
    [InlineData("wiki:guides/sample.md")]
    [InlineData("binder:guides/sample.md")]
    [InlineData("Doc:guides/sample.md")]
    [InlineData("guides/sample.md")]
    public void Unknown_kind_is_red(string evidence)
    {
        var failures = Evaluate(Entry(evidence), Files(("docs-site/src/content/docs/guides/sample.md", CSharpPage)));

        failures.ShouldHaveSingleItem().ShouldContain("kind", Case.Sensitive);
    }

    [Theory]
    [InlineData("doc:guides/missing.md")]
    [InlineData("sample:samples/Missing/Missing.cs")]
    [InlineData("attribute:samples/Missing/Missing.cs")]
    public void Missing_target_file_is_red(string evidence)
    {
        var type = evidence.StartsWith("attribute:", StringComparison.Ordinal) ? "SampleToolAttribute" : "Sample";

        var failures = Evaluate(Entry(evidence, type), Files());

        failures.ShouldHaveSingleItem().ShouldContain("does not exist", Case.Sensitive);
    }

    [Theory]
    [InlineData("doc:")]
    [InlineData("doc:../README.md")]
    [InlineData("doc:guides/../../../../README.md")]
    [InlineData("doc:./guides/sample.md")]
    [InlineData("doc:/etc/sample.md")]
    [InlineData("doc:C:/sample.md")]
    [InlineData(@"doc:guides\sample.md")]
    [InlineData("doc:api/Tracon.Sample.md")]
    [InlineData("doc:http-api/runs.md")]
    [InlineData("doc:reference/releases/1.0.0.md")]
    [InlineData("doc:reference/changelog.md")]
    [InlineData("doc:guides/sample.txt")]
    [InlineData("sample:src/Tracon.Core/Sample.cs")]
    [InlineData("sample:samples/Sample/README.md")]
    [InlineData("sample:samples/../src/Sample.cs")]
    [InlineData("attribute:src/Tracon.Core/Sample.cs")]
    public void Target_outside_its_root_or_generated_is_refused(string evidence)
    {
        var type = evidence.StartsWith("attribute:", StringComparison.Ordinal) ? "SampleToolAttribute" : "Sample";

        // Every in-tree path these targets would resolve to, were the path rule absent, exists and builds the type;
        // a target the rule cannot even resolve ("..", absolute, empty) has no file at all. Either way only the
        // path rule can make the entry red.
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var content = "```csharp\nvar value = new Sample();\n[SampleTool(\"x\")] void M() { }\n```\n";

        foreach (var path in new[]
        {
            "README.md", "docs-site/src/content/docs/guides/sample.md", "docs-site/src/content/docs/api/Tracon.Sample.md",
            "docs-site/src/content/docs/http-api/runs.md", "docs-site/src/content/docs/reference/releases/1.0.0.md",
            "docs-site/src/content/docs/reference/changelog.md", "docs-site/src/content/docs/guides/sample.txt",
            "src/Tracon.Core/Sample.cs", "samples/Sample/README.md", "src/Sample.cs",
        })
        {
            files[path] = content;
        }

        var failures = Evaluate(Entry(evidence, type), files);

        failures.ShouldHaveSingleItem().ShouldContain("target", Case.Sensitive);
    }

    [Fact]
    public void File_that_does_not_build_the_type_is_red()
    {
        var failures = Evaluate(
            Entry("sample:samples/App/Program.cs"),
            Files(("samples/App/Program.cs", "var other = new Unrelated();\nSample? sample = null;\n")));

        failures.ShouldHaveSingleItem().ShouldContain("does not build", Case.Sensitive);
    }

    [Theory]
    [InlineData("// var sample = new Sample();")]
    [InlineData("/// <code>var sample = new Sample();</code>")]
    [InlineData("/* var sample = new Sample(); */")]
    [InlineData("/*\nvar sample = new Sample();\n*/")]
    [InlineData("var other = 1; // then new Sample()")]
    [InlineData("var other = new SampleBuilder();")]
    [InlineData("Sample sample = new();")]
    [InlineData("Sample sample = new(\"value\");")]
    [InlineData("var text = \"var sample = new Sample();\";")]
    [InlineData("var text = \"a \\\" quote, then new Sample()\";")]
    [InlineData("var text = @\"a \"\" quote, then new Sample()\";")]
    [InlineData("var text = $\"{name}: new Sample()\";")]
    [InlineData("var text = $\"{(flag ? \"a\" : \"b\")} new Sample()\";")]
    [InlineData("var text = $@\"{name} new Sample()\";")]
    [InlineData("var text = \"\"\"\nvar sample = new Sample();\n\"\"\";")]
    [InlineData("var text = $$\"\"\"\n{{name}} new Sample()\n\"\"\";")]
    [InlineData("var samples = new Sample[3];")]
    [InlineData("var samples = new Sample [] { };")]
    [InlineData("var samples = new Sample<int>[2];")]
    [InlineData("var inner = new Sample.Inner();")]
    public void Code_that_does_not_name_the_type_after_new_is_not_proof(string code)
    {
        var failures = Evaluate(Entry("sample:samples/App/Program.cs"), Files(("samples/App/Program.cs", code)));

        failures.ShouldHaveSingleItem().ShouldContain("does not build", Case.Sensitive);
    }

    [Theory]
    [InlineData("var sample = new Sample();")]
    [InlineData("var sample = new Sample { Value = 1 };")]
    [InlineData("var sample =\n    new   Sample(\"value\");")]
    [InlineData("var sample = new Sample<int>();")]
    [InlineData("/* setup */ var sample = new Sample(); // built here")]
    [InlineData("var quote = '\"'; var sample = new Sample();")]
    [InlineData("var text = \"a \\\" quote\"; var sample = new Sample();")]
    [InlineData("var text = $\"{map[\"key\"]} done\"; var sample = new Sample();")]
    [InlineData("var text = @\"C:\\temp\\\"; var sample = new Sample();")]
    [InlineData("var url = \"https://example.com\"; var sample = new Sample();")]
    [InlineData("var sample = new Sample<List<int>>();")]
    public void Code_that_builds_the_type_is_proof(string code)
    {
        Evaluate(Entry("sample:samples/App/Program.cs"), Files(("samples/App/Program.cs", code))).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Build it with `new Sample()` in your own code.\n", false)]
    [InlineData("```text\nvar sample = new Sample();\n```\n", false)]
    [InlineData("```json\n{ \"new Sample\": 1 }\n```\n", false)]
    [InlineData("```csharp\n// var sample = new Sample();\n```\n", false)]
    [InlineData("```csharp\nvar sample = new Sample();\n", false)]
    [InlineData("```csharp\nvar sample = new Sample();\n```\n", true)]
    [InlineData("```cs\nvar sample = new Sample();\n```\n", true)]
    [InlineData("  ```csharp title=\"Program.cs\"\n  var sample = new Sample();\n  ```\n", true)]
    [InlineData("```text\nplain\n```\n\n```csharp\nvar sample = new Sample();\n```\n", true)]
    [InlineData("<!--\n```csharp\nvar sample = new Sample();\n```\n-->\n", false)]
    [InlineData("<!-- claim:option X=1 -->\n```csharp\nvar sample = new Sample();\n```\n", true)]
    public void A_page_counts_only_its_csharp_fences(string page, bool proved)
    {
        var failures = Evaluate(
            Entry("doc:guides/sample.md"),
            Files(("docs-site/src/content/docs/guides/sample.md", "# Sample\n\n" + page)));

        if (proved)
        {
            failures.ShouldBeEmpty();
        }
        else
        {
            failures.ShouldHaveSingleItem().ShouldContain("does not build", Case.Sensitive);
        }
    }

    [Theory]
    [InlineData("[SampleTool(\"get_order\", \"Reads an order.\")]")]
    [InlineData("[SampleToolAttribute(\"get_order\", \"Reads an order.\")]")]
    [InlineData("[ SampleTool (\"get_order\", \"Reads an order.\")]")]
    public void Attribute_proof_accepts_the_name_with_and_without_the_suffix(string usage)
    {
        var code = $"public static class Tools\n{{\n    {usage}\n    public static string Get(string id) => id;\n}}\n";

        Evaluate(Entry("attribute:samples/App/Tools.cs", "SampleToolAttribute"), Files(("samples/App/Tools.cs", code)))
            .ShouldBeEmpty();
    }

    [Theory]
    [InlineData("// [SampleTool(\"get_order\", \"Reads an order.\")]")]
    [InlineData("[SampleToolbox(\"get_order\")]")]
    public void Attribute_proof_ignores_comments_and_longer_names(string usage)
    {
        var failures = Evaluate(
            Entry("attribute:samples/App/Tools.cs", "SampleToolAttribute"),
            Files(("samples/App/Tools.cs", usage)));

        failures.ShouldHaveSingleItem().ShouldContain("does not build", Case.Sensitive);
    }

    [Fact]
    public void Attribute_kind_on_a_type_that_is_not_an_attribute_is_red()
    {
        var failures = Evaluate(
            Entry("attribute:samples/App/Tools.cs"),
            Files(("samples/App/Tools.cs", "[Sample(\"x\")] class C { }")));

        failures.ShouldHaveSingleItem().ShouldContain("not an attribute", Case.Sensitive);
    }

    [Fact]
    public void Removing_the_line_that_builds_the_type_turns_the_gate_red()
    {
        const string Line = "        var sample = new Sample { Value = 1 };";
        var withLine = string.Join('\n', "public static class Use", "{", "    public static void Run()", "    {", Line, "    }", "}");
        var withoutLine = withLine.Replace(Line + "\n", string.Empty, StringComparison.Ordinal);

        withoutLine.ShouldNotContain("new Sample", Case.Sensitive);
        Evaluate(Entry("sample:samples/App/Use.cs"), Files(("samples/App/Use.cs", withLine))).ShouldBeEmpty();
        Evaluate(Entry("sample:samples/App/Use.cs"), Files(("samples/App/Use.cs", withoutLine)))
            .ShouldHaveSingleItem().ShouldContain("does not build", Case.Sensitive);
    }

    [Fact]
    public void Reason_after_the_proof_needs_its_full_length()
    {
        var failures = Evaluate(
            "Tracon.Abstractions:Tracon.Sample | sample:samples/App/Program.cs | Too short.",
            Files(("samples/App/Program.cs", "var sample = new Sample();")));

        failures.ShouldHaveSingleItem().ShouldContain("reason shorter than", Case.Sensitive);
    }

    [Fact]
    public void Generic_and_nested_type_names_are_read_by_their_simple_name()
    {
        Evaluate(
                "Tracon.Testing.Contracts.Xunit:Tracon.Testing.Contracts.Storage.Sample<Tracon.Other> | sample:samples/App/Program.cs | " + Reason,
                Files(("samples/App/Program.cs", "var sample = new Sample<Other>();")))
            .ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Baseline_without_entries_is_red(bool withComment)
    {
        string[] lines = withComment ? ["# only a comment", ""] : [];

        EvaluateConstructorEvidence(lines, static _ => null).ShouldHaveSingleItem().ShouldContain("no entries", Case.Sensitive);
    }

    [Fact]
    public void Each_entry_is_judged_on_its_own()
    {
        var failures = EvaluateConstructorEvidence(
            [
                "# header",
                Entry("sample:samples/App/Program.cs"),
                "Tracon.Abstractions:Tracon.Other | sample:samples/App/Program.cs | " + Reason,
            ],
            path => string.Equals(path, "samples/App/Program.cs", StringComparison.Ordinal) ? "var sample = new Sample();" : null);

        failures.ShouldHaveSingleItem().ShouldContain("Tracon.Abstractions:Tracon.Other", Case.Sensitive);
    }

    /// <summary>Checks the proof field of each entry of the public constructor baseline.</summary>
    /// <param name="baselineLines">The lines of the baseline file.</param>
    /// <param name="readFile">Reads a file by its path from the repository root, with forward slashes; <see langword="null"/> when it does not exist.</param>
    /// <returns>One line per failure; empty when every entry is proved.</returns>
    internal static List<string> EvaluateConstructorEvidence(
        IEnumerable<string> baselineLines,
        Func<string, string?> readFile,
        IReadOnlySet<string>? exceptedSiteBlocks = null)
    {
        var failures = new List<string>();
        var entries = 0;

        foreach (var line in baselineLines)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            entries++;

            if (EvaluateEvidenceEntry(line, readFile, exceptedSiteBlocks) is { } failure)
            {
                failures.Add(failure);
            }
        }

        if (entries == 0)
        {
            return ["The public constructor baseline has no entries - the proof gate is never silently green."];
        }

        return failures;
    }

    private static string? EvaluateEvidenceEntry(
        string line,
        Func<string, string?> readFile,
        IReadOnlySet<string>? exceptedSiteBlocks)
    {
        var first = line.IndexOf(" | ", StringComparison.Ordinal);
        var second = first < 0 ? -1 : line.IndexOf(" | ", first + 3, StringComparison.Ordinal);

        if (first <= 0 || second < 0)
        {
            return $"! {(first > 0 ? line[..first].Trim() : line)}: no proof field (expected '{EvidenceLineShape}')";
        }

        var key = line[..first].Trim();
        var evidence = line[(first + 3)..second].Trim();
        var reason = line[(second + 3)..].Trim();

        if (reason.Length < MinimumReasonLength)
        {
            return $"! {key}: reason shorter than {MinimumReasonLength} characters: '{reason}'";
        }

        var colon = evidence.IndexOf(':', StringComparison.Ordinal);
        var kind = colon < 0 ? string.Empty : evidence[..colon];
        var target = colon < 0 ? string.Empty : evidence[(colon + 1)..];
        var typeName = SimpleTypeName(key);

        if (kind is not ("doc" or "sample" or "attribute"))
        {
            return $"! {key}: unknown proof kind in '{evidence}' (the kinds are doc:, sample: and attribute:)";
        }

        if (string.Equals(kind, "attribute", StringComparison.Ordinal) && !typeName.EndsWith("Attribute", StringComparison.Ordinal))
        {
            return $"! {key}: '{typeName}' is not an attribute type; prove it with doc: or sample:";
        }

        if (ResolveEvidencePath(kind, target) is not { } path)
        {
            return $"! {key}: '{evidence}' is not an allowed target - {TargetRule(kind)}";
        }

        if (readFile(path) is not { } content)
        {
            return $"! {key}: '{path}' does not exist - a moved page or sample needs its new path here";
        }

        var pageRelative = path.StartsWith(SitePageRoot, StringComparison.Ordinal)
            ? path[SitePageRoot.Length..]
            : null;
        var code = path.EndsWith(".cs", StringComparison.Ordinal)
            ? StripCommentsAndLiterals(content)
            : StripCommentsAndLiterals(CSharpFences(StripHtmlComments(content), pageRelative, exceptedSiteBlocks));

        var proof = string.Equals(kind, "attribute", StringComparison.Ordinal)
            ? new Regex(
                $@"\[\s*(?:{Regex.Escape(typeName)}|{Regex.Escape(typeName[..^"Attribute".Length])})\s*\(",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5))
            : new Regex(
                // The generic argument list is atomic, so 'new Name<int>[2]' cannot give it back and match as 'new Name'.
                $@"\bnew\s+{Regex.Escape(typeName)}\b(?>(?:\s*<(?:[^<>]|<[^<>]*>)*>)?)(?!\s*[\[.])",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(5));

        return proof.IsMatch(code)
            ? null
            : string.Equals(kind, "attribute", StringComparison.Ordinal)
                ? $"! {key}: '{path}' does not build the type: no '[{typeName[..^"Attribute".Length]}(' outside comments" +
                  (path.EndsWith(".cs", StringComparison.Ordinal) ? string.Empty : " in a C# fence")
                : $"! {key}: '{path}' does not build the type: no 'new {typeName}' outside comments" +
                  (path.EndsWith(".cs", StringComparison.Ordinal) ? string.Empty : " in a C# fence");
    }

    private static string? ResolveEvidencePath(string kind, string target)
    {
        if (target.Length == 0
            || target.Contains('\\', StringComparison.Ordinal)
            || target.StartsWith('/')
            || target.StartsWith('~')
            || (target.Length >= 2 && target[1] == ':')
            || target.Split('/').Any(static segment => segment is "" or "." or ".."))
        {
            return null;
        }

        return kind switch
        {
            "doc" => SitePagePath(target),
            "sample" => SamplePath(target),
            _ => SamplePath(target) ?? (target.StartsWith(SitePageRoot, StringComparison.Ordinal)
                ? SitePagePath(target[SitePageRoot.Length..])
                : null),
        };

        static string? SitePagePath(string page)
            => (page.EndsWith(".md", StringComparison.Ordinal) || page.EndsWith(".mdx", StringComparison.Ordinal))
               && !GeneratedSitePrefixes.Any(prefix => page.StartsWith(prefix, StringComparison.Ordinal))
                ? SitePageRoot + page
                : null;

        static string? SamplePath(string file)
            => file.StartsWith(SampleRoot, StringComparison.Ordinal) && file.EndsWith(".cs", StringComparison.Ordinal)
                ? file
                : null;
    }

    private static string TargetRule(string kind) => kind switch
    {
        "doc" => $"a hand-written .md or .mdx page, relative to {SitePageRoot}, not a generated one ({string.Join(", ", GeneratedSitePrefixes)})",
        "sample" => $"a .cs file under {SampleRoot}, relative to the repository root",
        _ => $"a .cs file under {SampleRoot} or a hand-written page under {SitePageRoot}, relative to the repository root",
    };

    // "Pkg:Ns.Outer.Name<Ns.Arg>" -> "Name": the generic list is cut first, because its arguments carry dots too.
    private static string SimpleTypeName(string key)
    {
        var typeName = key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..];
        var genericStart = typeName.IndexOf('<', StringComparison.Ordinal);

        if (genericStart >= 0)
        {
            typeName = typeName[..genericStart];
        }

        return typeName[(typeName.LastIndexOf('.') + 1)..];
    }

    private static HashSet<string> ReadSiteExampleExceptions()
    {
        var path = Path.Combine(
            RepositoryRoot, "tests", "Tracon.Generators.UnitTests", "SiteExamples", "site-example-exceptions.txt");

        if (!File.Exists(path))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return File.ReadAllLines(path)
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0 && line[0] != '#')
            .Select(static line =>
            {
                var separator = line.IndexOf(" | ", StringComparison.Ordinal);

                return separator >= 0 ? line[..separator].Trim() : line;
            })
            .ToHashSet(StringComparer.Ordinal);
    }

    // The bodies of the C# fences of a Markdown page, one after another. A fence that is never closed is dropped:
    // a page the site build would refuse proves nothing. When a set of non-compiling site example exceptions is
    // supplied, any fence whose page#digest appears in that set is skipped so an uncompiled snippet cannot serve
    // as constructor evidence.
    private static string CSharpFences(
        string page,
        string? pageRelativePath = null,
        IReadOnlySet<string>? exceptedBlocks = null)
    {
        var builder = new StringBuilder();
        var current = (List<string>?)null;
        var indent = 0;
        var inFence = false;

        foreach (var line in page.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (!inFence)
                {
                    inFence = true;

                    if (CSharpFenceOpening.IsMatch(line))
                    {
                        indent = line.Length - line.TrimStart().Length;
                        current = [];
                    }
                    else
                    {
                        current = null;
                    }
                }
                else
                {
                    inFence = false;

                    if (current is not null)
                    {
                        var blockCode = string.Join('\n', current);
                        var isExcepted = pageRelativePath is not null
                            && exceptedBlocks is { Count: > 0 }
                            && exceptedBlocks.Contains($"{pageRelativePath}#{SiteBlockDigest(blockCode)}");

                        if (!isExcepted)
                        {
                            builder.Append(blockCode).Append('\n');
                        }
                    }

                    current = null;
                }

                continue;
            }

            current?.Add(line.Length >= indent ? line[indent..] : line.TrimStart());
        }

        return builder.ToString();
    }

    private static string SiteBlockDigest(string code)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code.ReplaceLineEndings("\n").Trim())))[..8]
            .ToLowerInvariant();

    // Removes the HTML comments of a Markdown page: a fence inside one is not shown to a reader.
    private static string StripHtmlComments(string page)
        => Regex.Replace(page, "<!--.*?(?:-->|$)", " ", RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    // Removes // and /* */ comments and every string and character literal, each replaced by a space. Interpolation
    // holes are dropped with their string: a type built inside one is not a proof a reader sees.
    private static string StripCommentsAndLiterals(string code)
    {
        var builder = new StringBuilder(code.Length);
        var index = 0;

        while (index < code.Length)
        {
            var current = code[index];
            var next = index + 1 < code.Length ? code[index + 1] : '\0';

            if (current == '/' && next == '/')
            {
                while (index < code.Length && code[index] != '\n')
                {
                    index++;
                }
            }
            else if (current == '/' && next == '*')
            {
                var end = code.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? code.Length : end + 2;
                builder.Append(' ');
            }
            else if (current == '\'')
            {
                index = SkipQuoted(code, index + 1, '\'');
                builder.Append(' ');
            }
            else if (StringLiteralStart(code, index) is { } literal)
            {
                index = SkipStringLiteral(code, literal);
                builder.Append(' ');
            }
            else
            {
                builder.Append(current);
                index++;
            }
        }

        return builder.ToString();
    }

    private readonly record struct StringLiteral(int QuoteIndex, bool Verbatim, bool Interpolated);

    // A string literal starts at a quote or at its $ / @ prefix ($"", @"", $@"", @$"", $$"""...).
    private static StringLiteral? StringLiteralStart(string code, int index)
    {
        var position = index;
        var verbatim = false;
        var interpolated = false;

        while (position < code.Length && code[position] is '$' or '@')
        {
            verbatim |= code[position] == '@';
            interpolated |= code[position] == '$';
            position++;
        }

        // A prefix that is not followed by a quote is not a literal ('@' of a verbatim identifier, for example).
        return position < code.Length && code[position] == '"'
            ? new StringLiteral(position, verbatim, interpolated)
            : null;
    }

    private static int SkipStringLiteral(string code, StringLiteral literal)
    {
        var quotes = 0;

        while (literal.QuoteIndex + quotes < code.Length && code[literal.QuoteIndex + quotes] == '"')
        {
            quotes++;
        }

        if (quotes >= 3)
        {
            // A raw string ends at the first run of as many quotes as opened it; its holes need no tracking.
            var run = new string('"', quotes);
            var end = code.IndexOf(run, literal.QuoteIndex + quotes, StringComparison.Ordinal);

            return end < 0 ? code.Length : end + quotes;
        }

        if (quotes == 2)
        {
            return literal.QuoteIndex + 2;
        }

        var index = literal.QuoteIndex + 1;
        var depth = 0;

        while (index < code.Length)
        {
            var current = code[index];

            if (depth > 0)
            {
                // Inside an interpolation hole: code, which may hold strings of its own.
                if (current == '"' || (current is '$' or '@' && StringLiteralStart(code, index) is not null))
                {
                    index = SkipStringLiteral(code, StringLiteralStart(code, index)!.Value);
                    continue;
                }

                depth += current == '{' ? 1 : current == '}' ? -1 : 0;
                index++;
            }
            else if (!literal.Verbatim && current == '\\')
            {
                index += 2;
            }
            else if (literal.Verbatim && current == '"' && index + 1 < code.Length && code[index + 1] == '"')
            {
                index += 2;
            }
            else if (current == '"')
            {
                return index + 1;
            }
            else if (literal.Interpolated && current == '{')
            {
                if (index + 1 < code.Length && code[index + 1] == '{')
                {
                    index += 2;
                }
                else
                {
                    depth = 1;
                    index++;
                }
            }
            else if (!literal.Verbatim && current == '\n')
            {
                // An unterminated regular string ends at its line.
                return index;
            }
            else
            {
                index++;
            }
        }

        return code.Length;
    }

    private static int SkipQuoted(string code, int index, char quote)
    {
        while (index < code.Length && code[index] != quote && code[index] != '\n')
        {
            index += code[index] == '\\' ? 2 : 1;
        }

        return Math.Min(index + 1, code.Length);
    }

    private static string? ReadRepositoryFile(string relativePath)
    {
        var path = Path.Combine(RepositoryRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));

        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private static string Entry(string evidence, string type = "Sample")
        => $"Tracon.Abstractions:Tracon.{type} | {evidence} | {Reason}";

    private static List<string> Evaluate(string line, Dictionary<string, string> files)
        => EvaluateConstructorEvidence([line], path => files.TryGetValue(path, out var content) ? content : null);

    private static Dictionary<string, string> Files(params (string Path, string Content)[] files)
        => files.ToDictionary(static file => file.Path, static file => file.Content, StringComparer.Ordinal);
}
