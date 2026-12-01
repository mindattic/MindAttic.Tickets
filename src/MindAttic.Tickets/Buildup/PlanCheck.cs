using System.Text.RegularExpressions;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Buildup;

/// <summary>One thing wrong with a repo's plan: its kind, the ticket it is about (null for the repo), and what is wrong.</summary>
public sealed record PlanFinding(string Kind, string? Id, string Detail);

/// <summary>
/// The plan check (M.TIX-T554): a deterministic report of what a repo's plan still lacks before it can be built up
/// (MAT-T484). Open stories without acceptance (Given/When/Then, an "Acceptance:" line or an "## Acceptance" section in
/// the description) or without a why ("## Why"); open epics and features with no parts; epics with a single part;
/// containers with two or more parts and no membrane; a container whose children don't cover its acceptance clauses
/// (M.TIX-T628); an open ticket whose only part-of parent belongs to another repo, so it sits in that repo's tree
/// instead of its own (M.TIX-T673); and a code ledger below 100%. No model and no writes.
/// </summary>
public static partial class PlanCheck
{
    public const string NoAcceptance = "no-acceptance", NoWhy = "no-why", EmptyContainer = "empty-container",
        SingleFeatureEpic = "single-feature-epic", NoMembrane = "no-membrane", NoCoverage = "no-coverage", LedgerIncomplete = "ledger-incomplete",
        CrossRepoSeated = "cross-repo-seated";

    /// <summary>How alike a clause and a child's summary/description must be (Dice coefficient of significant words,
    /// <see cref="TicketSimilarity.Score(string, string)"/>) to call the clause covered: looser than duplicate detection's
    /// 0.6, since a clause's wording and a child's summary describe the same thing at different altitudes.</summary>
    public const double CoverageThreshold = 0.3;

    [GeneratedRegex(@"\bGiven\b[\s\S]*\bWhen\b[\s\S]*\bThen\b", RegexOptions.IgnoreCase)]
    private static partial Regex GivenWhenThen();

    [GeneratedRegex(@"^\s*(#+\s*Acceptance\b|[*_]*Acceptance[*_]*\s*:)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AcceptanceLine();

    [GeneratedRegex(@"^\s*[*_]*Acceptance[*_]*\s*:\s*(?<text>.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AcceptanceLabelled();

    [GeneratedRegex(@"\bGiven\b[\s\S]*?\bThen\b[^.\n]*[.\n]?", RegexOptions.IgnoreCase)]
    private static partial Regex GivenWhenThenSentence();

    public static bool HasAcceptance(string? description) =>
        description is not null && (GivenWhenThen().IsMatch(description) || AcceptanceLine().IsMatch(description));

    /// <summary>
    /// The acceptance clauses in <paramref name="description"/> (M.TIX-T628): each bullet line under an "## Acceptance"
    /// section; else each "Acceptance: ..." line's text, split at ";"; else, with neither, the one Given/.../Then sentence.
    /// Empty when the description has no acceptance at all.
    /// </summary>
    public static IReadOnlyList<string> AcceptanceClauses(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return [];
        if (DescriptionSections.Read(description, "## Acceptance") is { } section)
        {
            var bullets = section.Replace("\r\n", "\n").Split('\n')
                .Select(l => l.TrimStart('-', '*', ' ', '\t').Trim())
                .Where(l => l.Length > 0).ToList();
            if (bullets.Count > 0) return bullets;
        }
        var labelled = AcceptanceLabelled().Matches(description)
            .SelectMany(m => m.Groups["text"].Value.Split(';'))
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        if (labelled.Count > 0) return labelled;
        var gwt = GivenWhenThenSentence().Match(description);
        return gwt.Success ? [gwt.Value.Trim()] : [];
    }

    /// <summary>
    /// Checks <paramref name="tickets"/> (one repo's) with their descriptions from <paramref name="description"/>, and
    /// <paramref name="ledger"/> when given (built in memory; the plan check never writes it).
    /// </summary>
    public static IReadOnlyList<PlanFinding> Run(IReadOnlyList<PlanTicket> tickets, Func<string, string?> description, CodeLedger? ledger)
    {
        var findings = new List<PlanFinding>();
        var kids = tickets.Where(t => t.Parent is not null && t.Status != TicketRules.WontDo)
            .ToLookup(t => t.Parent!, StringComparer.OrdinalIgnoreCase);
        foreach (var t in tickets.Where(t => t.IsOpen).OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (t.Level == TicketsDb.LevelStory)
            {
                var text = description(t.Id);
                if (!HasAcceptance(text)) findings.Add(new(NoAcceptance, t.Id, $"story '{t.Title}' has no acceptance (Given/When/Then or an Acceptance: line)"));
                if (DescriptionSections.Read(text, DescriptionSections.WhyHeading) is null)
                    findings.Add(new(NoWhy, t.Id, $"story '{t.Title}' has no why (tickets ticket why {t.Id} \"...\")"));
            }
            else if (t.Level is TicketsDb.LevelEpic or TicketsDb.LevelFeature)
            {
                var parts = kids[t.Id].Count();
                if (parts == 0) findings.Add(new(EmptyContainer, t.Id, $"{t.Level} '{t.Title}' is open with no parts"));
                else if (parts == 1 && t.Level == TicketsDb.LevelEpic) findings.Add(new(SingleFeatureEpic, t.Id, $"epic '{t.Title}' has a single part: fold it into its feature, or plan the rest"));
            }

            // M.TIX-T673: seated only checks it HAS a part-of parent, never that the parent is of its own repo; a
            // ticket whose only parent sits in another repo's rollout tree is distinct from being fully unseated.
            if (t.CrossRepoSeated)
                findings.Add(new(CrossRepoSeated, t.Id,
                    $"{t.Level ?? "ticket"} '{t.Title}' is part-of {t.Parent} in {t.ParentRepo}, not its own repo ({t.Repo})"));

            // M.TIX-T628: a container's acceptance is a promise its children must keep between them; a clause none of
            // them addresses (by summary or their own acceptance/description) is a gap the plan check surfaces, not
            // silently trusts.
            var children = kids[t.Id].ToList();
            if (children.Count > 0)
            {
                var childText = children.Select(c => string.Join(' ', c.Title, description(c.Id) ?? "")).ToList();
                foreach (var clause in AcceptanceClauses(description(t.Id)))
                    if (!childText.Any(c => TicketSimilarity.Score(clause, c) >= CoverageThreshold))
                        findings.Add(new(NoCoverage, t.Id,
                            $"{t.Level ?? "ticket"} '{t.Title}' has an acceptance clause no child's acceptance or summary addresses: \"{(clause.Length > 80 ? clause[..79] + "…" : clause)}\""));
            }
        }
        foreach (var m in Membranes.Missing(tickets))
            findings.Add(new(NoMembrane, m.Container.Id, $"{m.Container.Level} '{m.Container.Title}' has {m.Parts.Count} parts and no membrane (tickets membranes)"));
        if (ledger is { Complete: false })
            findings.Add(new(LedgerIncomplete, null, $"code ledger {ledger.AccountedCount} of {ledger.Total} source files accounted ({ledger.Percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}%)"));
        return findings;
    }
}
