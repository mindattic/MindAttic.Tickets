using System.ComponentModel;
using System.Text.Json;
using MindAttic.Tickets.Buildup;
using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets assemble &lt;MEMBRANE&gt;</c> (M.TIX-T626): gathers a membrane's siblings' handoffs (<see
/// cref="TicketsDb.Handoff"/>) as the assembling CLI's context - what was built, its interfaces, where it lives, and
/// what the membrane needs to know to join them - instead of it rediscovering that by reading their code cold. The
/// siblings are whatever the membrane itself <c>requires</c> (a membrane requires every part of its container).
/// </summary>
public sealed class AssembleCommand : Command<AssembleCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<MEMBRANE>")]
        [Description("A membrane ticket's ID (labelled 'membrane'), e.g. M.LNCH-T9.")]
        public string Id { get; init; } = "";

        [CommandOption("--json")]
        public bool Json { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var (_, membrane) = db.Ticket(settings.Id) ?? throw new KeyNotFoundException($"No ticket {settings.Id}.");
        if (!db.Labels(membrane.Id).Contains(Membranes.Label, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{membrane.Id} isn't labelled '{Membranes.Label}'; tickets assemble gathers a membrane's siblings' handoffs, not any ticket's.");

        var siblings = db.Requires(membrane.Id)
            .Select(id => db.Ticket(id))
            .OfType<(string Repo, Ticket Ticket)>()
            .OrderBy(x => x.Ticket.Id, StringComparer.OrdinalIgnoreCase)
            .Select(x => (x.Ticket, Name: db.Name(x.Ticket.Id), Handoff: db.Handoff(x.Ticket.Id)))
            .ToList();

        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                membrane = membrane.Id,
                siblings = siblings.Select(s => new
                {
                    id = s.Ticket.Id, name = s.Name, summary = s.Ticket.Summary, status = s.Ticket.Status, handoff = s.Handoff,
                }),
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        AnsiConsole.MarkupLine($"{Output.Heading(membrane.Id)} assembling from {siblings.Count} sibling(s) it requires:");
        if (siblings.Count == 0) AnsiConsole.MarkupLine("  [grey](none; a membrane requires every part of its container - tickets ticket link <ID> requires <ID> first)[/]");
        foreach (var s in siblings)
        {
            AnsiConsole.MarkupLine($"\n{Output.Heading(Output.Esc(s.Ticket.Id) + " · " + Output.Name(s.Name, s.Ticket.Summary) + $" ({Output.Esc(s.Ticket.Status)})")}");
            Console.WriteLine(s.Ticket.Status != TicketRules.Open
                ? s.Handoff ?? "(no handoff recorded - it closed without one; read its commits and description instead)"
                : "(still open - not finished yet)");
        }
        return 0;
    }
}
