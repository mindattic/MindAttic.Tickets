namespace MindAttic.Tickets.Data;

public sealed partial class TicketsDb
{
    /// <summary>
    /// The Roadmap's whole-branch assign (M.TIX-T614, from the Orchestrator's M.ORCH-T2395/T2397): <paramref name="node"/> and
    /// every open ticket under it (<see cref="RoadmapNode.OpenBranch"/>) assigned to <paramref name="email"/>, or unassigned
    /// when it's null. Assigned to someone, each is also approved (the owner's yes, so the branch is work) and a container is
    /// labelled <see cref="GateTestsLabel"/>, so its tasks start on that login and its suite runs once they're all done. One that
    /// fails doesn't stop the rest; returns the ids that failed, with why.
    /// </summary>
    public IReadOnlyList<(string Id, string Error)> AssignBranch(RoadmapNode node, string? email)
    {
        var failed = new List<(string Id, string Error)>();
        void Try(string id, Action work)
        {
            try { work(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException or System.Data.Common.DbException)
            {
                failed.Add((id, ex.Message));
            }
        }
        var ids = node.OpenBranch();
        foreach (var id in ids) Try(id, () => _ = email is null ? Unassign(id) : Assign(id, email));
        if (email is null || ids.Count == 0) return failed;
        foreach (var id in ids) Try(id, () => Approve(id));
        if (node.Children.Count > 0 || node.Level.ToLowerInvariant() is "epic" or "feature" or "story")
            Try(node.Id, () => AddLabels(node.Id, [GateTestsLabel]));
        return failed;
    }
}
