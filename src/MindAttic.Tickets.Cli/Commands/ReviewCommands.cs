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
/// <see cref="TicketReview"/>, each with its evidence and what would be done about it. Nothing is written unless
/// <c>--apply</c> (M.TIX-T1058), which acts only on the clear ones and the missing priorities.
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

        [CommandOption("--apply")]
        [Description("Close the clear ones, with the evidence as their note (tickets ticket reopen undoes it), and give a task with no priority its feature's. Everything else is only listed.")]
        public bool Apply { get; init; }

        [CommandOption("--max-close <N>")]
        [Description("With --apply: close at most this many a run; the rest are counted. Default: 10.")]
        public int MaxClose { get; init; } = 10;

        [CommandOption("--json")]
        public bool Json { get; init; }

        public override ValidationResult Validate() =>
            QuietHours is not (>= 0 and <= 24 * 3650) ? ValidationResult.Error("--quiet-hours is 0 or more")
            : StaleDays is not (> 0 and <= 3650) ? ValidationResult.Error("--stale-days is more than 0")
            : MaxClose < 0 ? ValidationResult.Error("--max-close is 0 or more")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        using var db = Db.Open(settings);
        var (report, unknown) = Look(db, repo, settings);
        var done = settings.Apply ? Apply(db, report, unknown, settings) : null;
        if (settings.Json) Console.WriteLine(JsonSerializer.Serialize(Json(report, unknown, done), new JsonSerializerOptions { WriteIndented = true }));
        else Print(report, unknown, done);
        return 0;
    }

    /// <summary>What <c>--apply</c> did about each finding it acts on, by ticket, and the tickets closed above them.</summary>
    internal sealed record Applied(IReadOnlyDictionary<string, string> Closed, IReadOnlyDictionary<string, long> Ordered,
        IReadOnlyDictionary<string, string> Left, IReadOnlyList<string> RolledUp);

    /// <summary>Closes the clear ones, at most <c>--max-close</c>, and fills the missing priorities. Nothing when it can't be told
    /// what is being worked.</summary>
    private static Applied Apply(TicketsDb db, ReviewReport report, string? unknown, Settings settings)
    {
        var (closed, ordered, left, above) = (new Dictionary<string, string>(), new Dictionary<string, long>(), new Dictionary<string, string>(), new List<string>());
        var fence = MeshFence.Load();
        var todo = report.Findings.Where(f => f.Applies).ToList();
        var by = todo.Where(f => f.Grade == ReviewGrade.Clear).ToDictionary(f => f.TicketId, StringComparer.OrdinalIgnoreCase);
        // One replaced by another that goes too is closed before it, while that one still stands in for it.
        int Depth(ReviewFinding f) => f.By is { } next && by.TryGetValue(next, out var g) ? 1 + Depth(g) : 0;
        foreach (var f in todo.OrderByDescending(Depth))
        {
            if (unknown is not null) { left[f.TicketId] = unknown; continue; }
            if (f.Grade == ReviewGrade.Clear && closed.Count >= settings.MaxClose) { left[f.TicketId] = $"over --max-close {settings.MaxClose}; the next run takes it"; continue; }
            var (tickets, why) = db.ApplyReviewed(f, report, fence);
            if (why is not null) left[f.TicketId] = why;
            else if (f.Priority is { } priority) ordered[f.TicketId] = priority;
            else
            {
                closed[f.TicketId] = $"{tickets[0].Status}, ref {tickets[0].Ref}";
                above.AddRange(tickets.Skip(1).Select(t => t.Id));
            }
        }
        if (closed.Count + ordered.Count > 0) Db.Rerender(db, settings);
        return new(closed, ordered, left, above);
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

    private static object Json(ReviewReport report, string? unknown, Applied? done) => new
    {
        repo = report.Repo,
        unknown,
        findings = report.Findings.Select(f => new
        {
            id = f.TicketId, kind = f.Kind, grade = GradeName(f.Grade), evidence = f.Evidence, action = f.Action, by = f.By, priority = f.Priority, applies = f.Applies,
        }),
        worked = report.Worked.Select(w => new { id = w.Key, why = w.Value }),
        applied = done is null ? null : new { closed = done.Closed, ordered = done.Ordered, left = done.Left, rolledUp = done.RolledUp },
    };

    private static void Print(ReviewReport report, string? unknown, Applied? done)
    {
        foreach (var group in report.Findings.GroupBy(f => f.Grade))
        {
            AnsiConsole.MarkupLine(Output.Heading($"{GradeName(group.Key)} ({group.Count()})"));
            foreach (var f in group)
                AnsiConsole.MarkupLine($"  {Output.Esc(f.TicketId)} [cyan]{Output.Esc(f.Kind)}[/]: {Output.Esc(f.Evidence)} [grey]→ {Output.Esc(f.Action)}[/]");
        }
        AnsiConsole.MarkupLine($"[grey]{report.Findings.Count} finding(s) in {Output.Esc(report.Repo)}; {report.Worked.Count} open ticket(s) left out because someone is on them.[/]");
        if (unknown is not null) AnsiConsole.MarkupLine($"[yellow]{Output.Esc(unknown)}: some of these may be being worked.[/]");
        if (done is null) return;
        AnsiConsole.MarkupLine(Output.Heading($"applied: {done.Closed.Count} closed, {done.Ordered.Count} given a priority, {done.Left.Count} left"));
        foreach (var (id, how) in done.Closed) AnsiConsole.MarkupLine($"  {Output.Esc(id)} {Output.Esc(how)}");
        foreach (var id in done.RolledUp) AnsiConsole.MarkupLine($"  {Output.Esc(id)} closed with its last part");
        foreach (var (id, priority) in done.Ordered) AnsiConsole.MarkupLine($"  {Output.Esc(id)} priority {priority}");
        foreach (var (id, why) in done.Left) AnsiConsole.MarkupLine($"  {Output.Esc(id)} left: {Output.Esc(why)}");
    }
}
