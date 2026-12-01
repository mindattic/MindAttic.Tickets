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

        [CommandOption("--out <PATH>")]
        [Description("Write the ledger to this file instead of <REPO>/docs/CODE_LEDGER.md (a dry run).")]
        public string? Out { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        using var db = Db.Open(settings);
        var ledger = CodeLedger.Build(repo.Name, repo.Path, PlanTicket.Load(db, repo.Name), db.CurrentId);
        if (settings.Out is { } path) SourceFiles.WriteLf(Path.GetFullPath(path), ledger.Markdown());
        else ledger.Write(repo.Path);
        if (settings.Json) Console.WriteLine(JsonSerializer.Serialize(ledger.Rows, BuildupJson.Options));
        else Console.WriteLine($"{repo.Name} code ledger: {ledger.AccountedCount} of {ledger.Total} source files accounted ({ledger.Percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}%) -> {settings.Out ?? @"docs\CODE_LEDGER.md"}");
        // An assigned row that's kept despite not parsing cleanly is never silent (M.TIX-T633): always printed, --json included.
        foreach (var w in ledger.Warnings) Console.Error.WriteLine($"warning: {w}");
        return settings.Check && !ledger.Complete ? 1 : 0;
    }
}

/// <summary>
/// <c>tickets order [--out DIR]</c> (M.TIX-T553): the build order. Ranks every repo of the workspace simplest first and
/// writes BUILD_ORDER.md and build-order.json to &lt;root&gt;/docs/buildup; see <see cref="BuildOrder"/>.
/// </summary>
public sealed class OrderCommand : Command<OrderCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandOption("--out <DIR>")]
        [Description("Write the two files here instead of <root>/docs/buildup (a dry run).")]
        public string? Out { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var order = BuildOrder.Build(settings.Workspace.Repos(), PlanTicket.Load(db),
            BuildOrder.ArchivedOnGitHub(MindAttic.Tickets.Repos.GitHubIntake.Gh));
        var dir = settings.Out ?? Path.Combine(settings.Workspace.Root, BuildOrder.RelativeDir);
        order.Write(dir, BuildupJson.Options, DateTime.Now);
        Console.WriteLine($"Build order: {order.Rows.Count(r => r.Place is not null)} repos -> {Path.Combine(dir, "BUILD_ORDER.md")}");
        return 0;
    }
}
