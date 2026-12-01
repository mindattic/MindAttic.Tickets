using System.ComponentModel;
using System.Text.Json;
using MindAttic.Tickets.Buildup;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets plan check &lt;REPO&gt; [--json]</c> (M.TIX-T554): what the repo's plan still lacks, see <see cref="PlanCheck"/>.
/// Exits 1 when anything is found. The code ledger is built in memory; its file is never written here.
/// </summary>
public sealed class PlanCheckCommand : Command<PlanCheckCommand.Settings>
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
        using var db = Db.Open(settings);
        var tickets = PlanTicket.Load(db, repo.Name);
        var findings = PlanCheck.Run(tickets, db.Description, CodeLedger.Build(repo.Name, repo.Path, tickets, db.CurrentId));
        if (settings.Json) Console.WriteLine(JsonSerializer.Serialize(findings, BuildupJson.Options));
        else
        {
            foreach (var group in findings.GroupBy(f => f.Kind))
            {
                Console.WriteLine($"{group.Key} ({group.Count()})");
                foreach (var f in group) Console.WriteLine($"  {(f.Id is null ? "" : f.Id + "  ")}{f.Detail}");
            }
            Console.WriteLine(findings.Count == 0 ? $"{repo.Name}: the plan is complete." : $"{repo.Name}: {findings.Count} finding(s).");
        }
        return findings.Count == 0 ? 0 : 1;
    }
}
