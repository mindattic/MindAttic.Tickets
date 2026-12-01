using MindAttic.Tickets.Buildup;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>The membrane crossread's link follower (M.TIX-T669, M.TIX-T685): parses markdown links, resolves their
/// targets and checks the linked heading exists there, by an explicit <c>{#id}</c> or a GitHub-style auto slug.</summary>
public sealed class CrossreadLinksTests
{
    [Test]
    public void Links_reads_text_target_and_line_but_skips_images()
    {
        var md = "See [A](a.md#one) and ![pic](img.png) here.\nAnother [B](#two) link.";
        var links = CrossreadLinks.Links(md);

        Assert.That(links, Has.Count.EqualTo(2));
        Assert.That(links[0], Is.EqualTo(new CrossreadLink("A", "a.md#one", 1)));
        Assert.That(links[1], Is.EqualTo(new CrossreadLink("B", "#two", 2)));
    }

    [Test]
    public void HeadingSlugs_prefers_an_explicit_id_over_the_auto_slug()
    {
        var md = "## HOUSE-LAW-6 — One engine, many front doors {#HOUSE-LAW-6}\n## Plain Heading\n";
        Assert.That(CrossreadLinks.HeadingSlugs(md), Is.EqualTo(new[] { "HOUSE-LAW-6", "plain-heading" }));
    }

    [Test]
    public void HeadingSlugs_disambiguates_repeats_the_way_github_does()
    {
        var md = "## Notes\n## Notes\n## Notes\n";
        Assert.That(CrossreadLinks.HeadingSlugs(md), Is.EqualTo(new[] { "notes", "notes-1", "notes-2" }));
    }

    [Test]
    public void Slugify_strips_punctuation_and_turns_spaces_into_hyphens()
    {
        Assert.That(CrossreadLinks.Slugify("4. Requirements & Scope!"), Is.EqualTo("4-requirements-scope"));
    }

    [Test]
    public void Check_passes_a_same_page_anchor_that_resolves()
    {
        using var dir = new TempDir();
        dir.Write("page.md", "## One\n\nSee [back](#one).\n");

        Assert.That(CrossreadLinks.Check(dir.Path, "page.md"), Is.Empty);
    }

    [Test]
    public void Check_flags_a_same_page_anchor_that_does_not_resolve()
    {
        using var dir = new TempDir();
        dir.Write("page.md", "## One\n\nSee [missing](#two).\n");

        var issues = CrossreadLinks.Check(dir.Path, "page.md");

        Assert.That(issues, Has.Count.EqualTo(1));
        Assert.That(issues[0].Target, Is.EqualTo("#two"));
    }

    [Test]
    public void Check_follows_a_link_into_a_sibling_file_relative_to_the_page()
    {
        using var dir = new TempDir();
        dir.Write("docs/a.md", "See [B](b.md#target).\n");
        dir.Write("docs/b.md", "## Target\n");

        Assert.That(CrossreadLinks.Check(dir.Path, "docs/a.md"), Is.Empty);
    }

    [Test]
    public void Check_flags_a_link_to_a_file_that_does_not_exist()
    {
        using var dir = new TempDir();
        dir.Write("docs/a.md", "See [B](missing.md).\n");

        var issues = CrossreadLinks.Check(dir.Path, "docs/a.md");

        Assert.That(issues, Has.Count.EqualTo(1));
        Assert.That(issues[0].Detail, Does.Contain("doesn't exist"));
    }

    [Test]
    public void Check_never_follows_an_external_link()
    {
        using var dir = new TempDir();
        dir.Write("page.md", "See [site](https://example.com/x#y) and [mail](mailto:a@b.com).\n");

        Assert.That(CrossreadLinks.Check(dir.Path, "page.md"), Is.Empty);
    }

    [Test]
    public void Check_reports_the_page_itself_missing_as_one_issue()
    {
        using var dir = new TempDir();
        var issues = CrossreadLinks.Check(dir.Path, "nope.md");

        Assert.That(issues, Has.Count.EqualTo(1));
        Assert.That(issues[0].Target, Is.EqualTo("nope.md"));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("crossread-links-tests-").FullName;

        public void Write(string relPath, string text)
        {
            var full = System.IO.Path.Combine(Path, relPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
