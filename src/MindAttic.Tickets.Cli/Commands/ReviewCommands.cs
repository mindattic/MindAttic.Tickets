using System.ComponentModel;
using System.Text.Json;
using MindAttic.Tickets.Cli.Reasoning;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using MindAttic.Tickets.Repos;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets ticket review</c> (M.TIX-T1057): which of a repo's open tickets are finished, replaced or out of order, by the rules in
/// <see cref="TicketReview"/>, each with its evidence and what would be done about it. Nothing is written unless
/// <c>--apply</c> (M.TIX-T1058), which acts only on the clear ones and the missing priorities, or
/// <c>--judge</c> (M.TIX-T1059), which asks one small model about the doubtful ones and records its answers as proposals.
/// </summary>
public sealed class TicketReviewCommand : AsyncCommand<TicketReviewCommand.Settings>
{
    internal const string Name = "find";

    /// <summary>Spectre.Console.Cli doesn't give a branch's options to its default command, so Program.cs puts <see cref="Name"/>
    /// into <c>ticket review [options]</c> before it is parsed (M.TIX-T1059).</summary>
    internal static string[] RewriteArgv(string[] args) =>
        args is [var ticket, var review, ..] && ticket.Equals("ticket", StringComparison.OrdinalIgnoreCase) && review.Equals("review", StringComparison.OrdinalIgnoreCase)
            && (args.Length == 2 || (args[2].StartsWith('-') && args[2] is not ("-h" or "--help")))
            ? [ticket, review, Name, .. args[2..]] : args;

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

        [CommandOption("--judge")]
        [Description("Ask one small model about the doubtful tickets that changed since they were last judged, and propose what it finds obsolete or misranked to the owner: a label and a note; status and priority stay. No call when there are none.")]
        public bool Judge { get; init; }

        [CommandOption("--max-judge <N>")]
        [Description("With --judge: ask about at most this many tickets a run. Default: 40.")]
        public int MaxJudge { get; init; } = 40;

        [CommandOption("--model <MODEL>")]
        [Description("With --judge: the model to ask. Default: the provider's smallest.")]
        public string? Model { get; init; }

        [CommandOption("--provider <ID>")]
        [Description("With --judge: the Legion provider the model is of. Default: told by the model's name, else claude.")]
        public string? Provider { get; init; }

        [CommandOption("--max-tokens <N>")]
        [Description("With --judge: the reply's token budget. Default: 6000.")]
        public int MaxTokens { get; init; } = 6000;

        [CommandOption("--timeout <SECONDS>")]
        [Description("With --judge: how long to wait for the model. Default: 120.")]
        public int TimeoutSeconds { get; init; } = 120;

        [CommandOption("--dry-run")]
        [Description("With --judge: print the prompt and its size; no call, nothing written.")]
        public bool DryRun { get; init; }

        [CommandOption("--json")]
        public bool Json { get; init; }

        public override ValidationResult Validate() =>
            QuietHours is not (>= 0 and <= 24 * 3650) ? ValidationResult.Error("--quiet-hours is 0 or more")
            : StaleDays is not (> 0 and <= 3650) ? ValidationResult.Error("--stale-days is more than 0")
            : DryRun && (!Judge || Apply) ? ValidationResult.Error("--dry-run goes with --judge, and not with --apply")
            : MaxJudge < 1 || MaxTokens < 1 || TimeoutSeconds < 1 ? ValidationResult.Error("--max-judge, --max-tokens and --timeout are 1 or more")
            : MaxClose < 0 ? ValidationResult.Error("--max-close is 0 or more")
            : ValidationResult.Success();
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        using var db = Db.Open(settings);
        var (report, unknown) = Look(db, repo, settings);
        var done = settings.Apply ? Apply(db, report, unknown, settings) : null;
        // What --apply wrote is history the judging would otherwise take for someone else's change.
        var (now, nowUnknown) = settings.Judge && done is not null ? Look(db, repo, settings) : (report, unknown);
        var question = settings.Judge ? ReviewPrompts.Question(db.Graph(), db.AllLabels(), db.QueueStates(), now, settings.MaxJudge) : null;
        if (settings.DryRun)
        {
            var prompt = ReviewPrompts.Prompt(repo.Name, question!);
            var size = prompt.System.Length + prompt.User.Length;
            Console.WriteLine($"=== system ===\n{prompt.System}\n\n=== user ===\n{prompt.User}");
            Console.WriteLine($"({question!.Candidates.Count} ticket(s) to judge, {question.LeftOver} over --max-judge; {size} characters, about {size / 4} tokens; --dry-run, no call made)");
            return 0;
        }
        var judged = question is null ? null : await JudgeAsync(db, repo.Name, question, nowUnknown, settings);
        if (settings.Json) Console.WriteLine(JsonSerializer.Serialize(Json(report, unknown, done, judged), new JsonSerializerOptions { WriteIndented = true }));
        else Print(report, unknown, done, judged);
        return 0;
    }

    /// <summary>What <c>--judge</c> came to: how many tickets were asked about and left for the next run, what it proposed, and the
    /// call. <see cref="Failed"/> is why there was no answer; what <c>--apply</c> did before it stands either way.</summary>
    internal sealed record Judged(int Asked, int LeftOver, IReadOnlyList<ReviewProposal> Proposed, IReadOnlyList<string> Dropped, string? Model, long Tokens, string? Failed);

    private static async Task<Judged> JudgeAsync(TicketsDb db, string repo, ReviewQuestion question, string? unknown, Settings settings)
    {
        if (question.Candidates.Count == 0) return new(0, 0, [], [], null, 0, null);
        if (unknown is not null) return new(0, question.Candidates.Count + question.LeftOver, [], [], null, 0, unknown);
        string model, reply;
        long tokens;
        try
        {
            (model, reply, tokens) = await PlanModel.AskSmallAsync(ReviewPrompts.Prompt(repo, question), settings.Model, settings.Provider, settings.MaxTokens, TimeSpan.FromSeconds(settings.TimeoutSeconds));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return new(0, question.Candidates.Count + question.LeftOver, [], [], settings.Model, 0, ex.Message.Split('\n')[0]);
        }
        ReviewAnswers answers;
        try { answers = ReviewPrompts.Parse(reply, question); }
        catch (InvalidOperationException ex) { return new(question.Candidates.Count, question.LeftOver, [], [], model, tokens, ex.Message); }
        var dropped = answers.Dropped.ToList();
        var proposed = new List<ReviewProposal>();
        var fence = MeshFence.Load();
        // One the reply says nothing about wasn't judged; the next run asks again.
        foreach (var c in question.Candidates.Where(c => answers.Answered.Contains(c.Id)))
        {
            var p = answers.Obsolete.GetValueOrDefault(c.Id);
            if (db.RecordJudgement(c.Id, c.JudgedOn, p, c.Trail, fence) is { } left) dropped.Add($"{c.Id}: {left}");
            else if (p is not null) proposed.Add(p);
        }
        // A rank is about the feature, which isn't one of the tickets asked about and may be in another repo.
        var trails = new Dictionary<string, IReadOnlyDictionary<string, ReviewTrail>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in answers.Ranks)
        {
            var of = db.Ticket(p.TicketId)!.Value.Repo;
            var trail = (trails.TryGetValue(of, out var t) ? t : trails[of] = db.ReviewTrails(of)).GetValueOrDefault(p.TicketId) ?? ReviewTrail.None;
            var on = TicketsDb.JudgedOn(trail, TicketsDb.RankQuestion);
            if (TicketsDb.WasJudged(trail, on)) dropped.Add($"rank of {p.TicketId}: judged before, and unchanged since");
            else if (db.RecordJudgement(p.TicketId, on, p, trail, fence) is { } left) dropped.Add($"rank of {p.TicketId}: {left}");
            else proposed.Add(p);
        }
        return new(question.Candidates.Count, question.LeftOver, proposed, dropped, model, tokens, null);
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

    private static object Json(ReviewReport report, string? unknown, Applied? done, Judged? judged) => new
    {
        repo = report.Repo,
        unknown,
        findings = report.Findings.Select(f => new
        {
            id = f.TicketId, kind = f.Kind, grade = GradeName(f.Grade), evidence = f.Evidence, action = f.Action, by = f.By, priority = f.Priority, applies = f.Applies,
        }),
        worked = report.Worked.Select(w => new { id = w.Key, why = w.Value }),
        applied = done is null ? null : new { closed = done.Closed, ordered = done.Ordered, left = done.Left, rolledUp = done.RolledUp },
        judged = judged is null ? null : new
        {
            asked = judged.Asked, leftOver = judged.LeftOver, model = judged.Model, tokens = judged.Tokens, failed = judged.Failed, dropped = judged.Dropped,
            proposed = judged.Proposed.Select(p => new { id = p.TicketId, by = p.By, rank = p.Rank, reason = p.Reason }),
        },
    };

    private static void Print(ReviewReport report, string? unknown, Applied? done, Judged? judged)
    {
        foreach (var group in report.Findings.GroupBy(f => f.Grade))
        {
            AnsiConsole.MarkupLine(Output.Heading($"{GradeName(group.Key)} ({group.Count()})"));
            foreach (var f in group)
                AnsiConsole.MarkupLine($"  {Output.Esc(f.TicketId)} [cyan]{Output.Esc(f.Kind)}[/]: {Output.Esc(f.Evidence)} [grey]→ {Output.Esc(f.Action)}[/]");
        }
        AnsiConsole.MarkupLine($"[grey]{report.Findings.Count} finding(s) in {Output.Esc(report.Repo)}; {report.Worked.Count} open ticket(s) left out because someone is on them.[/]");
        if (unknown is not null) AnsiConsole.MarkupLine($"[yellow]{Output.Esc(unknown)}: some of these may be being worked.[/]");
        PrintApplied(done);
        if (judged is null) return;
        AnsiConsole.MarkupLine(Output.Heading($"judged: {judged.Asked} ticket(s) asked about, {judged.Proposed.Count} proposed, {judged.LeftOver} left for the next run"));
        if (judged.Asked + judged.LeftOver == 0) AnsiConsole.MarkupLine("[grey]  nothing doubtful has changed since it was last judged; no call made[/]");
        if (judged.Failed is { } failed) AnsiConsole.MarkupLine($"[yellow]  no judgement: {Output.Esc(failed)}[/]");
        foreach (var p in judged.Proposed)
            AnsiConsole.MarkupLine($"  {Output.Esc(p.TicketId)} {(p.Rank is { } rank ? $"rank {rank}" : "obsolete" + (p.By is { } by ? $", replaced by {Output.Esc(by)}" : ""))}: {Output.Esc(p.Reason)}");
        foreach (var d in judged.Dropped) AnsiConsole.MarkupLine($"[grey]  not used: {Output.Esc(d)}[/]");
        if (judged.Model is { } model) AnsiConsole.MarkupLine($"[grey]  {Output.Esc(model)}, {judged.Tokens} tokens[/]");
    }

    private static void PrintApplied(Applied? done)
    {
        if (done is null) return;
        AnsiConsole.MarkupLine(Output.Heading($"applied: {done.Closed.Count} closed, {done.Ordered.Count} given a priority, {done.Left.Count} left"));
        foreach (var (id, how) in done.Closed) AnsiConsole.MarkupLine($"  {Output.Esc(id)} {Output.Esc(how)}");
        foreach (var id in done.RolledUp) AnsiConsole.MarkupLine($"  {Output.Esc(id)} closed with its last part");
        foreach (var (id, priority) in done.Ordered) AnsiConsole.MarkupLine($"  {Output.Esc(id)} priority {priority}");
        foreach (var (id, why) in done.Left) AnsiConsole.MarkupLine($"  {Output.Esc(id)} left: {Output.Esc(why)}");
    }
}

public sealed class ReviewAnswerSettings : RepoSettings
{
    [CommandArgument(0, "<ID>")]
    [Description("The ticket with the proposal, e.g. M.TIX-T5.")]
    public string Id { get; init; } = "";
}

/// <summary><c>tickets ticket review accept &lt;ID&gt;</c> (M.TIX-T1059): the owner says yes to what the review proposed.</summary>
public sealed class TicketReviewAcceptCommand : Command<ReviewAnswerSettings>
{
    public override int Execute(CommandContext context, ReviewAnswerSettings settings)
    {
        using var db = Db.Open(settings);
        var done = db.AcceptProposal(settings.Id, TicketNoteCommand.DefaultAuthor(), MeshFence.Load());
        Db.Rerender(db, settings);
        foreach (var t in done.Closed) Console.WriteLine($"{t.Id} {t.Status}: {t.Ref}");
        if (done.Proposal.Rank is { } rank) Console.WriteLine($"{string.Join(", ", done.Ranked)} priority {rank}");
        foreach (var (id, why) in done.Kept) Console.WriteLine($"{id} left as it is: {why}");
        return 0;
    }
}

/// <summary><c>tickets ticket review decline &lt;ID&gt;</c> (M.TIX-T1059): the owner says no; it isn't proposed again until the ticket changes.</summary>
public sealed class TicketReviewDeclineCommand : Command<ReviewAnswerSettings>
{
    public override int Execute(CommandContext context, ReviewAnswerSettings settings)
    {
        using var db = Db.Open(settings);
        Console.WriteLine($"{db.DeclineProposal(settings.Id).TicketId} stays as it is; the proposal is declined");
        return 0;
    }
}
