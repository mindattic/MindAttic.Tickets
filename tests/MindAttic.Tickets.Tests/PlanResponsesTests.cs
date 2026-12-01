using MindAttic.Tickets.Cli.Reasoning;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A proposed story's name and summary are enforced (2-4 words, one line), not left to the model (M.TIX-T613).</summary>
public sealed class PlanResponsesTests
{
    private static readonly IReadOnlySet<string> NoKnownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    [Test]
    public void A_name_outside_two_to_four_words_is_replaced_by_one_derived_from_the_summary()
    {
        var reply = """
            {"stories":[{"kind":"membrane","name":"A Very Long Proposed Name That Is Too Long",
            "summary":"Widgets are exported to PDF","reason":"why","requires":[]}]}
            """;
        var result = PlanResponses.ParseGaps(reply, NoKnownIds);

        Assert.That(result.Stories, Has.Count.EqualTo(1));
        var name = result.Stories[0].Name!.Split(' ');
        Assert.That(name.Length, Is.InRange(2, 4));
    }

    [Test]
    public void A_name_already_two_to_four_words_is_kept()
    {
        var reply = """{"stories":[{"kind":"membrane","name":"Export Widgets Report","summary":"Widgets are exported to PDF","reason":"why","requires":[]}]}""";
        var result = PlanResponses.ParseGaps(reply, NoKnownIds);
        Assert.That(result.Stories[0].Name, Is.EqualTo("Export Widgets Report"));
    }

    [Test]
    public void A_multi_line_summary_is_collapsed_to_one_line()
    {
        var reply = """{"stories":[{"kind":"acceptance","name":"Export Widgets Report","summary":"Widgets are exported\nto a PDF file","reason":"why","requires":[]}]}""";
        var result = PlanResponses.ParseGaps(reply, NoKnownIds);
        Assert.That(result.Stories[0].Summary, Does.Not.Contain("\n"));
        Assert.That(result.Stories[0].Summary, Is.EqualTo("Widgets are exported to a PDF file"));
    }
}
