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
/// containers with two or more parts and no membrane; and a code ledger below 100%. No model and no writes.
/// </summary>
public static partial class PlanCheck
{
    public const string NoAcceptance = "no-acceptance", NoWhy = "no-why", EmptyContainer = "empty-container",
        SingleFeatureEpic = "single-feature-epic", NoMembrane = "no-membrane", LedgerIncomplete = "ledger-incomplete";

    [GeneratedRegex(@"\bGiven\b[\s\S]*\bWhen\b[\s\S]*\bThen\b", RegexOptions.IgnoreCase)]
    private static partial Regex GivenWhenThen();

    [GeneratedRegex(@"^\s*(#+\s*Acceptance\b|[*_]*Acceptance[*_]*\s*:)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex AcceptanceLine();

    public static bool HasAcceptance(string? description) =>
        description is not null && (GivenWhenThen().IsMatch(description) || AcceptanceLine().IsMatch(description));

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
        }
        foreach (var m in Membranes.Missing(tickets))
            findings.Add(new(NoMembrane, m.Container.Id, $"{m.Container.Level} '{m.Container.Title}' has {m.Parts.Count} parts and no membrane (tickets membranes)"));
        if (ledger is { Complete: false })
            findings.Add(new(LedgerIncomplete, null, $"code ledger {ledger.AccountedCount} of {ledger.Total} source files accounted ({ledger.Percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}%)"));
        return findings;
    }
}
