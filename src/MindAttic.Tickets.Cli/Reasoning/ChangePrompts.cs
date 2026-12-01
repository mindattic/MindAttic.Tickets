using System.Text;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// The prompt for <c>tickets change</c> (M.TIX-T695, M.TIX-T701): place one Visionary request against the single source
/// and decompose it. A pure function of a <see cref="ChangeContext"/>, like <see cref="PlanPrompts"/>, sharing its role.
/// </summary>
public static class ChangePrompts
{
    public static PlanPrompt Change(ChangeContext c) => new(
        PlanPrompts.Role + "\n\nThe Visionary has asked for a change while the repo is mid-build. Place it against the single " +
        "source (the vision and the repo's spec, below) and decompose it. Decide the placement first:\n" +
        "- fits: it belongs under an existing open container in the tree; name that container.\n" +
        "- conflict: it contradicts the vision, the spec (including its 'Never in the product' list) or a platform owner. " +
        "Never guess past a conflict: write ONE precise question the Visionary can answer in a sentence, and propose no pieces.\n" +
        "- new-scope: it is outside everything the spec describes but does not contradict it. Propose the spec line that adds it.\n" +
        "Then decompose (not for a conflict) into the right pieces, following the abstraction rubric: epics are outcomes, " +
        "features are capabilities, stories are behaviours, tasks are code; no level names the one below. Each piece has a " +
        "key (p1, p2, ...), a level (epic, feature, story or task), a parent (an existing ID from the tree or another piece's " +
        "key; null only for a new epic), what it requires (IDs or keys: what must be built first), and a kind: 'work', or " +
        "'gap' for a piece that answers a gap in the original logic the change exposes. Keep pieces few and concrete; a " +
        "story names its acceptance in its summary. Also propose requires links between existing tickets and new pieces " +
        "(the membrane tissue the change creates), and name any finished (closed) ticket the change invalidates, with why; " +
        "never reopen something the change does not truly undo. Finally list every platform concern from the owner table the " +
        "change would use or implement, with the repo that would own it once the change is built (an owner that differs from " +
        "the table is a conflict, so check before answering fits). Reply with JSON only, no prose, in this shape:\n" +
        "{\"placement\":\"fits|conflict|new-scope\",\"container\":\"ID or null\",\"reason\":\"why this placement\"," +
        "\"question\":\"only for conflict\",\"conflicts_with\":\"only for conflict: the vision or spec text it contradicts\"," +
        "\"spec_line\":\"only for new-scope: one line for docs/SPEC.md section 4\"," +
        "\"pieces\":[{\"key\":\"p1\",\"level\":\"story\",\"kind\":\"work|gap\",\"name\":\"two to four words\",\"summary\":\"one line\"," +
        "\"parent\":\"ID or key\",\"requires\":[\"ID or key\"],\"reason\":\"why it is needed\"}]," +
        "\"links\":[{\"from\":\"ID or key\",\"requires\":\"ID or key\",\"reason\":\"...\"}]," +
        "\"reopen\":[{\"id\":\"ID\",\"reason\":\"what the change invalidates\"}]," +
        "\"owners\":[{\"concern\":\"a concern from the owner table\",\"owner\":\"repo that owns it after the change\"}]}\n" +
        "Use only ticket IDs shown in the tree.",
        Body(c));

    private static string Body(ChangeContext c)
    {
        var b = new StringBuilder();
        b.AppendLine("## The Visionary's request").AppendLine(c.Request).AppendLine();
        b.Append("Repo: ").AppendLine(c.Repo).AppendLine();
        b.AppendLine("## Vision (docs/ECOSYSTEM.md)").AppendLine(c.Vision ?? "(no vision section)").AppendLine();
        b.AppendLine("## The repo's open tree (open tickets, and the closed children of open containers)").AppendLine(c.Outline).AppendLine();
        b.AppendLine("## Spec (docs/SPEC.md)").AppendLine(c.Spec ?? "(no docs/SPEC.md)").AppendLine();
        b.AppendLine("## Interfaces and dependencies (docs/SPEC.md §6)").AppendLine(c.Interfaces ?? "(no §6 section)").AppendLine();
        b.AppendLine("## Platform owners (docs/ECOSYSTEM.md)").AppendLine(c.OwnerTable ?? "(no owner table)").AppendLine();
        return b.Append("Place and decompose the request.").ToString();
    }
}
