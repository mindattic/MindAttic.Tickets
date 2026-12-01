using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Buildup;

/// <summary>One source file in the ledger: accounted, unseated or unaccounted, the ticket that owns it and how it was found.</summary>
public sealed record LedgerRow(string Path, string Status, string Ticket, string How, string Candidates);

/// <summary>An <c>assigned</c> row an agent wrote in the ledger: a path (or a folder ending in <c>/</c>) owned by a ticket.</summary>
public sealed record LedgerAssignment(string Path, string Ticket, string Note);

/// <summary>
/// The comb (MAT-T484): accounts for every tracked source file in a repo against a ticket in its tree, written to
/// <c>docs/CODE_LEDGER.md</c>. Code no ticket accounts for is tech debt.
/// <para>
/// A file is placed by, in order (M.TIX-T631 added the three after the first): an <c>assigned</c> row in the existing
/// ledger (a path, or a folder ending in <c>/</c> covering every file under it unless a longer row overrides it; kept
/// verbatim on every regeneration); a closed container's <c>ref: built: &lt;files&gt;</c> note naming it directly; a
/// seated ticket whose title names the file's behaviour (its name, camelCase split, reads like the title); then its
/// history, every commit that touched it matched to tickets by the one ticket ID in the commit subject (resolved
/// through a repo recode's former prefix, so an old-prefix citation isn't counted unseated) or by the commit hash in a
/// ticket's ref. A subject naming more than one ticket ID is too ambiguous to credit by history - there's no way to
/// tell which ID owns which file - so it gives no history credit at all (M.TIX-T680). A subject match wins; a ref-only match
/// (often a large first commit) counts only when nothing else does. The
/// ticket found must be seated (<see cref="PlanTicket.Seated"/>); among several, the one that touched the fewest files
/// across its own commits wins (a repo-wide sweep - rename, bughunt, reformat - never outranks a dedicated story just
/// for being a task), then the deepest level (task, story, feature).
/// </para>
/// </summary>
public sealed partial class CodeLedger
{
    public const string Accounted = "accounted", Unseated = "unseated", Unaccounted = "unaccounted";
    public const string RelativePath = "docs/CODE_LEDGER.md";

    public string Repo { get; }
    public IReadOnlyList<LedgerRow> Rows { get; }
    public IReadOnlyList<LedgerAssignment> Assigned { get; }

    /// <summary>An assigned row the ledger kept but couldn't parse cleanly (M.TIX-T633): its How column wasn't literally
    /// "assigned". Never silently dropped - an agent must see it, not lose the assignment unseen.</summary>
    public IReadOnlyList<string> Warnings { get; }

    public int Total => Rows.Count;
    public int AccountedCount => Rows.Count(r => r.Status == Accounted);
    public double Percent => Total == 0 ? 100 : Math.Round(100.0 * AccountedCount / Total, 1);
    public bool Complete => AccountedCount == Total;

    private CodeLedger(string repo, IReadOnlyList<LedgerRow> rows, IReadOnlyList<LedgerAssignment> assigned, IReadOnlyList<string> warnings) =>
        (Repo, Rows, Assigned, Warnings) = (repo, rows, assigned, warnings);

    /// <summary>How alike a file's name and a seated ticket's title must be (Dice coefficient of their significant
    /// words, <see cref="TicketSimilarity.Score(string, string)"/>, camelCase split first) to credit the file to it
    /// ahead of any history match (M.TIX-T631: "a seated story naming the file's behaviour beats any history match").</summary>
    public const double NameMatchThreshold = 0.5;

    /// <summary>The ref prefix a closed container's note uses to credit files directly (M.TIX-T631), e.g.
    /// <c>built: src/Foo.cs, src/Bar.cs</c>.</summary>
    public const string BuiltRefPrefix = "built:";

    [GeneratedRegex(@"\b[A-Z][A-Z0-9]*(\.[A-Z0-9]+)*-T\d+\b")]
    private static partial Regex SubjectId();

    [GeneratedRegex(@"\b[0-9a-f]{7,40}\b")]
    private static partial Regex Hash();

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex CamelBoundary();

    // The How column is captured, not fixed to "assigned": a row with any other text there (a typo, or "comb" left from
    // editing, M.TIX-T633) still names a path and a ticket, so it's still kept as an assignment, just warned about. The
    // "## Every file" table's rows don't match: their second column is a status word, never a ticket ID shape.
    [GeneratedRegex(@"^\|\s*`?([^|`]+?)`?\s*\|\s*([A-Z][A-Z0-9.]*-T\d+)\s*\|\s*([^|]*?)\s*\|\s*(.*?)\s*\|\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex AssignedRow();

    /// <summary>
    /// Builds the ledger of <paramref name="repoDir"/> from its history, its existing ledger's assigned rows and its
    /// tickets. <paramref name="resolveId"/> resolves a ticket ID cited in a commit subject to the one the plan now
    /// knows it by (M.TIX-T631: a repo recode's former prefix no longer counts a citation unseated); default: itself.
    /// </summary>
    public static CodeLedger Build(string repo, string repoDir, IReadOnlyList<PlanTicket> tickets, Func<string, string>? resolveId = null)
    {
        var resolve = resolveId ?? (id => id);
        var byId = tickets.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        bool Seated(string id) => byId.TryGetValue(id, out var t) && t.Seated;
        var refCommit = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in tickets)
            foreach (Match m in Hash().Matches(t.Ref ?? "")) refCommit[m.Value] = t.Id;

        // One pass over history: file -> tickets ("ref:" marks a match by a ticket's ref, which a subject match beats),
        // and (M.TIX-T631) how many distinct files each subject-matched ticket touched, so a repo-wide sweep (rename,
        // bughunt, reformat) can be told apart from a dedicated story that happens to share a file with one.
        var fileTickets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var idFileCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var cur = new List<string>();
        foreach (var line in Git.Run(repoDir, TimeSpan.FromMinutes(10), "log", "--name-only", "--format=@@%H%x09%s").Lines)
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                var parts = line[2..].Split('\t', 2);
                var hash = parts[0];
                var subjectIds = SubjectId().Matches(parts.Length > 1 ? parts[1] : "").Select(m => resolve(m.Value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                // M.TIX-T680: a subject naming more than one ticket ID is too ambiguous to credit by history - there's
                // no way to tell which ID actually owns which file, so the commit gives no history credit at all
                // (falls through to the next signal, or the file stays unaccounted), instead of picking one arbitrarily.
                cur = subjectIds.Count == 1 ? subjectIds : [];
                if (subjectIds.Count == 0)
                    foreach (var (k, id) in refCommit)
                        if (hash.StartsWith(k, StringComparison.Ordinal)) cur.Add("ref:" + id);
                continue;
            }
            if (!fileTickets.TryGetValue(line, out var set)) fileTickets[line] = set = [];
            foreach (var id in cur)
                if (!set.Contains(id))
                {
                    set.Add(id);
                    if (!id.StartsWith("ref:", StringComparison.Ordinal)) idFileCounts[id] = idFileCounts.GetValueOrDefault(id) + 1;
                }
        }

        var (assigned, warnings) = ReadAssigned(Path.Combine(repoDir, RelativePath));
        LedgerAssignment? AssignmentOf(string path) => assigned
            .Where(a => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase)
                || (a.Path.EndsWith('/') && path.StartsWith(a.Path, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(a => a.Path.Length).FirstOrDefault();
        static int Depth(string? level) => level switch { TicketsDb.LevelTask => 0, TicketsDb.LevelStory => 1, TicketsDb.LevelFeature => 2, _ => 3 };

        // M.TIX-T631: a closed container's "ref: built: <files>" note credits those files directly, one per path (comma
        // or whitespace separated), the deepest such container when more than one claims the same file.
        var builtCredits = new Dictionary<string, List<PlanTicket>>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tickets)
        {
            if (t.IsOpen) continue;
            var at = (t.Ref ?? "").IndexOf(BuiltRefPrefix, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            foreach (var path in t.Ref![(at + BuiltRefPrefix.Length)..].Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!builtCredits.TryGetValue(path, out var claimants)) builtCredits[path] = claimants = [];
                claimants.Add(t);
            }
        }

        // M.TIX-T631: a seated ticket whose title names the file's behaviour (its name, camelCase split, reads like the
        // title) beats any history match - a bug-hunt fix that happened to touch the file doesn't outrank the story that
        // actually describes it.
        bool NamesFile(PlanTicket t, string fileWords) => TicketSimilarity.Score(fileWords, t.Title) >= NameMatchThreshold;

        var rows = new List<LedgerRow>();
        foreach (var f in SourceFiles.Tracked(repoDir))
        {
            if (AssignmentOf(f) is { } a)
            {
                rows.Add(new(f, Seated(a.Ticket) ? Accounted : Unseated, a.Ticket, "assigned", ""));
                continue;
            }
            if (builtCredits.TryGetValue(f, out var claimants))
            {
                var pick = claimants.OrderBy(t => Depth(t.Level)).First();
                rows.Add(new(f, Accounted, pick.Id, "ref", string.Join(' ', claimants.Select(c => c.Id))));
                continue;
            }
            var fileWords = CamelBoundary().Replace(Path.GetFileNameWithoutExtension(f), " ");
            if (tickets.Where(t => t.Seated && NamesFile(t, fileWords)).OrderBy(t => Depth(t.Level)).FirstOrDefault() is { } named)
            {
                rows.Add(new(f, Accounted, named.Id, "name", ""));
                continue;
            }
            var raw = fileTickets.TryGetValue(f, out var r) ? r : [];
            var ids = raw.Select(x => x.StartsWith("ref:", StringComparison.Ordinal) ? x[4..] : x).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var seated = raw.Where(x => !x.StartsWith("ref:", StringComparison.Ordinal) && Seated(x)).ToList();
            if (seated.Count == 0)
                seated = [.. raw.Where(x => x.StartsWith("ref:", StringComparison.Ordinal)).Select(x => x[4..]).Where(Seated).Distinct(StringComparer.OrdinalIgnoreCase)];
            if (seated.Count > 0)
            {
                // The most dedicated candidate (fewest files its own commits ever touched) wins; a repo-wide sweep's
                // huge file count never outranks a dedicated story just because it happens to be a task (M.TIX-T631).
                var pick = seated.OrderBy(id => idFileCounts.GetValueOrDefault(id, int.MaxValue)).ThenBy(id => Depth(byId[id].Level)).First();
                rows.Add(new(f, Accounted, pick, "history", string.Join(' ', seated)));
            }
            else if (ids.Count > 0) rows.Add(new(f, Unseated, "", "history", string.Join(' ', ids)));
            else rows.Add(new(f, Unaccounted, "", "", ""));
        }
        return new CodeLedger(repo, rows, assigned, warnings);
    }

    /// <summary>
    /// The assigned rows of an existing ledger file (none when it doesn't exist), and a warning for each one kept
    /// despite not parsing cleanly (M.TIX-T633): its How column wasn't literally "assigned" (a typo, or text left from
    /// editing), so it still names a path and a ticket and is kept as an assignment rather than silently dropped.
    /// </summary>
    public static (IReadOnlyList<LedgerAssignment> Assigned, IReadOnlyList<string> Warnings) ReadAssigned(string ledgerPath)
    {
        if (!File.Exists(ledgerPath)) return ([], []);
        var assigned = new List<LedgerAssignment>();
        var warnings = new List<string>();
        var lines = File.ReadAllLines(ledgerPath);
        for (var i = 0; i < lines.Length; i++)
        {
            var m = AssignedRow().Match(lines[i]);
            if (!m.Success) continue;
            var path = m.Groups[1].Value.Trim();
            var how = m.Groups[3].Value.Trim();
            if (!how.Equals("assigned", StringComparison.OrdinalIgnoreCase))
                warnings.Add($"{ledgerPath}:{i + 1}: the assigned row for '{path}' has How '{how}', not 'assigned' - kept as an assignment anyway; fix or confirm it by hand.");
            assigned.Add(new LedgerAssignment(path, m.Groups[2].Value, m.Groups[4].Value));
        }
        return (assigned, warnings);
    }

    /// <summary>The ledger as markdown: the summary line, the assigned rows, then every file (not accounted first).</summary>
    public string Markdown()
    {
        var pct = Percent.ToString(CultureInfo.InvariantCulture);
        var md = new StringBuilder();
        void Line(string s = "") => md.Append(s).Append('\n');
        Line($"# Code ledger: {Repo}");
        Line();
        Line("Every tracked source file and the ticket in this repo's tree that accounts for it (MAT-T484; method:");
        Line("`mindattic-agent-standard/docs/build-up.md`). Regenerate with");
        Line($"`tickets ledger {Repo}`. Rows marked `assigned`");
        Line("are written by agents and kept on regeneration; a folder row (ending in `/`) covers every file under it.");
        Line();
        Line($"**Accounted: {AccountedCount} of {Total} files ({pct}%).** Unseated: {Rows.Count(r => r.Status == Unseated)}. Unaccounted: {Rows.Count(r => r.Status == Unaccounted)}.");
        Line();
        Line("## Assigned");
        Line();
        Line("| Path | Ticket | How | Note |");
        Line("|---|---|---|---|");
        foreach (var a in Assigned.OrderBy(a => a.Path, StringComparer.OrdinalIgnoreCase)) Line($"| `{a.Path}` | {a.Ticket} | assigned | {a.Note} |");
        Line();
        Line("## Every file");
        Line();
        Line("| Path | Status | Ticket | From | Other tickets in its history |");
        Line("|---|---|---|---|---|");
        foreach (var r in Rows.OrderBy(r => r.Status switch { Unaccounted => 0, Unseated => 1, _ => 2 }).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase))
            Line($"| `{r.Path}` | {r.Status} | {r.Ticket} | {r.How} | {r.Candidates} |");
        return md.ToString();
    }

    /// <summary>Writes <c>docs/CODE_LEDGER.md</c> (LF, UTF-8 without a BOM).</summary>
    public void Write(string repoDir) => SourceFiles.WriteLf(Path.Combine(repoDir, RelativePath), Markdown());
}
