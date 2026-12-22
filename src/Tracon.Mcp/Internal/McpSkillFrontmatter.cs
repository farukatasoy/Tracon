using System.Globalization;
using System.Text;

namespace Tracon;

/// <summary>
/// Reads the <c>name</c> and <c>description</c> of a <c>SKILL.md</c>'s frontmatter.
/// </summary>
/// <remarks>
/// The reader covers the ways YAML writes a string value: plain (with indented continuation lines), single and
/// double quoted on one line, and the literal and folded block styles. It reads only the two top-level keys and
/// is strict: anything it cannot read for sure is a failure, so a check that depends on it fails closed. A full
/// YAML parser would be a new dependency for two strings.
/// </remarks>
internal static class McpSkillFrontmatter
{
    private const string Fence = "---";

    /// <summary>Reads the two keys.</summary>
    /// <param name="markdown">The <c>SKILL.md</c> text.</param>
    /// <param name="name">The name; <see langword="null"/> on failure.</param>
    /// <param name="description">The description; <see langword="null"/> on failure.</param>
    /// <returns>Whether the file starts with a closed frontmatter block that states both keys once.</returns>
    public static bool TryRead(string markdown, out string? name, out string? description)
    {
        name = null;
        description = null;

        var lines = markdown.ReplaceLineEndings("\n").Split('\n');

        if (!string.Equals(lines[0].TrimStart('\uFEFF').TrimEnd(), Fence, StringComparison.Ordinal))
        {
            return false;
        }

        var end = Array.FindIndex(lines, 1, static line => string.Equals(line.TrimEnd(), Fence, StringComparison.Ordinal));

        if (end < 0)
        {
            return false;
        }

        string? foundName = null;
        string? foundDescription = null;

        for (var index = 1; index < end; index++)
        {
            var line = lines[index];

            // An indented line belongs to the value above it, a comment states nothing.
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == '#')
            {
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);

            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].TrimEnd();

            if (key is not ("name" or "description"))
            {
                continue;
            }

            if (!TryReadValue(lines, ref index, end, line[(colon + 1)..], out var value))
            {
                return false;
            }

            if (string.Equals(key, "name", StringComparison.Ordinal))
            {
                if (foundName is not null)
                {
                    return false;
                }

                foundName = value;
            }
            else
            {
                if (foundDescription is not null)
                {
                    return false;
                }

                foundDescription = value;
            }
        }

        name = foundName;
        description = foundDescription;

        return name is not null && description is not null;
    }

    private static bool TryReadValue(string[] lines, ref int index, int end, string rest, out string value)
    {
        value = string.Empty;

        // "key:value" without a space is not a mapping in YAML.
        if (rest.Length > 0 && rest[0] is not (' ' or '\t'))
        {
            return false;
        }

        var text = rest.Trim();

        return text switch
        {
            ['"', ..] => TryReadDoubleQuoted(text, out value),
            ['\'', ..] => TryReadSingleQuoted(text, out value),
            ['|' or '>', ..] => TryReadBlock(lines, ref index, end, text, out value),
            _ => TryReadPlain(lines, ref index, end, text, out value),
        };
    }

    private static bool TryReadDoubleQuoted(string text, out string value)
    {
        value = string.Empty;
        var builder = new StringBuilder(text.Length);

        for (var position = 1; position < text.Length; position++)
        {
            var character = text[position];

            if (character == '"')
            {
                value = builder.ToString();

                return IsBlankOrComment(text[(position + 1)..]);
            }

            if (character != '\\')
            {
                builder.Append(character);
                continue;
            }

            if (++position >= text.Length)
            {
                return false;
            }

            var escape = text[position];

            if (escape is 'x' or 'u')
            {
                var digits = escape == 'x' ? 2 : 4;

                if (position + digits >= text.Length
                    || !int.TryParse(text.AsSpan(position + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                {
                    return false;
                }

                builder.Append((char)code);
                position += digits;
                continue;
            }

            char? literal = escape switch
            {
                '\\' => '\\',
                '"' => '"',
                '/' => '/',
                ' ' => ' ',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                '0' => '\0',
                'b' => '\b',
                'f' => '\f',
                _ => null,
            };

            if (literal is not { } unescaped)
            {
                return false;
            }

            builder.Append(unescaped);
        }

        // The value goes on past its line.
        return false;
    }

    private static bool TryReadSingleQuoted(string text, out string value)
    {
        value = string.Empty;
        var builder = new StringBuilder(text.Length);

        for (var position = 1; position < text.Length; position++)
        {
            if (text[position] != '\'')
            {
                builder.Append(text[position]);
                continue;
            }

            // Two quotes are one quote; a single one ends the value.
            if (position + 1 < text.Length && text[position + 1] == '\'')
            {
                builder.Append('\'');
                position++;
                continue;
            }

            value = builder.ToString();

            return IsBlankOrComment(text[(position + 1)..]);
        }

        return false;
    }

    private static bool TryReadPlain(string[] lines, ref int index, int end, string first, out string value)
    {
        var builder = new StringBuilder(StripComment(first));
        var breaks = 0;

        while (index + 1 < end && (lines[index + 1].Length == 0 || char.IsWhiteSpace(lines[index + 1][0])))
        {
            var next = lines[++index].Trim();

            if (next.Length == 0)
            {
                breaks++;
                continue;
            }

            if (next[0] == '#')
            {
                break;
            }

            if (builder.Length > 0)
            {
                builder.Append(breaks == 0 ? " " : new string('\n', breaks));
            }

            builder.Append(StripComment(next));
            breaks = 0;
        }

        value = builder.ToString();

        return value.Length > 0;
    }

    private static bool TryReadBlock(string[] lines, ref int index, int end, string header, out string value)
    {
        value = string.Empty;
        var folded = header[0] == '>';
        var chomping = ' ';
        var indent = 0;
        var position = 1;

        while (position < header.Length && header[position] is '+' or '-' or (>= '1' and <= '9'))
        {
            if (header[position] is '+' or '-')
            {
                if (chomping != ' ')
                {
                    return false;
                }

                chomping = header[position];
            }
            else
            {
                if (indent != 0)
                {
                    return false;
                }

                indent = header[position] - '0';
            }

            position++;
        }

        if (!IsBlankOrComment(header[position..]))
        {
            return false;
        }

        var content = new List<string>();

        while (index + 1 < end)
        {
            var line = lines[index + 1];
            var spaces = line.Length - line.TrimStart(' ').Length;

            if (string.IsNullOrWhiteSpace(line))
            {
                content.Add(indent > 0 && line.Length > indent ? line[indent..] : string.Empty);
                index++;
                continue;
            }

            if (indent == 0)
            {
                if (spaces == 0)
                {
                    break;
                }

                indent = spaces;
            }

            if (spaces < indent)
            {
                break;
            }

            content.Add(line[indent..]);
            index++;
        }

        var trailing = 0;

        while (content.Count > 0 && content[^1].Length == 0)
        {
            content.RemoveAt(content.Count - 1);
            trailing++;
        }

        var body = folded ? Fold(content) : string.Join('\n', content);

        value = chomping switch
        {
            '-' => body,
            '+' => body + new string('\n', trailing + 1),
            _ => body.Length > 0 ? body + "\n" : body,
        };

        return true;
    }

    // YAML folding: a line break between two lines at the block's indentation becomes a space, an empty line a
    // line break, and a more indented line keeps its breaks.
    private static string Fold(List<string> lines)
    {
        var builder = new StringBuilder();
        var emptyLines = 0;
        var previousIndented = false;

        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                emptyLines++;
                continue;
            }

            var indented = char.IsWhiteSpace(line[0]);

            if (builder.Length > 0 || emptyLines > 0)
            {
                if (builder.Length > 0 && emptyLines == 0 && !indented && !previousIndented)
                {
                    builder.Append(' ');
                }
                else
                {
                    var breaks = emptyLines + (builder.Length > 0 && (indented || previousIndented) ? 1 : 0);
                    builder.Append('\n', breaks);
                }
            }

            builder.Append(line);
            emptyLines = 0;
            previousIndented = indented;
        }

        return builder.ToString();
    }

    private static string StripComment(string text)
    {
        var comment = text.IndexOf(" #", StringComparison.Ordinal);

        return comment < 0 ? text : text[..comment].TrimEnd();
    }

    private static bool IsBlankOrComment(string rest)
    {
        var trimmed = rest.TrimStart();

        return trimmed.Length == 0 || (trimmed[0] == '#' && trimmed.Length < rest.Length);
    }
}
