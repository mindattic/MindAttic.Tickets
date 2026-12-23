using System.ComponentModel;
using System.Text.Json;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using MindAttic.Tickets.Repos;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets ticket review</c> (M.TIX-T1057): which of a repo's open tickets are finished, replaced or out of order, by the rules in
/// <see cref="TicketReview"/>, each with its evidence and what would be done about it. No model and nothing written.
/// </summary>
public sealed class TicketReviewCommand : Command<TicketReviewCommand.Settings>
{
    public sealed class Settings : RepoSettings
    {
        [CommandOption("--quiet-hours <N>")]
        [Description("A commit counts as finished work once none newer than this names the ticket. Default: 24.")]
        public double QuietHours { get; init; } = ReviewOptions.DefaultQuietHours;

        [CommandOption("--stale-days <N>")]
        [Description("A task nothing has happened to for this long is worth a judgement (age alone never closes one). Default: 30.")]
        public double StaleDays { get; init; } = ReviewOptions.DefaultStaleDays;

        [CommandOption("--working <ID>")]
        [Description("A ticket the caller knows is being worked, left alone like those the database says are (repeatable).")]
        public string[] Working { get; init; } = [];

        [CommandOption("--json")]
        public bool Json { get; init; }

        public override ValidationResult Validate() =>
            QuietHours is not (>= 0 and <= 24 * 3650) ? ValidationResult.Error("--quiet-hours is 0 or more")
            : StaleDays is not (> 0 and <= 3650) ? ValidationResult.Error("--stale-days is more than 0")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        using var db = Db.Open(settings);
        var (report, unknown) = Look(db, repo, settings);
        if (settings.Json) Console.WriteLine(JsonSerializer.Serialize(Json(report, unknown), new JsonSerializerOptions { WriteIndented = true }));
        else Print(report, unknown);
        return 0;
    }

    /// <summary>Reviews <paramref name="repo"/>, with why it can't be told what is being worked when it can't.</summary>
    internal static (ReviewReport Report, string? Unknown) Look(TicketsDb db, Repo repo, Settings settings)
    {
        var open = db.Tickets(repo.Name).Where(t => t.Ticket.Status == TicketRules.Open).Select(t => t.Ticket.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var commits = ReviewWork.OnMain(repo.Path);
        var worked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in settings.Working) worked.TryAdd(id.Trim(), "being worked, says the caller");
        string? unknown = null;
        if (db.MeshHeld(open, MeshFence.Load()) is { } held)
            foreach (var (id, who) in held) worked.TryAdd(id, who);
        else unknown = "the mesh's claims can't be read here";
        if (ReviewWork.Uncommitted(repo.Path, commits, open) is { } uncommitted)
            foreach (var (id, where) in uncommitted) worked.TryAdd(id, where);
        else unknown = "git can't say what is uncommitted in the checkout";
        return (TicketReview.Find(db, repo.Name, commits, new ReviewOptions(settings.QuietHours, settings.StaleDays), DateTime.UtcNow, worked), unknown);
    }

    internal static string GradeName(ReviewGrade grade) => grade switch
    {
        ReviewGrade.Clear => "clear", ReviewGrade.Order => "order", ReviewGrade.Doubtful => "doubtful", _ => "proposed",
    };

    private static object Json(ReviewReport report, string? unknown) => new
    {
        repo = report.Repo,
        unknown,
        findings = report.Findings.Select(f => new
        {
            id = f.TicketId, kind = f.Kind, grade = GradeName(f.Grade), evidence = f.Evidence, action = f.Action, by = f.By, priority = f.Priority, applies = f.Applies,
        }),
        worked = report.Worked.Select(w => new { id = w.Key, why = w.Value }),
    };

    private static void Print(ReviewReport report, string? unknown)
    {
        foreach (var group in report.Findings.GroupBy(f => f.Grade))
        {
            AnsiConsole.MarkupLine(Output.Heading($"{GradeName(group.Key)} ({group.Count()})"));
            foreach (var f in group)
                AnsiConsole.MarkupLine($"  {Output.Esc(f.TicketId)} [cyan]{Output.Esc(f.Kind)}[/]: {Output.Esc(f.Evidence)} [grey]→ {Output.Esc(f.Action)}[/]");
        }
        AnsiConsole.MarkupLine($"[grey]{report.Findings.Count} finding(s) in {Output.Esc(report.Repo)}; {report.Worked.Count} open ticket(s) left out because someone is on them.[/]");
        if (unknown is not null) AnsiConsole.MarkupLine($"[yellow]{Output.Esc(unknown)}: some of these may be being worked.[/]");
    }
}
