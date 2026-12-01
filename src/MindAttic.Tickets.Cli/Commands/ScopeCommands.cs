using System.ComponentModel;
using MindAttic.Tickets.Data;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets scope [&lt;AGENT&gt;] [&lt;IDS&gt;...] [--clear]</c> (M.TIX-T625): binds a set of tickets to one CLI agent,
/// so the queue and allocation (<c>ticket queue --agent</c>, <c>/allocate</c>) never hand that CLI anything outside its
/// scope, and no other CLI closes a ticket inside it. With no IDs, lists what's scoped to <c>AGENT</c> (or every scope,
/// with no agent either).
/// </summary>
public sealed class ScopeCommand : Command<ScopeCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "[AGENT]")]
        [Description("The CLI agent's own name (e.g. a coordinator's label for it). Omit it (with no IDs either) to list every scope.")]
        public string? Agent { get; init; }

        [CommandArgument(1, "[IDS]")]
        [Description("Ticket IDs to bind to AGENT (repeatable). None lists what's scoped to AGENT.")]
        public string[] Ids { get; init; } = [];

        [CommandOption("--clear")]
        [Description("Release these tickets' scope instead of binding it. With AGENT given, refused for one scoped to someone else; without it, clears regardless of who holds it.")]
        public bool Clear { get; init; }

        public override ValidationResult Validate() =>
            !Clear && Ids.Length > 0 && Agent is null ? ValidationResult.Error("give an agent to scope these tickets to")
            : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        if (settings.Ids.Length == 0)
        {
            var scopes = db.Scopes().Where(kv => settings.Agent is null || string.Equals(kv.Value, settings.Agent, StringComparison.OrdinalIgnoreCase))
                .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var (id, agent) in scopes)
                AnsiConsole.MarkupLine($"{Output.Esc(id)} → [bold]{Output.Esc(agent)}[/]");
            if (scopes.Count == 0)
                AnsiConsole.MarkupLine(settings.Agent is { } a ? $"[grey]Nothing is scoped to {Output.Esc(a)}.[/]" : "[grey]Nothing is scoped.[/]");
            return 0;
        }
        var ids = settings.Ids.Select(i => i.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Where(i => db.Ticket(i) is null).ToList() is { Count: > 0 } unknown)
            throw new KeyNotFoundException($"No ticket {string.Join(", ", unknown)}; nothing was changed.");
        foreach (var id in ids)
        {
            if (settings.Clear) db.ClearScope(id, settings.Agent);
            else db.SetScope(id, settings.Agent!);
            var ticketId = db.Ticket(id)!.Value.Ticket.Id;
            Console.WriteLine(db.Scope(id) is { } now ? $"{ticketId} scoped to {now}" : $"{ticketId} unscoped");
        }
        return 0;
    }
}
