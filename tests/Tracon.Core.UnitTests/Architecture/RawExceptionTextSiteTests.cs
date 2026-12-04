using System.Text;
using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Enforces the raw-exception-text ratchet: every place <c>src/</c> writes a
/// caught, non-<see cref="TraconException"/> exception's own text toward a
/// persistent field or an external response has to be named, in a tracked
/// baseline, with a reason for why the site is safe.
/// </summary>
/// <remarks>
/// <para>
/// The defect this guards was closed once before in exactly one place
/// (<c>an earlier defect</c>, the <c>IRunInputStore</c> path) and reopened in 21
/// others: a foreign exception's message can carry
/// a request detail, an internal URL, a <c>host:port</c>, or a partial
/// credential the exception's own producer put there, and nothing short of a
/// human reviewing every new write site catches the next one.
/// </para>
/// <para>
/// This is a ratchet, not a snapshot - the same contract as
/// <see cref="AmbientWriteSiteTests"/>: <c>raw-exception-text-baseline.txt</c>
/// lists every <c>&lt;path&gt;:&lt;method&gt;</c> the scan finds today, one
/// entry per method. A NEW entry fails the test; a LOST entry fails it too, so
/// the baseline cannot go stale in the other direction. Refresh after a
/// reviewed change:
/// <c>TRACON_RAW_EXCEPTION_TEXT_REFRESH=1 dotnet test tests/Tracon.Core.UnitTests -c Release</c>.
/// </para>
/// <para>
/// The scan is line-based, not symbol resolution, and deliberately narrow: it
/// flags a <c>.Message</c> reference textually inside a <c>catch (Exception</c>
/// block (with or without a <c>when</c> filter) - the shape every one of the 21
/// vakas had. A <c>catch</c> naming a specific, non-<see cref="TraconException"/>
/// type (for example <c>catch (HttpRequestException ex)</c>) is NOT the shape
/// this scan targets; those sites were reviewed individually
/// and are expected to route through <c>SafeErrorText</c> or a narrower,
/// already-reviewed exemption rather than appear here. The block's end is
/// found by indentation (this repo's Allman brace style keeps a block's
/// closing brace at the same indent as the <c>catch</c> line that opens it),
/// not by full brace-balance tracking, so a `$"...{ }..."` interpolation
/// inside the block cannot confuse it the way brace counting would.
/// </para>
/// <para>
/// A third shape needs no <c>catch</c>: a provider's <c>ErrorContent</c> carries a
/// message the adapter wrote, and a method that takes one and reads its <c>.Message</c> puts that text toward a
/// record the same way. The scan reports a method whose signature names <c>ErrorContent</c> and whose body (up to
/// the next line at the signature's own indent) reads <c>.Message</c>.
/// </para>
/// </remarks>
public sealed class RawExceptionTextSiteTests
{
    private const string RefreshEnvVar = "TRACON_RAW_EXCEPTION_TEXT_REFRESH";

    private static readonly Regex CatchException = new(
        @"^\s*catch\s*\(\s*Exception\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// A run event draft: its initializer writes to the event table, the stream
    /// and every sink, so it is a persistent write site even outside any
    /// <c>catch</c> (the workflow event mapper put an executor's
    /// exception message into <c>ExecutorFailed</c> from a pattern match).
    /// </summary>
    private static readonly Regex RunEventDraftCreation = new(
        @"\bnew\s+RunEventDraft\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex ErrorContentToken = new(
        @"\bErrorContent\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>A member name written straight against its parameter list, so a tuple return type is not taken for it.</summary>
    private static readonly Regex MemberNameAgainstParen = new(
        @"(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:<[^>(]*>)?\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex AccessModifierLine = new(
        @"^\s*(?:\[[^\]]*\]\s*)*(?:public|private|protected|internal)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex MethodNameBeforeParen = new(
        @"(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>(]*>)?\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    [Fact]
    public void Raw_exception_text_sites_match_the_baseline()
    {
        var actual = Scan(RepositoryRoot);

        if (string.Equals(Environment.GetEnvironmentVariable(RefreshEnvVar), "1", StringComparison.Ordinal))
        {
            WriteBaseline(actual);
        }

        File.Exists(BaselinePath).ShouldBeTrue(
            $"'{BaselinePath}' is missing. Generate it with {RefreshEnvVar}=1 (see the class remarks).");

        var baseline = ReadBaseline();
        var failures = new List<string>();

        foreach (var site in actual)
        {
            if (!baseline.ContainsKey(site))
            {
                failures.Add($"+ {site}: new raw-exception-text site, not in the baseline");
            }
        }

        foreach (var site in baseline.Keys)
        {
            if (!actual.Contains(site))
            {
                failures.Add($"- {site}: no longer writes raw exception text, refresh the baseline");
            }
        }

        failures.Sort(StringComparer.Ordinal);

        failures.ShouldBeEmpty(
            customMessage: $"The raw-exception-text baseline is stale.{Environment.NewLine}" +
                           $"{string.Join(Environment.NewLine, failures)}{Environment.NewLine}" +
                           $"A site that is genuinely safe (a caught exception whose OWN message is ours, or one " +
                           $"that never reaches a persistent field or external response) is refreshed into the " +
                           $"baseline with a reason of at least 40 characters. A new leak is closed with " +
                           $"SafeErrorText.ForPersistence instead: " +
                           $"{RefreshEnvVar}=1 dotnet test tests/Tracon.Core.UnitTests -c Release");
    }

    /// <summary>
    /// Regression coverage for the scan itself, isolated from the real
    /// repository tree: a <c>catch (Exception</c> block that references
    /// <c>.Message</c> has to be reported as one site, named by the method
    /// that encloses the <c>catch</c>.
    /// </summary>
    [Fact]
    public void Scan_reports_a_method_whose_catch_block_references_Message()
    {
        var directory = Directory.CreateTempSubdirectory("tracon-raw-exception-text-test");

        try
        {
            File.WriteAllText(
                Path.Combine(directory.FullName, "Sample.cs"),
                """
                namespace Sample;

                public sealed class Widget
                {
                    private void DoWork()
                    {
                        try
                        {
                            Explode();
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            Store(exception.Message);
                        }
                    }
                }
                """);

            var actual = Scan(directory.FullName);

            actual.ShouldContain(site => string.Equals(site, "Sample.cs:DoWork", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A run event draft that writes an exception's own message is a site even
    /// when no <c>catch</c> is near it — the shape of the workflow event
    /// mapper.
    /// </summary>
    [Fact]
    public void Scan_reports_a_run_event_draft_that_references_Message()
    {
        var directory = Directory.CreateTempSubdirectory("tracon-raw-exception-text-test");

        try
        {
            File.WriteAllText(
                Path.Combine(directory.FullName, "Sample.cs"),
                """
                namespace Sample;

                public static class Mapper
                {
                    public static object Map(object workflowEvent)
                        => workflowEvent switch
                        {
                            ExecutorFailedEvent failed => new RunEventDraft(RunEventType.ExecutorFailed)
                            {
                                Text = failed.ExecutorId,
                                Payload = failed.Data?.Message,
                            },
                            _ => null,
                        };

                    public static object Other(RunError error)
                        => new RunEventDraft(RunEventType.RunFailed) { Text = error.Type };
                }
                """);

            Scan(directory.FullName).ShouldBe(new[] { "Sample.cs:Map" });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A method that takes an <c>ErrorContent</c> and reads its <c>.Message</c> is a site with no <c>catch</c> near
    /// it, whether the body is a block or an expression, whatever the return type, and the scan stops at the end of
    /// that method: a neighbour that reads another <c>.Message</c> is not reported for it.
    /// </summary>
    [Fact]
    public void Scan_reports_a_method_that_reads_the_message_of_an_ErrorContent()
    {
        var directory = Directory.CreateTempSubdirectory("tracon-raw-exception-text-test");

        try
        {
            File.WriteAllText(
                Path.Combine(directory.FullName, "Sample.cs"),
                """
                namespace Sample;

                internal static class Notice
                {
                    private static (string Text, string Payload) Block(ErrorContent error, int limit)
                    {
                        var code = error.ErrorCode;

                        return (code, error.Message);
                    }

                    private static string Expression(
                        ErrorContent error)
                        => error.Message;

                    private static string OnlyTheCode(ErrorContent error)
                        => error.ErrorCode;

                    private static string Neighbour(Problem problem)
                        => problem.Message;
                }
                """);

            Scan(directory.FullName).ShouldBe(new[] { "Sample.cs:Block", "Sample.cs:Expression" });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A <c>catch</c> naming a specific, non-<c>Exception</c> type is not the
    /// shape this scan targets, even when it references <c>.Message</c>.
    /// </summary>
    [Fact]
    public void Scan_ignores_a_catch_block_naming_a_specific_type()
    {
        var directory = Directory.CreateTempSubdirectory("tracon-raw-exception-text-test");

        try
        {
            File.WriteAllText(
                Path.Combine(directory.FullName, "Sample.cs"),
                """
                namespace Sample;

                public sealed class Widget
                {
                    private void DoWork()
                    {
                        try
                        {
                            Explode();
                        }
                        catch (TraconException exception)
                        {
                            Store(exception.Message);
                        }
                    }
                }
                """);

            Scan(directory.FullName).ShouldBeEmpty();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static SortedSet<string> Scan(string root)
    {
        var sites = new SortedSet<string>(StringComparer.Ordinal);
        var srcRoot = Path.Combine(root, "src");
        var scanRoot = Directory.Exists(srcRoot) ? srcRoot : root;

        foreach (var file in RepositorySourceSnapshot.EnumerateFiles(scanRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var lines = RepositorySourceSnapshot.ReadAllLines(file);

            for (var i = 0; i < lines.Length; i++)
            {
                if (RunEventDraftCreation.IsMatch(lines[i]) &&
                    DraftInitializerReferencesMessage(lines, i) &&
                    FindEnclosingMethod(lines, i) is { } draftMethod)
                {
                    sites.Add($"{relative}:{draftMethod}");
                }

                if (AccessModifierLine.IsMatch(lines[i]) &&
                    SignatureNamesErrorContent(lines, i) &&
                    BodyReferencesMessage(lines, i) &&
                    MemberNameAgainstParen.Match(lines[i]) is { Success: true } errorMember)
                {
                    sites.Add($"{relative}:{errorMember.Groups["name"].Value}");
                }

                if (!CatchException.IsMatch(lines[i]))
                {
                    continue;
                }

                var blockEnd = FindBlockEnd(lines, i, IndentOf(lines[i]));
                var referencesMessage = false;

                for (var j = i; j <= blockEnd && j < lines.Length; j++)
                {
                    var trimmed = lines[j].TrimStart();

                    if (trimmed.StartsWith("///", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (lines[j].Contains(".Message", StringComparison.Ordinal))
                    {
                        referencesMessage = true;
                        break;
                    }
                }

                if (!referencesMessage)
                {
                    continue;
                }

                var method = FindEnclosingMethod(lines, i);

                if (method is not null)
                {
                    sites.Add($"{relative}:{method}");
                }
            }
        }

        return sites;
    }

    /// <summary>
    /// Whether the object initializer of a <c>new RunEventDraft(...)</c> on
    /// <paramref name="lineIndex"/> references <c>.Message</c>. The initializer
    /// is either on the same line (<c>{ Text = ... }</c>) or opens on the next
    /// line with a lone <c>{</c> and closes at the same indent.
    /// </summary>
    private static bool DraftInitializerReferencesMessage(string[] lines, int lineIndex)
    {
        var line = lines[lineIndex];
        var creation = RunEventDraftCreation.Match(line).Index;

        if (line.IndexOf('{', creation) is var open and >= 0)
        {
            var close = line.IndexOf('}', open);
            var body = close > open ? line[open..close] : line[open..];

            return body.Contains(".Message", StringComparison.Ordinal);
        }

        if (lineIndex + 1 >= lines.Length || !lines[lineIndex + 1].TrimStart().StartsWith('{'))
        {
            return false;
        }

        var indent = IndentOf(lines[lineIndex + 1]);

        for (var j = lineIndex + 2; j < lines.Length; j++)
        {
            if (lines[j].TrimStart().StartsWith('}') && IndentOf(lines[j]) == indent)
            {
                return false;
            }

            var trimmed = lines[j].TrimStart();

            if (!trimmed.StartsWith("//", StringComparison.Ordinal) &&
                lines[j].Contains(".Message", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the member that starts on <paramref name="lineIndex"/> is a method (it has a parameter list) whose
    /// signature names <c>ErrorContent</c>. A signature that wraps is read up to its body: the first line that is a
    /// lone <c>{</c>, holds <c>=&gt;</c> or ends a statement.
    /// </summary>
    private static bool SignatureNamesErrorContent(string[] lines, int lineIndex)
    {
        var signature = new StringBuilder();

        for (var j = lineIndex; j < lines.Length && j <= lineIndex + 6; j++)
        {
            var trimmed = lines[j].Trim();

            if (j > lineIndex && string.Equals(trimmed, "{", StringComparison.Ordinal))
            {
                break;
            }

            signature.Append(' ').Append(trimmed);

            if (trimmed.Contains("=>", StringComparison.Ordinal) || trimmed.EndsWith(';'))
            {
                break;
            }
        }

        var text = signature.ToString();

        return text.Contains('(', StringComparison.Ordinal) && ErrorContentToken.IsMatch(text);
    }

    /// <summary>
    /// Whether the body of the member that starts on <paramref name="signatureIndex"/> reads <c>.Message</c>. The
    /// body runs to the next line, past the opening brace, whose indent is not deeper than the signature's: Allman
    /// braces and a member that follows both sit at that indent.
    /// </summary>
    private static bool BodyReferencesMessage(string[] lines, int signatureIndex)
    {
        var indent = IndentOf(lines[signatureIndex]);
        var openedBlock = false;

        for (var j = signatureIndex + 1; j < lines.Length; j++)
        {
            var trimmed = lines[j].Trim();

            if (trimmed.Length == 0)
            {
                continue;
            }

            if (!openedBlock && IndentOf(lines[j]) == indent && string.Equals(trimmed, "{", StringComparison.Ordinal))
            {
                openedBlock = true;
                continue;
            }

            if (IndentOf(lines[j]) <= indent)
            {
                return false;
            }

            if (!trimmed.StartsWith("//", StringComparison.Ordinal) &&
                lines[j].Contains(".Message", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int IndentOf(string line)
    {
        var count = 0;

        while (count < line.Length && line[count] == ' ')
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Finds the line index of the <c>catch</c> block's closing brace. This
    /// repo's Allman brace style keeps a block's opening AND closing brace at
    /// the same indent as the statement that opens it, so the search does not
    /// need full brace-balance tracking - it only has to find the first line
    /// below the <c>catch</c> whose trimmed content is <c>}</c> at the same
    /// indent. If the shape is not found (a formatting style this scan does
    /// not expect), it falls back to the end of the file, which only makes
    /// the scan MORE inclusive, never less.
    /// </summary>
    private static int FindBlockEnd(string[] lines, int catchLineIndex, int catchIndent)
    {
        // A `catch` clause's `when (...)` filter can span several lines (a multi-condition
        // guard, one clause per line); the opening brace is whichever line after those is
        // just "{". The search is capped so a catch this scan does not expect (no filter,
        // no brace at all) falls through to the inclusive-fallback below instead of running away.
        var i = catchLineIndex + 1;
        var scanned = 0;

        while (i < lines.Length && !string.Equals(lines[i].Trim(), "{", StringComparison.Ordinal) && scanned < 20)
        {
            i++;
            scanned++;
        }

        if (i >= lines.Length || !string.Equals(lines[i].Trim(), "{", StringComparison.Ordinal))
        {
            return lines.Length - 1;
        }

        i++;

        while (i < lines.Length)
        {
            if (string.Equals(lines[i].Trim(), "}", StringComparison.Ordinal) && IndentOf(lines[i]) == catchIndent)
            {
                return i;
            }

            i++;
        }

        return lines.Length - 1;
    }

    /// <summary>
    /// Walks upward from a catch site to the nearest signature line. Line-based
    /// on purpose - a symbol-resolving scan would need a full compilation, and
    /// this gate has to stay fast and dependency-free.
    /// </summary>
    private static string? FindEnclosingMethod(string[] lines, int catchLineIndex)
    {
        for (var i = catchLineIndex; i >= 0; i--)
        {
            var line = lines[i];

            if (!AccessModifierLine.IsMatch(line) || !line.Contains('(', StringComparison.Ordinal))
            {
                continue;
            }

            var match = MethodNameBeforeParen.Match(line);

            if (match.Success)
            {
                return match.Groups["name"].Value;
            }
        }

        return null;
    }

    private static Dictionary<string, string> ReadBaseline()
    {
        var baseline = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var line in File.ReadLines(BaselinePath))
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var separator = line.IndexOf('|');

            separator.ShouldBeGreaterThan(0, $"Malformed baseline line: '{line}'");

            var site = line[..separator].Trim();
            var reason = line[(separator + 1)..].Trim();

            reason.Length.ShouldBeGreaterThanOrEqualTo(
                40,
                $"'{site}' carries a reason shorter than 40 characters: '{reason}'.");

            baseline[site] = reason;
        }

        return baseline;
    }

    private static void WriteBaseline(SortedSet<string> actual)
    {
        var existing = File.Exists(BaselinePath) ? ReadBaseline() : [];
        var builder = new StringBuilder();

        builder.AppendLine("# Generated by RawExceptionTextSiteTests. Refresh:");
        builder.AppendLine($"#   {RefreshEnvVar}=1 dotnet test tests/Tracon.Core.UnitTests -c Release");
        builder.AppendLine("# One line per <path>:<method>. The reason is at least 40 characters and explains");
        builder.AppendLine("# why the site is safe (a caught exception whose OWN message is ours, or one that");
        builder.AppendLine("# never reaches a persistent field or external response). New entries this refresh");
        builder.AppendLine("# added carry a placeholder reason that MUST be replaced by hand.");

        foreach (var site in actual)
        {
            var reason = existing.GetValueOrDefault(site, "REPLACE ME - explain why this site is safe, in 40+ characters");
            builder.Append(site).Append(" | ").Append(reason).AppendLine();
        }

        File.WriteAllText(BaselinePath, builder.ToString());
    }

    private static string RepositoryRoot { get; } = FindRepositoryRoot();

    private static string BaselinePath { get; } = Path.Combine(
        RepositoryRoot,
        "tests",
        "Tracon.Core.UnitTests",
        "Architecture",
        "raw-exception-text-baseline.txt");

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
