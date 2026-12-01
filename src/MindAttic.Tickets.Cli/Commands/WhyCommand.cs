using System.ComponentModel;
using MindAttic.Tickets.Buildup;
using Spectre.Console;
using Spectre.Console.Cli;

namespace MindAttic.Tickets.Cli.Commands;

/// <summary>
/// <c>tickets ticket why &lt;ID&gt; "..."</c> (M.TIX-T548): sets or replaces the "## Why" section of a ticket's description,
/// the reason the story exists (who needs it and what it unlocks); <c>ticket show</c> prints it as a Why: line and
/// <c>tickets plan check</c> reports stories without one. With no text it prints the current why.
/// </summary>
public sealed class TicketWhyCommand : Command<TicketWhyCommand.Settings>
{
    public sealed class Settings : WorkspaceSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("Ticket ID, e.g. M.TIX-T548.")]
        public string Id { get; init; } = "";

        [CommandArgument(1, "[WHY]")]
        [Description("Why the ticket exists, in markdown. Omit it to print the current why.")]
        public string? Why { get; init; }

        public override ValidationResult Validate() =>
            Why is not null && string.IsNullOrWhiteSpace(Why) ? ValidationResult.Error("The why is blank.") : ValidationResult.Success();
    }

    public override int Execute(CommandContext context, Settings settings)
    {
        using var db = Db.Open(settings);
        var id = (db.Ticket(settings.Id) ?? throw new InvalidOperationException($"No ticket {settings.Id}.")).Ticket.Id;
        var description = db.Description(id);
        if (settings.Why is null)
        {
            Console.WriteLine(DescriptionSections.Read(description, DescriptionSections.WhyHeading) ?? $"{id} has no why.");
            return 0;
        }
        var changed = db.SetDescription(id, DescriptionSections.Merge(description, DescriptionSections.WhySection(settings.Why)));
        Console.WriteLine(changed ? $"{id} why set" : $"{id} why unchanged");
        return 0;
    }
}
