using System.Text.RegularExpressions;

namespace MindAttic.Tickets.Buildup;

/// <summary>One inline code span found on a page: its raw text (the backticks themselves stripped) and the 1-based line it's on.</summary>
public sealed record CrossreadSpan(string Text, int Line);

/// <summary>A code span <see cref="CrossreadIdentifiers.Check"/> couldn't match to a real name: its raw text, the line it's on, and why.</summary>
public sealed record CrossreadSpanIssue(string Text, int Line, string Detail);

/// <summary>
/// The membrane crossread's src-identifier checker (M.TIX-T669, M.TIX-T686), built on <see cref="CrossreadLinks"/>: a
/// membrane joining documents has no build to run, so the only way to verify it today is by hand - check every inline
/// code span on a page against real names in <c>src</c>. This extracts a page's backtick-quoted spans (skipping fenced
/// code blocks: those are samples, not single names) and checks the symbol-shaped ones - a bare identifier, optionally
/// dotted (<c>Foo.Bar</c>), closed with <c>()</c>, or a <c>&lt;...&gt;</c> type argument - against every identifier-shaped
/// token this repo's own tracked source files contain. A span that isn't symbol-shaped (prose, a path, a CLI flag, a
/// whole command line) isn't checked at all - only something that reads as one name is worth crossreading.
/// </summary>
public static partial class CrossreadIdentifiers
{
    /// <summary>A token shorter than this never counts as a real name, nor as one worth flagging - too short to mean
    /// anything on either side of the check.</summary>
    public const int MinLength = 2;

    [GeneratedRegex(@"(`+)([^`]+?)\1")]
    private static partial Regex SpanPattern();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex IdentifierToken();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$")]
    private static partial Regex SymbolShape();

    /// <summary>Every inline code span on a page, one per backtick-delimited run per line (a span never crosses a
    /// line here); a fenced block (a line starting with <c>```</c> or <c>~~~</c> through its matching close) is
    /// skipped entirely - that's a code sample, not a single name to crossread.</summary>
    public static IReadOnlyList<CrossreadSpan> Spans(string markdown)
    {
        var found = new List<CrossreadSpan>();
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            foreach (Match m in SpanPattern().Matches(lines[i]))
                found.Add(new CrossreadSpan(m.Groups[2].Value.Trim(), i + 1));
        }
        return found;
    }

    /// <summary>Every identifier-shaped token (letters, digits and underscores, at least <see cref="MinLength"/> long)
    /// that appears anywhere in <paramref name="repoDir"/>'s own tracked source files (<see cref="SourceFiles.Tracked"/>).
    /// Scanned as plain text, not parsed per language - this repo's own src tree spans several (M.TIX-T627's
    /// <c>source-patterns.json</c>), and build-up tools already read it this leniently elsewhere (<see cref="CodeLedger"/>).</summary>
    public static IReadOnlySet<string> SourceIdentifiers(string repoDir)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in SourceFiles.Tracked(repoDir))
        {
            string text;
            try { text = File.ReadAllText(Path.Combine(repoDir, f.Replace('/', Path.DirectorySeparatorChar))); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (Match m in IdentifierToken().Matches(text))
                if (m.Length >= MinLength) names.Add(m.Value);
        }
        return names;
    }

    /// <summary>Strips a span's trailing <c>()</c> call shape or <c>&lt;...&gt;</c> type argument, down to the bare
    /// (possibly dotted) name underneath.</summary>
    private static string Unwrap(string span)
    {
        var s = span.Trim();
        if (s.EndsWith("()", StringComparison.Ordinal)) s = s[..^2];
        var lt = s.IndexOf('<', StringComparison.Ordinal);
        if (lt >= 0 && s.EndsWith('>')) s = s[..lt];
        return s;
    }

    /// <summary>Whether <paramref name="span"/> reads as one name (see the type summary) rather than prose, a path, a
    /// flag or a whole command line - only a symbol-shaped span is worth checking against src.</summary>
    public static bool IsSymbolShaped(string span)
    {
        var s = Unwrap(span);
        return s.Length >= MinLength && SymbolShape().IsMatch(s);
    }

    /// <summary>
    /// Checks every symbol-shaped inline code span on <paramref name="pagePath"/> (repo-relative, forward slashes)
    /// under <paramref name="repoDir"/> against <paramref name="names"/> (<see cref="SourceIdentifiers"/>): a span
    /// resolves when any of its dot-separated segments is one of them. One <see cref="CrossreadSpanIssue"/> per span
    /// that resolves to none. <paramref name="pagePath"/> itself not existing is its own single issue.
    /// </summary>
    public static IReadOnlyList<CrossreadSpanIssue> Check(string repoDir, string pagePath, IReadOnlySet<string> names)
    {
        var full = Path.Combine(repoDir, pagePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return [new CrossreadSpanIssue(pagePath, 0, $"'{pagePath}' doesn't exist under {repoDir}.")];

        var issues = new List<CrossreadSpanIssue>();
        foreach (var span in Spans(File.ReadAllText(full)))
        {
            if (!IsSymbolShaped(span.Text)) continue;
            var segments = Unwrap(span.Text).Split('.');
            if (!segments.Any(names.Contains))
                issues.Add(new CrossreadSpanIssue(span.Text, span.Line, $"'{span.Text}' doesn't match a name in {repoDir}'s src tree."));
        }
        return issues;
    }
}
