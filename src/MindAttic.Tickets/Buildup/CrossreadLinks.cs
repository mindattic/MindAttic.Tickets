using System.Text.RegularExpressions;

namespace MindAttic.Tickets.Buildup;

/// <summary>One markdown link found on a page: its visible text, raw target exactly as written, and the 1-based line it's on.</summary>
public sealed record CrossreadLink(string Text, string Target, int Line);

/// <summary>A link <see cref="CrossreadLinks.Check"/> couldn't resolve: its raw target, the line it's on, and why.</summary>
public sealed record CrossreadLinkIssue(string Target, int Line, string Detail);

/// <summary>
/// The membrane crossread's link follower (M.TIX-T669, M.TIX-T685): a membrane joining documents has no build to run,
/// so the only way to verify it today is by hand - follow each page's links to their headings. This parses a page's
/// markdown links, resolves each target (no file part means the same page; otherwise a file read relative to the
/// page's own folder) and checks a linked heading (after a <c>#</c>) actually exists there, by a heading's explicit
/// <c>{#id}</c> attribute (pandoc/kramdown style - MindAttic.HouseRules.md's headings use one) or else its GitHub-style
/// auto slug. A link with no heading only needs its file to exist. An external link (a URL scheme, <c>mailto:</c>)
/// is never followed - crossread only vouches for what's inside the repo.
/// </summary>
public static partial class CrossreadLinks
{
    [GeneratedRegex(@"(?<!!)\[([^\]]*)\]\(([^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")]
    private static partial Regex HeadingLinePattern();

    [GeneratedRegex(@"\s*\{#([^}]+)\}\s*$")]
    private static partial Regex ExplicitIdPattern();

    [GeneratedRegex(@"[^\p{L}\p{N}\s_-]")]
    private static partial Regex SlugStripPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SlugSpacePattern();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalSchemePattern();

    /// <summary>Every markdown link in <paramref name="markdown"/>, in document order: not an image (no leading <c>!</c>),
    /// with its text, raw target and 1-based line.</summary>
    public static IReadOnlyList<CrossreadLink> Links(string markdown)
    {
        var found = new List<CrossreadLink>();
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
            foreach (Match m in LinkPattern().Matches(lines[i]))
                found.Add(new CrossreadLink(m.Groups[1].Value, m.Groups[2].Value, i + 1));
        return found;
    }

    /// <summary>Every heading anchor <paramref name="markdown"/> answers to, in document order: its explicit <c>{#id}</c>
    /// when the heading line ends with one, else its GitHub-style auto slug (<see cref="Slugify"/>); a repeat gets the
    /// <c>-1</c>, <c>-2</c>... suffix GitHub's own renderer disambiguates duplicate headings with.</summary>
    public static IReadOnlyList<string> HeadingSlugs(string markdown)
    {
        var slugs = new List<string>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (HeadingLinePattern().Match(line) is not { Success: true } m) continue;
            var text = m.Groups[2].Value;
            var explicitId = ExplicitIdPattern().Match(text);
            var id = explicitId.Success ? explicitId.Groups[1].Value : Slugify(ExplicitIdPattern().Replace(text, ""));
            if (seen.TryGetValue(id, out var n)) { seen[id] = n + 1; slugs.Add($"{id}-{n}"); }
            else { seen[id] = 1; slugs.Add(id); }
        }
        return slugs;
    }

    /// <summary>A heading's GitHub-style auto slug: trimmed and lowercased, anything but a letter, digit, space, hyphen
    /// or underscore stripped, then whitespace runs turned into a single hyphen.</summary>
    public static string Slugify(string heading) =>
        SlugSpacePattern().Replace(SlugStripPattern().Replace(heading.Trim().ToLowerInvariant(), ""), "-");

    /// <summary>
    /// Checks every link on <paramref name="pagePath"/> (repo-relative, forward slashes) under <paramref name="repoDir"/>:
    /// one <see cref="CrossreadLinkIssue"/> per link whose file doesn't exist or whose heading isn't one of that file's
    /// anchors. <paramref name="pagePath"/> itself not existing is its own single issue.
    /// </summary>
    public static IReadOnlyList<CrossreadLinkIssue> Check(string repoDir, string pagePath)
    {
        var full = Path.Combine(repoDir, pagePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return [new CrossreadLinkIssue(pagePath, 0, $"'{pagePath}' doesn't exist under {repoDir}.")];

        var markdown = File.ReadAllText(full);
        var dir = Path.GetDirectoryName(pagePath)?.Replace('\\', '/') ?? "";
        var issues = new List<CrossreadLinkIssue>();
        var headingCache = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string>? HeadingsOf(string relPath)
        {
            if (headingCache.TryGetValue(relPath, out var cached)) return cached;
            var p = Path.Combine(repoDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            var result = File.Exists(p) ? HeadingSlugs(File.ReadAllText(p)) : null;
            headingCache[relPath] = result;
            return result;
        }

        foreach (var link in Links(markdown))
        {
            if (ExternalSchemePattern().IsMatch(link.Target)) continue;
            var target = link.Target;
            var hashAt = target.IndexOf('#', StringComparison.Ordinal);
            var filePart = hashAt < 0 ? target : target[..hashAt];
            var headingPart = hashAt < 0 ? null : target[(hashAt + 1)..];
            var relPath = NormalizeRelative(filePart.Length == 0 ? pagePath : (dir.Length == 0 ? filePart : $"{dir}/{filePart}"));

            var headings = HeadingsOf(relPath);
            if (headings is null)
            {
                issues.Add(new CrossreadLinkIssue(target, link.Line, $"'{relPath}' doesn't exist."));
                continue;
            }
            if (headingPart is { Length: > 0 } && !headings.Contains(headingPart, StringComparer.Ordinal))
                issues.Add(new CrossreadLinkIssue(target, link.Line, $"'{relPath}' has no heading answering to '#{headingPart}'."));
        }
        return issues;
    }

    /// <summary>A <c>/</c>-joined relative path with its <c>.</c> and <c>..</c> segments resolved away.</summary>
    private static string NormalizeRelative(string path)
    {
        var stack = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == ".." && stack.Count > 0 && stack[^1] != "..") stack.RemoveAt(stack.Count - 1);
            else stack.Add(part);
        }
        return string.Join('/', stack);
    }
}
