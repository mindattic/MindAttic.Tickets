using System.Text.RegularExpressions;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// Checks a model's design reply against the facts the prompt handed it (M.TIX-T636, R34): the design is never trusted
/// blindly just because the prompt told the model what's true. Today this catches the one contradiction that's reliably
/// parseable - an "### Owners" line naming a different repo than docs/ECOSYSTEM.md's table already does for that
/// concern - and flags it; it doesn't try to parse the free-text "### Order" section for a contradicted requires link,
/// since there's no reliable grammar to read an ordering claim back out of prose.
/// </summary>
public static partial class DesignCheck
{
    [GeneratedRegex(@"^\s*\|\s*([^|]+?)\s*\|\s*([^|]+?)\s*\|", RegexOptions.Multiline)]
    private static partial Regex OwnerTableRow();

    [GeneratedRegex(@"^###\s+Owners\b", RegexOptions.Multiline)]
    private static partial Regex OwnersHeading();

    [GeneratedRegex(@"^###\s", RegexOptions.Multiline)]
    private static partial Regex AnyH3Heading();

    [GeneratedRegex(@"^\s*[-*]\s*\*{0,2}([^:*]+?)\*{0,2}\s*:\s*([A-Za-z][A-Za-z0-9_.+-]*)\s*$", RegexOptions.Multiline)]
    private static partial Regex OwnerClaimLine();

    /// <summary>The platform owner table (docs/ECOSYSTEM.md's "## 2.1" section, as <see cref="PlanContext.OwnerTable"/>
    /// hands it to the prompt) read into concern → owner repo, skipping its header and separator rows.</summary>
    internal static IReadOnlyDictionary<string, string> ParseOwnerTable(string ownerTable)
    {
        var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in OwnerTableRow().Matches(ownerTable))
        {
            var concern = m.Groups[1].Value.Trim();
            var owner = m.Groups[2].Value.Trim();
            if (concern.Equals("Concern", StringComparison.OrdinalIgnoreCase) || concern.All(ch => ch is '-' or ':')) continue;
            if (concern.Length == 0 || owner.Length == 0) continue;
            table[concern] = owner;
        }
        return table;
    }

    /// <summary>
    /// Every "### Owners" line in <paramref name="design"/> that names a repo the owner table doesn't agree is that
    /// concern's owner (a substring match either way, so "Credentials" matches a table row for "Credentials (secrets,
    /// tokens)"), each as a sentence naming the concern, what the design said, and what the table says instead.
    /// </summary>
    public static IReadOnlyList<string> OwnerContradictions(string design, string? ownerTable)
    {
        if (string.IsNullOrWhiteSpace(ownerTable)) return [];
        var table = ParseOwnerTable(ownerTable);
        if (table.Count == 0) return [];

        var headingMatch = OwnersHeading().Match(design);
        if (!headingMatch.Success) return [];
        var after = design[(headingMatch.Index + headingMatch.Length)..];
        var nextHeading = AnyH3Heading().Match(after);
        var section = nextHeading.Success ? after[..nextHeading.Index] : after;

        var findings = new List<string>();
        foreach (Match m in OwnerClaimLine().Matches(section))
        {
            var concern = m.Groups[1].Value.Trim();
            var claimed = m.Groups[2].Value.Trim();
            if (claimed.Equals("none", StringComparison.OrdinalIgnoreCase)) continue;
            var match = table.FirstOrDefault(kv => concern.Contains(kv.Key, StringComparison.OrdinalIgnoreCase) || kv.Key.Contains(concern, StringComparison.OrdinalIgnoreCase));
            if (match.Key is not null && !match.Value.Equals(claimed, StringComparison.OrdinalIgnoreCase))
                findings.Add($"design says '{concern}' is owned by {claimed}, but docs/ECOSYSTEM.md's owner table says {match.Value}.");
        }
        return findings;
    }
}
