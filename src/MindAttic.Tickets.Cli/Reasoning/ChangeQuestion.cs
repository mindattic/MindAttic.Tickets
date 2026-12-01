using MindAttic.Tickets.Data;
using MindAttic.Tickets.Log;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// A change that contradicts the single source goes back to the Visionary as one precise question (M.TIX-T698,
/// M.TIX-T702): filed as a proposed <c>interview</c> ticket labelled <see cref="Label"/>, related to the container the
/// change touched when there is one, and nothing else. It is never seated in the work tree (no part-of, no level), so no
/// agent can claim it as work; the Visionary's answer is a new <c>tickets change</c> request.
/// </summary>
public static class ChangeQuestion
{
    public const string Type = "interview";
    public const string Label = "change-question";

    public static string Summary(ChangePlan plan) => "Visionary question: " + plan.Question;

    public static string Description(ChangePlan plan, string request) =>
        "## Request\n\n" + request + "\n\n## Why it can't be placed\n\nIt conflicts with: " + (plan.ConflictsWith is { Length: > 0 } w ? w : "(not named)") +
        "\n\n" + plan.Reason + "\n\n## The question\n\n" + plan.Question +
        "\n\nAnswer it by running `tickets change \"<the request, with your answer>\"`; close this ticket wont-do once answered. " +
        "Filed by `tickets change` (M.TIX-T695): a conflict with the vision is always a question, never work.";

    /// <summary>Files the question; returns its ID. Throws for a plan that isn't a conflict.</summary>
    public static string File(TicketsDb db, string repo, ChangePlan plan, string request)
    {
        if (!plan.IsConflict || string.IsNullOrWhiteSpace(plan.Question))
            throw new InvalidOperationException("Only a conflict is filed as a question.");
        var t = db.Add(repo, Type, TicketRules.Open, Summary(plan), "", description: Description(plan, request), name: "Visionary question");
        db.AddLabels(t.Id, [Label]);
        if (plan.Container is { } c) db.AddLink(t.Id, c, "related");
        return t.Id;
    }
}
