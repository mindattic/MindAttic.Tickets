using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MindAttic.Legion;
using MindAttic.Tickets.Cli.Reasoning;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>Options shared by the commands that ask a model to reason over the plan (M.TIX-T543).</summary>
public class PlanReasonSettings : WorkspaceSettings
{
    [CommandOption("--provider <ID>")]
    [Description("Ask this Legion provider only (claude, openai, ...). Default: the first of Legion's trusted providers with a key.")]
    public string? Provider { get; init; }

    [CommandOption("--tier <TIER>")]
    [Description("Legion model tier: low, medium, high, higher or highest. Default: high.")]
    public string Tier { get; init; } = "high";

    [CommandOption("--max-tokens <N>")]
    [Description("The reply's token budget. Default: 4000.")]
    public int MaxTokens { get; init; } = 4000;

    [CommandOption("--timeout <SECONDS>")]
    [Description("How long to wait for the model. Default: 180.")]
    public int TimeoutSeconds { get; init; } = 180;

    [CommandOption("--spec-chars <N>")]
    [Description("Cut the docs/SPEC.md text handed to the model at this many characters. Default: 12000.")]
    public int SpecChars { get; init; } = 12000;

    [CommandOption("--prompt-only")]
    [Description("Print the prompt and stop: no model call, nothing written.")]
    public bool PromptOnly { get; init; }

    public override Spectre.Console.ValidationResult Validate() =>
        MaxTokens <= 0 || TimeoutSeconds <= 0 || SpecChars <= 0
            ? Spectre.Console.ValidationResult.Error("--max-tokens, --timeout and --spec-chars must be greater than 0.")
            : Spectre.Console.ValidationResult.Success();

    internal async Task<(string Provider, string Model, string Reply)> AskAsync(PlanPrompt prompt)
    {
        var answer = await PlanModel.AskAsync(prompt, Provider, PlanModel.ParseTier(Tier), MaxTokens, TimeSpan.FromSeconds(TimeoutSeconds));
        // M.TIX-T674: a fallback (the chain's requested provider went unhealthy or empty mid-pass) must be visible,
        // not just whichever provider happened to answer.
        var requested = Provider ?? LlmProviderCatalog.DefaultIds.First();
        if (!string.Equals(answer.Provider, requested, StringComparison.OrdinalIgnoreCase))
            Console.Error.WriteLine($"warning: asked for {requested}, {answer.Provider} answered instead (fallback)");
        return answer;
    }

    internal static void Print(PlanPrompt prompt) =>
        Console.WriteLine("=== system ===\n" + prompt.System + "\n\n=== user ===\n" + prompt.User);
}

/// <summary>
/// <c>tickets reason &lt;ID&gt; [--dry-run]</c> (M.TIX-T549): an architecture pass on a container. The container, its children,
/// its docs/SPEC.md section and docs/ECOSYSTEM.md's owner table go to one model through Legion, which designs how the parts
/// fit (parts, interfaces, data, order, risks, owners); the design replaces the container description's "## Design" section.
/// </summary>
public sealed class ReasonCommand : AsyncCommand<ReasonCommand.Settings>
{
    public sealed class Settings : PlanReasonSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("The container to design: an epic, feature or story (e.g. KYM-T21), or a milestone's MS-n id (M.TIX-T610).")]
        public string Id { get; init; } = "";

        [CommandOption("--dry-run")]
        [Description("Print the design without writing it.")]
        public bool DryRun { get; init; }

        [CommandOption("--fresh")]
        [Description("Ignore a cached --dry-run design for this container and call the model again.")]
        public bool Fresh { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var isMilestone = TicketsDb.IsMilestoneId(settings.Id);
        PlanContext plan;
        using (var db = Db.Open(settings))
            plan = isMilestone
                ? PlanContext.ForMilestone(db, settings.Workspace, settings.Id, settings.SpecChars)
                : PlanContext.ForTicket(db, settings.Workspace, settings.Id, settings.SpecChars);
        var prompt = PlanPrompts.Reason(plan);
        if (settings.PromptOnly) { PlanReasonSettings.Print(prompt); return 0; }

        var id = plan.Container!.Id;
        var hash = DesignCache.Hash(plan);
        // M.TIX-T640: a real run shortly after a matching --dry-run writes exactly the design that was reviewed,
        // instead of risking a second model call answering differently; a changed tree (hash differs) or --fresh
        // forces a fresh call.
        string provider, model, design;
        if (!settings.DryRun && !settings.Fresh && DesignCache.TryLoad(id, hash) is { } hit)
        {
            (provider, model, design) = hit;
            DesignCache.Clear(id);
        }
        else
        {
            string reply;
            (provider, model, reply) = await settings.AskAsync(prompt);
            design = PlanResponses.DesignSection(reply);
            // M.TIX-T636/R34: the design is never trusted blindly just because the prompt told it what's true - flagged,
            // not silently fixed (editing the model's prose precisely enough to "fix" it isn't reliable either).
            foreach (var c in DesignCheck.OwnerContradictions(design, plan.OwnerTable))
                Console.Error.WriteLine($"warning: {c}");
            if (settings.DryRun) DesignCache.Save(id, hash, provider, model, design);
        }
        if (settings.DryRun)
        {
            Console.WriteLine(design);
            Console.WriteLine($"({provider} {model}; --dry-run, nothing written)");
            return 0;
        }
        using (var db = Db.Open(settings))
        {
            // A milestone has no other description section to merge against (M.TIX-T610: it carries only a Goal and a
            // design, nothing else), so its own column takes the body alone, without the "## Design" wrapper a ticket's
            // mixed-section description needs.
            var changed = isMilestone
                ? db.SetMilestoneDesign(id, MindAttic.Tickets.Buildup.DescriptionSections.Read(design, PlanResponses.DesignHeading))
                : db.SetDescription(id, PlanResponses.MergeDesign(db.Description(id), design));
            var showWith = isMilestone ? "tickets milestone show" : "tickets ticket show";
            Console.WriteLine(changed ? $"{id} design written ({provider} {model}); review it with '{showWith} {id}'" : $"{id} design unchanged");
        }
        return 0;
    }
}

/// <summary>
/// <c>tickets gaps &lt;ID|repo&gt; [--apply]</c> (M.TIX-T550): finds the stories missing between a container's children:
/// requires links that should exist, the membrane that joins them, and stories its acceptance needs that no child covers.
/// --apply files each story as a proposed (unapproved) level-story ticket part-of the container, so the owner approves
/// before work; missing links between existing tickets are printed as commands for the owner to run, never written.
/// </summary>
public sealed class GapsCommand : AsyncCommand<GapsCommand.Settings>
{
    public sealed class Settings : PlanReasonSettings
    {
        [CommandArgument(0, "<TARGET>")]
        [Description("A container ticket (e.g. KYM-T21), or a repo name to reason over its open epics.")]
        public string Target { get; init; } = "";

        [CommandOption("--apply")]
        [Description("File the proposed stories as proposed tickets part-of the container.")]
        public bool Apply { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        PlanContext plan;
        using (var db = Db.Open(settings))
            plan = db.Ticket(settings.Target) is not null
                ? PlanContext.ForTicket(db, settings.Workspace, settings.Target, settings.SpecChars)
                : PlanContext.ForRepo(db, settings.Workspace, settings.Target, settings.SpecChars);
        var prompt = PlanPrompts.Gaps(plan);
        if (settings.PromptOnly) { PlanReasonSettings.Print(prompt); return 0; }

        var (provider, model, reply) = await settings.AskAsync(prompt);
        var gaps = PlanResponses.ParseGaps(reply, plan.KnownIds);
        // M.TIX-T611: the model only sees the container's direct children, so it can propose a link two of their own
        // tasks (or deeper descendants) already have; the whole subtree, rolled up, drops those as already satisfied.
        List<LinkProposal> links;
        List<string> alreadySatisfied = [];
        using (var db = Db.Open(settings))
        {
            var graph = db.Graph();
            links = [.. gaps.Links.Where(l => !graph.RolledUpRequires(l.From, l.Requires))];
            alreadySatisfied = [.. gaps.Links.Where(l => graph.RolledUpRequires(l.From, l.Requires)).Select(l => $"{l.From} requires {l.Requires}")];
        }
        var where = plan.Container?.Id ?? plan.Repo;
        Console.WriteLine($"{where}: {links.Count} missing link(s), {gaps.Stories.Count} missing stor(ies) ({provider} {model})");
        foreach (var l in links)
            Console.WriteLine($"  link   tickets ticket link {l.From} requires {l.Requires}\n         why: {l.Reason}");
        foreach (var s in gaps.Stories)
            Console.WriteLine($"  {s.Kind,-10} {s.Summary}{(s.Requires.Count > 0 ? "  [requires " + string.Join(", ", s.Requires) + "]" : "")}\n         why: {s.Reason}");
        foreach (var d in gaps.Dropped) Console.Error.WriteLine($"  dropped: {d}");
        foreach (var a in alreadySatisfied) Console.Error.WriteLine($"  already satisfied further down the subtree: {a}");

        if (!settings.Apply || gaps.Stories.Count == 0) return 0;
        if (plan.Container is not { } container)
            throw new InvalidOperationException("--apply needs a container ticket: a repo has no ticket to file stories under. Run gaps on one of its epics.");
        using (var db = Db.Open(settings))
        {
            var priority = db.QueueState(container.Id).Priority;
            foreach (var s in gaps.Stories)
            {
                var description = $"Proposed by `tickets gaps {container.Id}` ({s.Kind}): {s.Reason}";
                var t = db.Add(plan.Repo, container.Type, TicketRules.Open, s.Summary, "", description: description, name: s.Name);
                db.AddLink(t.Id, container.Id, TicketsDb.PartOf);
                db.SetLevel(t.Id, TicketsDb.LevelStory);
                if (s.Kind == PlanResponses.MembraneKind) db.AddLabels(t.Id, [PlanResponses.MembraneKind]);
                foreach (var r in s.Requires) db.AddLink(t.Id, r, TicketsDb.RequiresKind);
                db.SetPriority(t.Id, priority);
                Console.WriteLine($"  filed {t.Id} (proposed)  {t.Summary}");
            }
            Db.Rerender(db, settings);
        }
        Console.WriteLine($"Approve the ones you want with 'tickets ticket approve <ID>'; reject the rest with 'tickets ticket reject <ID> --reason ...'.");
        return 0;
    }
}

/// <summary>
/// <c>tickets reason --dry-run</c>'s design, cached by container id and a hash of the inputs that shaped it, so a
/// real run shortly afterwards writes the same design that was reviewed instead of risking a second model call
/// answering differently (M.TIX-T640). One file per container under the user's local app-data folder; each entry is
/// used at most once (cleared on the matching real run) so a stale design is never reused twice.
/// </summary>
internal static class DesignCache
{
    private static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindAttic", "Tickets", "reason-cache");

    private static string PathFor(string id) => Path.Combine(Dir, Uri.EscapeDataString(id) + ".json");

    /// <summary>A hash of everything the prompt is built from, besides the container itself: if this changes, the
    /// tree has moved on and a cached design no longer applies.</summary>
    internal static string Hash(PlanContext plan)
    {
        var text = string.Join('\n', plan.Children.Select(c => $"{c.Id}|{c.Name}|{c.Summary}|{c.Status}|{c.Description}|{string.Join(',', c.Requires)}"))
            + "\n---\n" + plan.Spec + "\n---\n" + plan.OwnerTable + "\n---\n" + string.Join('\n', plan.SubtreeRequires) + "\n---\n" + plan.Interfaces;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    internal static void Save(string id, string hash, string provider, string model, string design)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(PathFor(id), JsonSerializer.Serialize(new Entry(hash, provider, model, design)));
    }

    internal static (string Provider, string Model, string Design)? TryLoad(string id, string hash)
    {
        var path = PathFor(id);
        if (!File.Exists(path)) return null;
        try
        {
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(path));
            return entry is not null && string.Equals(entry.Hash, hash, StringComparison.Ordinal)
                ? (entry.Provider, entry.Model, entry.Design) : null;
        }
        catch (JsonException) { return null; }
    }

    internal static void Clear(string id)
    {
        var path = PathFor(id);
        if (File.Exists(path)) File.Delete(path);
    }

    private sealed record Entry(string Hash, string Provider, string Model, string Design);
}
