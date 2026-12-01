using System.ComponentModel;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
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

