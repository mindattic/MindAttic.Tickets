using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MindAttic.Tickets.Buildup;

/// <summary>One repo's place in the build order (MAT-T484). <see cref="Place"/> is null for a repo not built in order.</summary>
public sealed record BuildOrderRow(string Repo, string Kind, int Files, double Kloc, int Leaves, int Containers, int Membranes,
    double Score, int? Place);

/// <summary>
/// The build order (M.TIX-T553): every repo ranked from simplest to most complex, the order in which repos are built up
/// from their lowest leaves. Complexity = thousands of lines of tracked source (what the comb must account for) + open
/// leaf tickets (the work still to build). The owner's four most complex products (Prose, Gadfly, GridGame/Convergence,
/// SpaceGod and their satellites) are pinned to the end; dissertations are writing, not code, and are listed apart.
/// A leaf a repo <c>requires</c> in another repo is pulled forward and built first (mindattic-agent-standard/docs/build-up.md).
/// </summary>
public sealed class BuildOrder(IReadOnlyList<BuildOrderRow> rows)
{
    public const string BuildKind = "build", PinnedKind = "pinned", WritingKind = "writing", NoOpenWorkKind = "no-open-work",
        ArchivedKind = "archived", NoTicketsKind = "no-tickets", EmptyKind = "empty";

    /// <summary>Where the files go by default, under the workspace root.</summary>
    public const string RelativeDir = @"docs\buildup";

    // Owner, 2026-11-30: these come last. Order among them is by measured complexity.
    private static readonly Regex[] Pinned = [new("^Prose($|\\.)"), new("^Gadfly($|\\.)"), new("^GridGame\\."), new("^SpaceGod\\.")];

    private static readonly string[] KindRank = [BuildKind, PinnedKind, WritingKind, NoOpenWorkKind, ArchivedKind, NoTicketsKind, EmptyKind];

    public IReadOnlyList<BuildOrderRow> Rows { get; } = rows;

    /// <summary>Ranks every repo of the workspace; <paramref name="archived"/> names the repos archived on GitHub.</summary>
    public static BuildOrder Build(IReadOnlyList<Repo> repos, IReadOnlyList<PlanTicket> tickets, IReadOnlySet<string> archived)
    {
        var open = tickets.Where(t => t.IsOpen).ToList();
        var hasOpenChild = open.Where(t => t.Parent is not null).Select(t => t.Parent!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ticketRepos = tickets.Select(t => t.Repo).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rows = repos.Select(repo =>
        {
            var mine = open.Where(t => t.Repo.Equals(repo.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            int containers = mine.Count(t => hasOpenChild.Contains(t.Id)), leaves = mine.Count - containers;
            int membranes = mine.Count(t => t.HasLabel("membrane"));
            int files = 0; long loc = 0;
            foreach (var f in SourceFiles.Tracked(repo.Path))
            {
                var p = Path.Combine(repo.Path, f);
                if (!File.Exists(p)) continue;
                files++;
                loc += File.ReadLines(p).Count();
            }
            var kind = repo.Name.StartsWith("Dissertation", StringComparison.OrdinalIgnoreCase) ? WritingKind
                : Pinned.Any(r => r.IsMatch(repo.Name)) ? PinnedKind : BuildKind;
            if (files == 0 && leaves == 0) kind = EmptyKind;
            else if (archived.Contains(repo.Name)) kind = ArchivedKind;
            else if (!ticketRepos.Contains(repo.Name)) kind = NoTicketsKind;
            else if (kind != WritingKind && leaves + containers == 0) kind = NoOpenWorkKind;
            return new BuildOrderRow(repo.Name, kind, files, Math.Round(loc / 1000.0, 1), leaves, containers, membranes,
                Math.Round(loc / 1000.0 + leaves, 1), null);
        });

        var place = 0;
        return new([.. rows
            .OrderBy(r => Array.IndexOf(KindRank, r.Kind)).ThenBy(r => r.Score).ThenBy(r => r.Repo, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Kind is BuildKind or PinnedKind ? r with { Place = ++place } : r)]);
    }

    /// <summary>The repos <c>gh repo list mindattic</c> says are archived; empty when gh fails (the order still writes).</summary>
    public static IReadOnlySet<string> ArchivedOnGitHub(Func<string[], (int Code, string Output)> gh)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var (code, output) = gh(["repo", "list", "mindattic", "--limit", "400", "--json", "name,isArchived"]);
            if (code != 0) return set;
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            foreach (var g in doc.RootElement.EnumerateArray())
                if (g.GetProperty("isArchived").GetBoolean()) set.Add(g.GetProperty("name").GetString()!);
        }
        catch (System.Text.Json.JsonException) { }
        catch (InvalidOperationException) { }
        catch (KeyNotFoundException) { }
        return set;
    }

    public string Markdown(DateTime generated)
    {
        var md = new StringBuilder();
        md.Append("# Build order: simplest repo first (MAT-T484)\n\n");
        md.Append($"Generated {generated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} by `tickets order`. Method:\n");
        md.Append("`mindattic-agent-standard/docs/build-up.md`. Complexity = KLOC of tracked source + open leaf tickets. The owner's\n");
        md.Append("four most complex products (Prose, Gadfly, GridGame/Convergence, SpaceGod) are pinned last. A leaf a repo `requires`\n");
        md.Append("in another repo is pulled forward and built first, wherever that repo sits in this list. Unnumbered rows are not\n");
        md.Append("built in this order: writing (dissertations), no open work (finished, or an archive candidate awaiting the owner),\n");
        md.Append("archived on GitHub, no tickets (code with no plan at all: an owner decision), or empty.\n\n");
        md.Append("| # | Repo | Kind | Source files | KLOC | Open leaves | Open containers | Membranes | Score |\n");
        md.Append("|---|---|---|---|---|---|---|---|---|\n");
        foreach (var r in Rows)
            md.Append(CultureInfo.InvariantCulture,
                $"| {r.Place} | {r.Repo} | {r.Kind} | {r.Files} | {r.Kloc} | {r.Leaves} | {r.Containers} | {r.Membranes} | {r.Score} |\n");
        return md.ToString();
    }

    /// <summary>Writes BUILD_ORDER.md and build-order.json into <paramref name="dir"/>.</summary>
    public void Write(string dir, System.Text.Json.JsonSerializerOptions json, DateTime generated)
    {
        SourceFiles.WriteLf(Path.Combine(dir, "build-order.json"), System.Text.Json.JsonSerializer.Serialize(Rows, json) + "\n");
        SourceFiles.WriteLf(Path.Combine(dir, "BUILD_ORDER.md"), Markdown(generated));
    }
}
