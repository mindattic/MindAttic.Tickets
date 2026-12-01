using System.ComponentModel;
using System.Text.Json;
using MindAttic.Tickets.Buildup;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>Options for the build-up commands that act on one repo, named as an argument (MAT-T484).</summary>
public class BuildupRepoSettings : WorkspaceSettings
{
    [CommandArgument(0, "<REPO>")]
    [Description("The repo's folder name, e.g. KnowYourMech.")]
    public string RepoName { get; init; } = "";

    public Repo ResolveRepo() =>
        Workspace.Find(RepoName) ?? throw new InvalidOperationException($"No repo named '{RepoName}' under {Workspace.Root}.");
}

internal static class BuildupJson
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}

/// <summary>
/// <c>tickets ledger &lt;REPO&gt; [--json] [--check]</c> (M.TIX-T552): the comb. Writes the repo's docs/CODE_LEDGER.md, every
/// tracked source file and the seated ticket that accounts for it; see <see cref="CodeLedger"/>.
/// </summary>
public sealed class LedgerCommand : Command<LedgerCommand.Settings>
{
    public sealed class Settings : BuildupRepoSettings
    {
        [CommandOption("--json")]
        [Description("Also print every file's row as JSON on stdout.")]
        public bool Json { get; init; }

        [CommandOption("--check")]
        [Description("Exit 1 when any file is not accounted (for a hook or a coordinator).")]
        public bool Check { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        using var db = Db.Open(settings);
        var ledger = CodeLedger.Build(repo.Name, repo.Path, PlanTicket.Load(db, repo.Name));
        ledger.Write(repo.Path);
        if (settings.Json) Console.WriteLine(JsonSerializer.Serialize(ledger.Rows, BuildupJson.Options));
        else Console.WriteLine($"{repo.Name} code ledger: {ledger.AccountedCount} of {ledger.Total} source files accounted ({ledger.Percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}%) -> docs\\CODE_LEDGER.md");
        return settings.Check && !ledger.Complete ? 1 : 0;
    }
}
