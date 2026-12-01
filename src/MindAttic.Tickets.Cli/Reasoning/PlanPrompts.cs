using System.Text;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>A system prompt and a user message for one model call.</summary>
public sealed record PlanPrompt(string System, string User);

/// <summary>
/// The prompts for <c>tickets reason</c> (M.TIX-T549) and <c>tickets gaps</c> (M.TIX-T550). Pure functions of a
/// <see cref="PlanContext"/>: no clock, no randomness, so a prompt can be reviewed and reproduced.
/// </summary>
public static class PlanPrompts
{
    internal const string Role =
        "You are the architect of a software studio's plan. The plan is a tree of tickets: epic > feature > story > task, " +
        "joined by part-of links, with requires links saying what must be built first. The studio's platform concerns each " +
        "have one owner repo (the owner table below); a product never re-implements a platform concern, it uses the owner.";

    public static PlanPrompt Reason(PlanContext c) => new(
        Role + "\n\nDesign how a container's parts fit together before any of them is built. Write GitHub markdown only, " +
        "no preamble and no top heading (the caller puts it under '## Design'). Use exactly these '###' sections, in order: " +
        "Parts (each child by ID: what it is for), Interfaces (what each part exposes to or takes from the others), " +
        "Data (what is stored or passed, and who owns it), Order (the build order by ID, and why), Risks (what could go wrong " +
        "and how to tell early), Owners (each platform concern the container touches and its owner repo from the table; " +
        "say 'none' when it touches none). Be concrete and short; cite ticket IDs; do not invent tickets. Read the existing " +
        "dependencies and the owner table below before writing Order or Owners (M.TIX-T636): never state an order that " +
        "contradicts a requires link already there (even one between tasks, not just direct children), and never name an " +
        "owner for a concern the table already assigns to someone else - if the design needs something a listed owner " +
        "doesn't yet provide, say so as a risk or a missing requires link instead of inventing a different owner.",
        Body(c, "Design this container."));

    public static PlanPrompt Gaps(PlanContext c) => new(
        Role + "\n\nFind the stories missing between the container's existing children. Look for three kinds:\n" +
        "- prerequisite: a requires link that should exist between two existing children (one needs the other's output first);\n" +
        "- membrane: the one joining story that wires the children together (state they share, events they pass, data one " +
        "hands the next, the one flow a user takes through them) and proves the container's acceptance end to end. It requires " +
        "every child. Propose it only when the container has two or more children and no child is labelled 'membrane';\n" +
        "- acceptance: a story the container's acceptance (its description and the spec) needs that no child covers.\n" +
        "Propose only what is clearly missing; an empty list is a good answer. Reply with JSON only, no prose, in this shape:\n" +
        "{\"links\":[{\"from\":\"ID\",\"requires\":\"ID\",\"reason\":\"...\"}]," +
        "\"stories\":[{\"kind\":\"membrane|acceptance\",\"name\":\"two to four words\",\"summary\":\"one line\"," +
        "\"reason\":\"why it is needed\",\"requires\":[\"ID\"]}]}\n" +
        "Use only ticket IDs shown below.",
        Body(c, "Find the missing stories."));

    private static string Body(PlanContext c, string ask)
    {
        var b = new StringBuilder();
        b.Append("Repo: ").AppendLine(c.Repo).AppendLine();
        if (c.Container is { } k)
        {
            b.AppendLine("## Container");
            Item(b, k);
        }
        else b.AppendLine("## Container").AppendLine("The whole repo: its open epics are the children; its acceptance is the spec.").AppendLine();

        b.AppendLine("## Children");
        if (c.Children.Count == 0) b.AppendLine("(none)").AppendLine();
        foreach (var child in c.Children) Item(b, child);

        b.AppendLine("## Existing dependencies (requires links already in the whole subtree, not just direct children)");
        b.AppendLine(c.SubtreeRequires.Count == 0 ? "(none recorded)" : string.Join('\n', c.SubtreeRequires)).AppendLine();
        b.AppendLine("## Spec (docs/SPEC.md)").AppendLine(c.Spec ?? "(no docs/SPEC.md)").AppendLine();
        b.AppendLine("## Interfaces and dependencies (docs/SPEC.md §6)").AppendLine(c.Interfaces ?? "(no §6 section)").AppendLine();
        b.AppendLine("## Platform owners (docs/ECOSYSTEM.md)").AppendLine(c.OwnerTable ?? "(no owner table)").AppendLine();
        return b.Append(ask).ToString();
    }

    private static void Item(StringBuilder b, PlanItem i)
    {
        b.Append("### ").Append(i.Id);
        if (!string.IsNullOrWhiteSpace(i.Name)) b.Append(" · ").Append(i.Name);
        b.AppendLine();
        b.Append("Summary: ").AppendLine(i.Summary);
        b.Append("Type: ").Append(i.Type).Append("; status: ").Append(i.Status).Append("; level: ").AppendLine(i.Level ?? "none");
        var labels = i.Labels.Where(l => !l.StartsWith("level:", StringComparison.OrdinalIgnoreCase)).ToList();
        if (labels.Count > 0) b.Append("Labels: ").AppendLine(string.Join(", ", labels));
        if (i.Requires.Count > 0) b.Append("Requires: ").AppendLine(string.Join(", ", i.Requires));
        if (!string.IsNullOrWhiteSpace(i.Description)) b.AppendLine("Description:").AppendLine(i.Description.Trim());
        b.AppendLine();
    }
}
