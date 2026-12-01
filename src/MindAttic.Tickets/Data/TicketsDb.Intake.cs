using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Data;

public sealed partial class TicketsDb
{
    /// <summary>The label a repo's auto-created Intake epic and feature carry (M.TIX-T539), so <see
    /// cref="EnsureIntakeFeature"/> finds the one it already made instead of filing a second.</summary>
    public const string IntakeLabel = "intake";

    /// <summary>The label a ticket gets when filing seated it under the repo's intake feature for want of a real parent
    /// (M.TIX-T539): flagged so a human (or the next comb) moves it to where it really belongs.</summary>
    public const string NeedsParentLabel = "needs-parent";

    private const string IntakeSummary = "Where a non-epic ticket filed without a parent is seated and flagged, so none enters the plan unseated; move its children to where they really belong";

    /// <summary>
    /// The repo's intake feature (M.TIX-T539): where a non-epic ticket filed without <c>--parent</c> is seated instead of
    /// left an orphan, whether filed by hand or by automation (GitHub intake, a test runner) that can't say what real
    /// feature it belongs to. Created, with its own Intake epic, the first time the repo needs one.
    /// </summary>
    public string EnsureIntakeFeature(string repo)
    {
        var found = Tickets(repo)
            .Where(x => x.Ticket.Status == TicketRules.Open && Level(x.Ticket.Id) == LevelFeature && Labels(x.Ticket.Id).Contains(IntakeLabel, StringComparer.OrdinalIgnoreCase))
            .Select(x => x.Ticket.Id).FirstOrDefault();
        if (found is not null) return found;

        var epic = Tickets(repo)
            .Where(x => x.Ticket.Status == TicketRules.Open && Level(x.Ticket.Id) == LevelEpic && Labels(x.Ticket.Id).Contains(IntakeLabel, StringComparer.OrdinalIgnoreCase))
            .Select(x => x.Ticket.Id).FirstOrDefault();
        if (epic is null)
        {
            epic = Add(repo, "chore", TicketRules.Open, IntakeSummary, "", name: "Intake").Id;
            SetLevel(epic, LevelEpic);
            AddLabels(epic, [IntakeLabel]);
        }

        var feature = Add(repo, "chore", TicketRules.Open, IntakeSummary, "", name: "Intake").Id;
        SetLevel(feature, LevelFeature);
        AddLabels(feature, [IntakeLabel]);
        AddLink(feature, epic, PartOf);
        return feature;
    }

    /// <summary>Seats <paramref name="id"/> under <paramref name="repo"/>'s intake feature and flags it <see
    /// cref="NeedsParentLabel"/> (M.TIX-T539): filing didn't give it a real parent and it isn't an epic, so it's seated
    /// here instead of left an orphan the comb would otherwise keep finding.</summary>
    public void SeatInIntake(string repo, string id)
    {
        AddLink(id, EnsureIntakeFeature(repo), PartOf);
        AddLabels(id, [NeedsParentLabel]);
    }
}
