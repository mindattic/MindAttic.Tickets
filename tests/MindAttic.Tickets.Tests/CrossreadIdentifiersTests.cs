using MindAttic.Tickets.Buildup;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>The membrane crossread's src-identifier checker (M.TIX-T669, M.TIX-T686): extracts inline code spans and
/// checks the symbol-shaped ones against real identifiers read from the repo's own src tree.</summary>
public sealed class CrossreadIdentifiersTests
{
    [Test]
    public void Spans_reads_backtick_quoted_text_per_line_but_skips_fenced_blocks()
    {
        var md = "Call `Foo.Bar()` here.\n```\n`NotAName` inside a fence\n```\nThen `Baz` after.\n";
        var spans = CrossreadIdentifiers.Spans(md);

        Assert.That(spans, Has.Count.EqualTo(2));
        Assert.That(spans[0], Is.EqualTo(new CrossreadSpan("Foo.Bar()", 1)));
        Assert.That(spans[1], Is.EqualTo(new CrossreadSpan("Baz", 5)));
    }

    [TestCase("Foo", true)]
    [TestCase("Foo.Bar", true)]
    [TestCase("Foo.Bar()", true)]
    [TestCase("List<string>", true)]
    [TestCase("--repo", false)]
    [TestCase("src/Foo.cs", false)]
    [TestCase("tickets membrane crossread <ID>", false)]
    [TestCase("T", false)]
    public void IsSymbolShaped_tells_a_single_name_from_prose_paths_and_flags(string span, bool expected) =>
        Assert.That(CrossreadIdentifiers.IsSymbolShaped(span), Is.EqualTo(expected));

    [Test]
    public void Check_passes_a_span_whose_name_is_in_src()
    {
        using var dir = new TempDir();
        dir.Write("page.md", "See `RealName` for details.\n");
        var names = new HashSet<string>(StringComparer.Ordinal) { "RealName" };

        Assert.That(CrossreadIdentifiers.Check(dir.Path, "page.md", names), Is.Empty);
    }

    [Test]
    public void Check_flags_a_span_whose_name_is_nowhere_in_src()
    {
        using var dir = new TempDir();
        dir.Write("page.md", "See `MadeUpName` for details.\n");
        var names = new HashSet<string>(StringComparer.Ordinal) { "RealName" };

        var issues = CrossreadIdentifiers.Check(dir.Path, "page.md", names);

        Assert.That(issues, Has.Count.EqualTo(1));
        Assert.That(issues[0].Text, Is.EqualTo("MadeUpName"));
    }

    [Test]
    public void Check_never_flags_a_span_that_is_not_symbol_shaped()
    {
        using var dir = new TempDir();
        dir.Write("page.md", "Run `tickets membrane crossread <ID> <page...>` to try it.\n");

        Assert.That(CrossreadIdentifiers.Check(dir.Path, "page.md", new HashSet<string>(StringComparer.Ordinal)), Is.Empty);
    }

    [Test]
    public void Check_reports_the_page_itself_missing_as_one_issue()
    {
        using var dir = new TempDir();
        var issues = CrossreadIdentifiers.Check(dir.Path, "nope.md", new HashSet<string>(StringComparer.Ordinal));

        Assert.That(issues, Has.Count.EqualTo(1));
        Assert.That(issues[0].Text, Is.EqualTo("nope.md"));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("crossread-identifiers-tests-").FullName;

        public void Write(string relPath, string text)
        {
            var full = System.IO.Path.Combine(Path, relPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
