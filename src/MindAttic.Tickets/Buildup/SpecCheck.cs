using System.Text.RegularExpressions;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Buildup;

/// <summary>One ticket cited in a repo's docs/SPEC.md "## 4." section (M.TIX-T535): its ID, the status word right
/// after it ("built" or an "MS-n" id - the only two forms this lenient reading recognizes), and the line it's on.</summary>
public sealed record SpecCitation(string Id, string Status, int Line);

/// <summary>One way a repo's docs/SPEC.md §4 and its ticket tree disagree (M.TIX-T535): its kind, the ticket it's
/// about (null when it's the citation itself that's wrong), and what's wrong.</summary>
public sealed record SpecDrift(string Kind, string? Id, string Detail);

/// <summary>
/// The SPEC drift check (M.TIX-T535), read-only: never writes the SPEC or the tree. docs/SPEC.md's §4 ("## 4.
/// Requirements") names the finished product's epics, features and stories, each with its ticket ID and a status
/// ("built" or the milestone that delivers it); as tickets are filed, closed or dropped after the SPEC was last hand-
/// edited, the two drift apart. This reads §4 leniently - by the shape of each line, not a strict grammar - and
/// reports: an ID cited that doesn't resolve to a ticket here; a tree epic, feature or story (not wont-do) that isn't
/// cited anywhere; a status that disagrees (SPEC says built but the ticket is open, or names a milestone it isn't on);
/// and a wont-do ticket still listed. A full renderer that regenerates §4 from the tree while preserving hand-written
/// prose is deliberately a separate, later story: the hand-written formats this was checked against (MindAttic.Tickets,
/// KnowYourMech, Mods.GTFO.SkipDrop, MindAttic.Vault) already vary enough between repos (same-line vs. next-line
/// prose, bare "Task"/"Story" bullets beside bold "**Sx.y.z**" ones, a status like "built (M.TIX-T186, T195)" citing
/// absorbed tickets this reading doesn't try to parse) that writing it back out safely needs its own design pass.
/// </summary>
public static partial class SpecCheck
{
    public const string DanglingId = "dangling-spec-id", MissingFromSpec = "missing-from-spec",
        StatusMismatch = "spec-status-mismatch", WontDoListed = "wont-do-still-listed";

    /// <summary>The line shapes read as citing a ticket: an epic or feature heading, a bold "**Sx.y.z" story bullet, or
    /// a bare Task/Story (singular or plural) bullet. Anything else in §4 (prose, tables, other headings) is ignored.</summary>
    private static readonly string[] CitingPrefixes = ["### E", "#### F", "- **S", "- Task", "- Story", "- Tasks", "- Stories"];

    [GeneratedRegex(@"\b[A-Z][A-Z0-9]*(\.[A-Z0-9]+)*-T\d+\b")]
    private static partial Regex TicketId();

    [GeneratedRegex(@"\b(built|MS-\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StatusWord();

    [GeneratedRegex(@"^##\s+4\.")]
    private static partial Regex Section4Heading();

    [GeneratedRegex(@"^##\s")]
    private static partial Regex AnyH2Heading();

    /// <summary>docs/SPEC.md's "## 4." section, its own heading line up to the next "## " heading; null when
    /// <paramref name="spec"/> has no such section.</summary>
    public static string? Section4(string spec)
    {
        var lines = spec.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => Section4Heading().IsMatch(l.TrimEnd()));
        if (start < 0) return null;
        var end = start + 1;
        while (end < lines.Length && !AnyH2Heading().IsMatch(lines[end])) end++;
        return string.Join('\n', lines[start..end]);
    }

    /// <summary>
    /// Every ticket citation in <paramref name="section4"/>: one per recognized line (<see cref="CitingPrefixes"/>), its
    /// first cited ticket ID and the status word right after it, up to the first ". " or end of line. A line in another
    /// shape, or whose status isn't "built" or an "MS-n" id, is skipped rather than guessed at - lenient means silent
    /// on what it doesn't recognize, not wrong about what it does.
    /// </summary>
    public static IReadOnlyList<SpecCitation> Citations(string section4)
    {
        var found = new List<SpecCitation>();
        var lines = section4.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!CitingPrefixes.Any(p => line.TrimStart().StartsWith(p, StringComparison.Ordinal))) continue;
            var idMatch = TicketId().Match(line);
            if (!idMatch.Success) continue;
            var after = line[(idMatch.Index + idMatch.Length)..];
            var cut = after.IndexOf(". ", StringComparison.Ordinal);
            var statusMatch = StatusWord().Match(cut >= 0 ? after[..cut] : after);
            if (!statusMatch.Success) continue;
            found.Add(new SpecCitation(idMatch.Value, statusMatch.Value, i + 1));
        }
        return found;
    }

    /// <summary>
    /// Compares <paramref name="citations"/> against <paramref name="tickets"/> (the live tree): see the findings kinds
    /// above. <paramref name="resolveId"/> resolves a cited ID through a reassignment or repo recode (so a since-moved
    /// ID isn't called dangling); <paramref name="milestonesOf"/> gives a ticket's current milestone IDs.
    /// </summary>
    public static IReadOnlyList<SpecDrift> Compare(IReadOnlyList<SpecCitation> citations, IReadOnlyList<PlanTicket> tickets,
        Func<string, string> resolveId, Func<string, IReadOnlyList<string>> milestonesOf)
    {
        var findings = new List<SpecDrift>();
        var byId = tickets.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var cited = new Dictionary<string, SpecCitation>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in citations)
        {
            var id = resolveId(c.Id);
            if (!byId.ContainsKey(id))
            {
                findings.Add(new(DanglingId, c.Id, $"SPEC §4 line {c.Line} cites {c.Id}, which isn't a ticket here (or no longer resolves)."));
                continue;
            }
            cited[id] = c; // cited more than once: the last line wins, for simplicity
        }
        foreach (var t in tickets.Where(t => t.Level is TicketsDb.LevelEpic or TicketsDb.LevelFeature or TicketsDb.LevelStory))
        {
            if (!cited.TryGetValue(t.Id, out var c))
            {
                if (t.Status != TicketRules.WontDo)
                    findings.Add(new(MissingFromSpec, t.Id, $"{t.Level} {t.Id} '{t.Title}' ({t.Status}) isn't cited anywhere in SPEC §4."));
                continue;
            }
            if (t.Status == TicketRules.WontDo)
            {
                findings.Add(new(WontDoListed, t.Id, $"SPEC §4 line {c.Line} still lists {t.Id} '{t.Title}', but it's wont-do now."));
            }
            else if (c.Status.Equals("built", StringComparison.OrdinalIgnoreCase))
            {
                if (t.Status != TicketRules.Closed)
                    findings.Add(new(StatusMismatch, t.Id, $"SPEC §4 line {c.Line} says {t.Id} is built, but it's {t.Status}."));
            }
            else if (!milestonesOf(t.Id).Contains(c.Status, StringComparer.OrdinalIgnoreCase))
            {
                findings.Add(new(StatusMismatch, t.Id, $"SPEC §4 line {c.Line} says {t.Id} is on {c.Status}, but it isn't."));
            }
        }
        return findings;
    }
}
