using System.ComponentModel;
using System.Globalization;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets membranes &lt;REPO&gt; [--apply]</c> (M.TIX-T551): every open feature or epic with two or more open parts and no
/// <c>membrane</c> child; --apply files a skeleton membrane story for each (see <see cref="Membranes"/>): level:story,
/// label membrane, part-of the container, requiring every open sibling, named "&lt;container&gt; works as one". The agent
/// who works it rewrites the summary to say which parts meet and how.
/// </summary>
public sealed class MembranesCommand : Command<MembranesCommand.Settings>
{
    public sealed class Settings : BuildupRepoSettings
    {
        [CommandOption("--apply")]
        [Description("File the missing membranes (proposed, for the owner to approve).")]
        public bool Apply { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        using var db = Db.Open(settings);
        var specPath = Path.Combine(repo.Path, "docs", "SPEC.md");
        var spec = File.Exists(specPath) ? File.ReadAllText(specPath) : null;
        var missing = Membranes.Missing(PlanTicket.Load(db, repo.Name), id => Membranes.SpecNumber(spec, id));
        if (missing.Count == 0)
        {
            Console.WriteLine($"{repo.Name}: every open feature and epic with two or more open parts has its membrane.");
            return 0;
        }
        foreach (var m in missing)
        {
            Console.WriteLine($"{m.Container.Level} {m.Container.Id} '{m.Container.Title}': {m.Parts.Count} parts ({m.OpenParts.Count} open), no membrane");
            if (!settings.Apply) continue;
            var t = db.Add(repo.Name, "feature", TicketRules.Open, m.Summary, "", name: m.Name);
            db.AddLink(t.Id, m.Container.Id, TicketsDb.PartOf);
            db.SetLevel(t.Id, TicketsDb.LevelStory);
            db.AddLabels(t.Id, [Membranes.Label]);
            foreach (var p in m.OpenParts) db.AddLink(t.Id, p.Id, TicketsDb.RequiresKind);
            Console.WriteLine($"  filed {t.Id} (requires {m.OpenParts.Count} open parts)");
        }
        if (settings.Apply) Db.Rerender(db, settings);
        return 0;
    }
}

/// <summary>
/// <c>tickets membrane crossread &lt;ID&gt; &lt;PAGE...&gt;</c> (M.TIX-T669, M.TIX-T685/686/687): a membrane joining
/// documents has no build to run as its acceptance proof, so this runs by hand what a build would otherwise prove -
/// follow every page's links to their headings (<see cref="CrossreadLinks"/>) and check every inline code span
/// against real names read from the repo's own src tree (<see cref="CrossreadIdentifiers"/>). The combined report is
/// recorded as a "Crossread:" note on &lt;ID&gt;, the same way <c>ticket close --handoff</c> records a "Handoff:" one.
/// Exits 1 when anything didn't resolve.
/// </summary>
public sealed class MembraneCrossreadCommand : Command<MembraneCrossreadCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("The membrane ticket to record the run against.")]
        public string Id { get; init; } = "";

        [CommandArgument(1, "[PAGE]")]
        [Description("One or more pages to crossread, repo-relative (e.g. docs/SPEC.md).")]
        public string[] Pages { get; init; } = [];

        public override ValidationResult Validate() =>
            Pages.Length == 0 ? ValidationResult.Error("At least one PAGE is required.") : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var found = db.Ticket(settings.Id) ?? throw new InvalidOperationException($"No ticket '{settings.Id}'.");
        var repoPath = settings.Workspace.Find(found.Repo)?.Path
            ?? throw new InvalidOperationException($"No repo named '{found.Repo}' under {settings.Workspace.Root}.");

        var names = CrossreadIdentifiers.SourceIdentifiers(repoPath);
        var lines = new List<string>();
        int totalLinks = 0, brokenLinks = 0, totalSpans = 0, badSpans = 0;
        foreach (var page in settings.Pages)
        {
            var full = Path.Combine(repoPath, page.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
            {
                lines.Add($"- `{page}`: doesn't exist under {found.Repo}.");
                Console.WriteLine($"{page}: doesn't exist under {found.Repo}.");
                continue;
            }
            var markdown = File.ReadAllText(full);
            var links = CrossreadLinks.Links(markdown);
            var linkIssues = CrossreadLinks.Check(repoPath, page);
            var spans = CrossreadIdentifiers.Spans(markdown).Where(s => CrossreadIdentifiers.IsSymbolShaped(s.Text)).ToList();
            var spanIssues = CrossreadIdentifiers.Check(repoPath, page, names);
            totalLinks += links.Count; brokenLinks += linkIssues.Count;
            totalSpans += spans.Count; badSpans += spanIssues.Count;

            lines.Add($"- `{page}`: {links.Count} link(s) followed ({linkIssues.Count} broken), {spans.Count} code span(s) checked ({spanIssues.Count} not in src).");
            foreach (var i in linkIssues) lines.Add($"  - line {i.Line}: link `{i.Target}` - {i.Detail}");
            foreach (var i in spanIssues) lines.Add($"  - line {i.Line}: span `{i.Text}` - {i.Detail}");
            var resolved = spans.Select(s => s.Text).Except(spanIssues.Select(i => i.Text), StringComparer.Ordinal).ToList();
            if (resolved.Count > 0) lines.Add($"  - found in src: {string.Join(", ", resolved.Select(t => $"`{t}`"))}");

            Console.WriteLine($"{page}: {links.Count} link(s) ({linkIssues.Count} broken), {spans.Count} code span(s) ({spanIssues.Count} not in src)");
            foreach (var i in linkIssues) Console.WriteLine($"  line {i.Line}: link '{i.Target}' - {i.Detail}");
            foreach (var i in spanIssues) Console.WriteLine($"  line {i.Line}: span '{i.Text}' - {i.Detail}");
        }

        var summary = $"Crossread: {settings.Pages.Length} page(s) read, {totalLinks} link(s) followed ({brokenLinks} broken), " +
            $"{totalSpans} code span(s) checked against src ({badSpans} not found).";
        var report = string.Join('\n', new[] { summary }.Concat(lines));
        var note = db.AddNote(settings.Id, TicketNoteCommand.DefaultAuthor(), report);
        Console.WriteLine($"{note.TicketId} note {note.Seq.ToString(CultureInfo.InvariantCulture)} by {note.Author} at {note.At}");

        return brokenLinks == 0 && badSpans == 0 ? 0 : 1;
    }
}

