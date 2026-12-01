using System.ComponentModel;
using System.Text.Json;
using MindAttic.Tickets.Buildup;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets spec check &lt;REPO&gt; [--json]</c> (M.TIX-T535): how far <c>docs/SPEC.md</c>'s "## 4." section has
/// drifted from the live ticket tree, see <see cref="SpecCheck"/>. Read-only: never writes the SPEC or the tree.
/// Exits 1 when anything is found.
/// </summary>
public sealed class SpecCheckCommand : Command<SpecCheckCommand.Settings>
{
    public sealed class Settings : BuildupRepoSettings
    {
        [CommandOption("--json")]
        [Description("Print the findings as JSON.")]
        public bool Json { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        var specPath = Path.Combine(repo.Path, "docs", "SPEC.md");
        if (!File.Exists(specPath))
        {
            Console.Error.WriteLine($"{repo.Name} has no docs/SPEC.md.");
            return 1;
        }
        var section4 = SpecCheck.Section4(File.ReadAllText(specPath));
        if (section4 is null)
        {
            Console.Error.WriteLine($"{repo.Name}'s docs/SPEC.md has no '## 4.' section.");
            return 1;
        }

        using var db = Db.Open(settings);
        var tickets = PlanTicket.Load(db, repo.Name);
        var citations = SpecCheck.Citations(section4);
        var findings = SpecCheck.Compare(citations, tickets, db.CurrentId, id => [.. db.MilestonesOf(id).Select(x => x.Milestone.Id)]);

        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(findings, BuildupJson.Options));
            return findings.Count == 0 ? 0 : 1;
        }
        foreach (var group in findings.GroupBy(f => f.Kind))
        {
            Console.WriteLine($"{group.Key} ({group.Count()})");
            foreach (var f in group) Console.WriteLine($"  {(f.Id is null ? "" : f.Id + "  ")}{f.Detail}");
        }
        Console.WriteLine(findings.Count == 0 ? $"{repo.Name}: SPEC §4 and the tree agree ({citations.Count} citation(s) read)." : $"{repo.Name}: {findings.Count} drift(s) between SPEC §4 and the tree.");
        return findings.Count == 0 ? 0 : 1;
    }
}
