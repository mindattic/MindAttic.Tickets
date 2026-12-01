using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Cli.Reasoning;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets change "&lt;request&gt;" [--repo X] [--apply]</c> (M.TIX-T695, M.TIX-T705): change intake, steps 2 and 3. The
/// Visionary's mid-build request is placed against the single source (<see cref="ChangeContext"/>, one model call through
/// Legion by the same path as <c>tickets reason</c>), decomposed into pieces plus the membranes it creates
/// (<see cref="ChangeDecompose"/>), and the affected container's build waves are shown before and after
/// (<see cref="ChangeOrder"/>). Dry run by default: the plan diff is printed and the reply cached, so <c>--apply</c> right
/// after writes exactly what was reviewed (the <c>tickets reason</c> cache, M.TIX-T640). A conflict files one question
/// (<see cref="ChangeQuestion"/>) and nothing else. Steps 1 and 4 (pause and resume) are the Orchestrator's (M.ORCH-T2532).
/// </summary>
public sealed class ChangeCommand : AsyncCommand<ChangeCommand.Settings>
{
    public sealed class Settings : PlanReasonSettings
    {
        [CommandArgument(0, "<REQUEST>")]
        [Description("The Visionary's change, in their words (quote it).")]
        public string Request { get; init; } = "";

        [CommandOption("--repo <NAME>")]
        [Description("Repo folder name. Default: the repo containing the current directory.")]
        public string? Repo { get; init; }

        [CommandOption("--apply")]
        [Description("File the plan: the pieces, links, reopens, priorities and (new scope) the SPEC line; a conflict files its one question.")]
        public bool Apply { get; init; }

        [CommandOption("--fresh")]
        [Description("Ignore a cached dry run of this request and ask the model again.")]
        public bool Fresh { get; init; }

        [CommandOption("--outline-chars <N>")]
        [Description("Cut the repo's open-tree outline handed to the model at this many characters. Default: 16000.")]
        public int OutlineChars { get; init; } = 16000;

        public override Spectre.Console.ValidationResult Validate() =>
            string.IsNullOrWhiteSpace(Request) ? Spectre.Console.ValidationResult.Error("Give the change as <REQUEST>.")
            : OutlineChars <= 0 ? Spectre.Console.ValidationResult.Error("--outline-chars must be greater than 0.")
            : base.Validate();

        internal Repo ResolveRepo()
        {
            var ws = Workspace;
            if (!string.IsNullOrWhiteSpace(Repo))
                return ws.Find(Repo) ?? throw new InvalidOperationException($"No repo named '{Repo}' under {ws.Root}.");
            return ws.Containing(Environment.CurrentDirectory)
                ?? throw new InvalidOperationException($"The current directory isn't inside a repo under {ws.Root}; pass --repo.");
        }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var repo = settings.ResolveRepo();
        ChangeContext ctx;
        using (var db = Db.Open(settings))
            ctx = ChangeContext.For(db, settings.Workspace, repo.Name, settings.Request, settings.SpecChars, settings.OutlineChars);
        var prompt = ChangePrompts.Change(ctx);
        if (settings.PromptOnly) { PlanReasonSettings.Print(prompt); return 0; }

        // The cache key is the request in its repo; the hash is the whole prompt, so a tree that moved on since the dry run
        // (a ticket closed, a SPEC line added) forces a fresh call instead of applying a stale plan.
        var cacheId = "change-" + Hex(repo.Name + "\n" + ctx.Request)[..16];
        var hash = Hex(prompt.System + "\n" + prompt.User);
        string provider, model, reply;
        var reused = false;
        if (!settings.Fresh && DesignCache.TryLoad(cacheId, hash) is { } hit)
        {
            (provider, model, reply) = hit;
            reused = true;
        }
        else
        {
            (provider, model, reply) = await settings.AskAsync(prompt);
            DesignCache.Save(cacheId, hash, provider, model, reply);
        }

        var plan = ChangeDecompose.WithMembranes(ChangeResponses.Parse(reply, ctx), ctx);
        var (before, after) = ChangeOrder.Of(plan, ctx);
        Print(plan, ctx, before, after, provider, model, reused);

        if (!settings.Apply)
        {
            Console.WriteLine(plan.IsConflict
                ? "(dry run: nothing written; --apply files the question for the Visionary, and no work)"
                : "(dry run: nothing written; --apply files exactly this)");
            return 0;
        }
        if (!reused) Console.Error.WriteLine("note: no reviewed dry run of this request matched the tree; applying the plan printed above.");

        using (var db = Db.Open(settings))
        {
            if (plan.IsConflict)
            {
                var q = ChangeQuestion.File(db, repo.Name, plan, ctx.Request);
                Console.WriteLine($"filed {q} (interview, proposed): the question for the Visionary; no work filed");
            }
            else Apply(db, repo, plan, ctx);
            Db.Rerender(db, settings);
        }
        DesignCache.Clear(cacheId);
        return 0;
    }

    private static string Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Show(string id, ChangeContext ctx) => ctx.Known.ContainsKey(id) ? id : $"[{id}]";

    private static void Print(ChangePlan plan, ChangeContext ctx, Waves before, Waves after, string provider, string model, bool reused)
    {
        Console.WriteLine($"Change for {ctx.Repo}: \"{ctx.Request}\"");
        Console.WriteLine($"({provider} {model}{(reused ? ", the reviewed dry run reused" : "")})");
        var where = plan.Container is { } c ? $" {c} · {ctx.Known[c].Title}" : "";
        Console.WriteLine($"Placement: {plan.Placement}{(plan.Placement == ChangePlan.Fits ? " under" : plan.Container is null ? "" : " near")}{where}");
        if (plan.Reason.Length > 0) Console.WriteLine($"  why: {plan.Reason}");
        if (plan.IsConflict)
        {
            Console.WriteLine($"  conflicts with: {plan.ConflictsWith}");
            Console.WriteLine($"? question for the Visionary: {plan.Question}");
        }
        else
        {
            Console.WriteLine("Plan diff:");
            foreach (var p in plan.Pieces)
            {
                var kind = p.Kind == ChangePlan.WorkKind ? p.Level : $"{p.Level}/{p.Kind}";
                Console.WriteLine($"  + {kind,-16} [{p.Key}] {p.Name} — {p.Summary}");
                Console.WriteLine($"      part-of {(p.Parent is null ? "(new epic)" : Show(p.Parent, ctx))}" +
                    (p.Requires.Count > 0 ? $"; requires {string.Join(", ", p.Requires.Select(r => Show(r, ctx)))}" : "") +
                    (p.Reason.Length > 0 ? $"\n      why: {p.Reason}" : ""));
            }
            foreach (var l in plan.Links)
                Console.WriteLine($"  + link             {Show(l.From, ctx)} requires {Show(l.Requires, ctx)}{(l.Reason.Length > 0 ? "  (" + l.Reason + ")" : "")}");
            foreach (var r in plan.Reopens)
                Console.WriteLine($"  ~ reopen           {r.Id} · {ctx.Known[r.Id].Title}  ({r.Reason})");
            if (plan.SpecLine is { Length: > 0 } s) Console.WriteLine($"  + SPEC §4 line     {s}");
            if (plan.Pieces.Count == 0 && plan.Links.Count == 0 && plan.Reopens.Count == 0)
                Console.WriteLine(plan.Dropped.Count > 0
                    ? "  (nothing left to file: every proposal was dropped, see below; rerun with --fresh, or name the container in the request)"
                    : "  (nothing to file)");
            var root = ChangeOrder.Root(plan, ctx);
            Console.WriteLine($"Build order{(root is null ? " (a new epic)" : $" under {root}")}:");
            Console.WriteLine("  before: " + string.Join("; ", ChangeWaves.Lines(before)));
            Console.WriteLine("  after:  " + string.Join("; ", ChangeWaves.Lines(after).Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"\b(p|m)\d+\b", "[$0]"))));
        }
        foreach (var d in plan.Dropped) Console.Error.WriteLine($"  {(d.Contains("re-seated", StringComparison.Ordinal) ? "adjusted" : "dropped")}: {d}");
    }

    /// <summary>Writes the plan: pieces (parents first), their levels, labels, part-of, priority and approval; requires
    /// links; reopens; for new scope the SPEC line and change-log row; and a note on the root container recording the
    /// change, so an agent resuming there reads what moved.</summary>
    private static void Apply(TicketsDb db, Repo repo, ChangePlan plan, ChangeContext ctx)
    {
        var root = ChangeOrder.Root(plan, ctx);
        var priority = root is null ? 0 : db.QueueState(root).Priority;
        var approve = plan.Placement == ChangePlan.Fits;
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Id(string x) => ids.TryGetValue(x, out var id) ? id : x;

        var pending = plan.Pieces.ToList();
        while (pending.Count > 0)
        {
            var ready = pending.Where(p => p.Parent is null || ctx.Known.ContainsKey(p.Parent) || ids.ContainsKey(p.Parent)).ToList();
            if (ready.Count == 0) throw new InvalidOperationException("The pieces' parents form a loop; nothing more was filed.");
            foreach (var p in ready)
            {
                var description = $"Filed by `tickets change` (M.TIX-T695) for the Visionary's request: \"{ctx.Request}\"\n\nPlacement: {plan.Placement}. Why: {p.Reason}";
                var t = db.Add(repo.Name, "feature", TicketRules.Open, p.Summary, "", description: description, name: p.Name);
                ids[p.Key] = t.Id;
                db.SetLevel(t.Id, p.Level);
                if (p.Kind != ChangePlan.WorkKind) db.AddLabels(t.Id, [p.Kind]);
                if (p.Parent is not null) db.AddLink(t.Id, Id(p.Parent), TicketsDb.PartOf);
                db.SetPriority(t.Id, priority);
                if (approve) db.Approve(t.Id);
                Console.WriteLine($"  filed {t.Id} [{p.Key}] ({(approve ? "approved" : "proposed")})  {p.Summary}");
                pending.Remove(p);
            }
        }
        foreach (var p in plan.Pieces)
            foreach (var r in p.Requires) db.AddLink(ids[p.Key], Id(r), TicketsDb.RequiresKind);
        foreach (var l in plan.Links) db.AddLink(Id(l.From), Id(l.Requires), TicketsDb.RequiresKind);
        foreach (var r in plan.Reopens)
        {
            try { db.Reopen(r.Id, $"tickets change: {r.Reason}"); Console.WriteLine($"  reopened {r.Id}  ({r.Reason})"); }
            catch (InvalidOperationException ex) { Console.Error.WriteLine($"  not reopened {r.Id}: {ex.Message}"); }
        }

        if (plan.Placement == ChangePlan.NewScope && plan.SpecLine is { Length: > 0 } line && plan.Pieces.Count > 0)
        {
            var top = ids[plan.Pieces[0].Key];
            var specPath = Path.Combine(repo.Path, "docs", "SPEC.md");
            if (File.Exists(specPath))
            {
                SourceFiles.WriteLf(specPath, ChangeSpec.Add(File.ReadAllText(specPath), line, top, DateTime.Now));
                Console.WriteLine($"  docs/SPEC.md: §4 line and change-log row added for {top}; commit it with the filed tickets (golden rule)");
            }
            else Console.Error.WriteLine($"  {repo.Name} has no docs/SPEC.md: add the line by hand: {line} ({top})");
        }

        var filed = string.Join(", ", plan.Pieces.Select(p => ids[p.Key]));
        var note = $"Change intake (`tickets change`, {plan.Placement}): \"{ctx.Request}\"\n\nFiled: {(filed.Length > 0 ? filed : "nothing")}" +
            (plan.Reopens.Count > 0 ? $"\nReopened: {string.Join(", ", plan.Reopens.Select(r => r.Id + " (" + r.Reason + ")"))}" : "") +
            "\nResume from each open leaf's handoff in the queue's new order; finished work stays closed unless reopened above.";
        if (root is not null) db.AddNote(root, TicketNoteCommand.DefaultAuthor(), note);
    }
}

/// <summary>Adds a new-scope change's line to a docs/SPEC.md (M.TIX-T705): under a "### Added by tickets change" heading at
/// the end of section 4 (made once), and a row at the end of the section 8 change-log table, both naming the ticket.</summary>
public static class ChangeSpec
{
    public const string Heading = "### Added by tickets change (M.TIX-T695)";

    public static string Add(string spec, string line, string id, DateTime when)
    {
        var lines = spec.Replace("\r\n", "\n").Split('\n').ToList();
        var item = $"- {line} — {id} — proposed";
        var five = lines.FindIndex(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^##\s+5\."));
        var at = five < 0 ? lines.Count : five;
        if (!lines.Contains(Heading))
        {
            lines.InsertRange(at, [Heading, item, ""]);
        }
        else
        {
            var h = lines.IndexOf(Heading);
            var end = h + 1;
            while (end < lines.Count && lines[end].StartsWith("- ", StringComparison.Ordinal)) end++;
            lines.Insert(end, item);
        }

        var eight = lines.FindIndex(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^##\s+8\."));
        if (eight >= 0)
        {
            var last = eight;
            for (var i = eight + 1; i < lines.Count && !lines[i].StartsWith("## ", StringComparison.Ordinal); i++)
                if (lines[i].StartsWith('|')) last = i;
            if (last > eight)
                lines.Insert(last + 1, $"| {when:yyyy-MM-dd} | New scope by `tickets change`: {line.Replace("|", "/")} | {id} |");
        }
        return string.Join('\n', lines);
    }
}
