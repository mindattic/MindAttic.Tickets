namespace MindAttic.Tickets.Data;

/// <summary>Something open that waits on the owner (M.TIX-T726): its <see cref="Id"/> (a ticket or milestone), its repo
/// (null for a milestone), why it waits (<see cref="Reason"/>: approval, owner-step or sign-off) and a short caption.</summary>
public sealed record OwnerBlockedItem(string Id, string? Repo, string Reason, string Caption);

public sealed partial class TicketsDb
{
    /// <summary>The labels that mark an open ticket as an owner step (M.TIX-T726): only the owner's hands or word moves it.</summary>
    public static readonly IReadOnlyList<string> OwnerStepLabels = [OwnerDecisionLabel, "owner-only", "waiting-on-owner", "needs-human-input"];

    public const string OwnerBlockedApproval = "approval";
    public const string OwnerBlockedStep = "owner-step";
    public const string OwnerBlockedSignoff = "sign-off";

    /// <summary>
    /// Everything open that waits on the owner (M.TIX-T726), optionally one repo's: proposed tickets (not fixes, which need no
    /// approval), open tickets carrying an <see cref="OwnerStepLabels"/> marker, and open milestones with an owner sign-off
    /// check not yet passed or an addition waiting for the owner's approval. What the CLI and Psst's weekly digest both read.
    /// </summary>
    public IReadOnlyList<OwnerBlockedItem> OwnerBlocked(string? repo = null)
    {
        var labels = AllLabels();
        var items = new List<OwnerBlockedItem>();
        foreach (var q in Queue(repo))
        {
            if (q.Approval == Proposed && q.Ticket.Type != "fix")
                items.Add(new(q.Ticket.Id, q.Repo, OwnerBlockedApproval, q.Caption));
            else if (labels.GetValueOrDefault(q.Ticket.Id) is { } l && l.Any(OwnerStepLabels.Contains))
                items.Add(new(q.Ticket.Id, q.Repo, OwnerBlockedStep, q.Caption));
        }
        foreach (var m in Milestones().Where(m => m.IsOpen && (repo is null || m.Repos.Contains(repo, StringComparer.OrdinalIgnoreCase))))
        {
            if (MilestoneChecks(m.Id).Any(c => c.Kind == MilestoneCheckKinds.Signoff && !c.Passed))
                items.Add(new(m.Id, null, OwnerBlockedSignoff, m.Caption));
            foreach (var p in MilestonePending(m.Id))
                items.Add(new(p.Item, null, OwnerBlockedApproval, $"{p.Item} waits to join {m.Caption}"));
        }
        return items;
    }
}
