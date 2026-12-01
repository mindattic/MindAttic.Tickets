using MindAttic.Tickets.Cli.Reasoning;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>A reasoning design's "### Owners" claims are checked against the owner table, not trusted blindly (M.TIX-T636/R34).</summary>
public sealed class DesignCheckTests
{
    private const string OwnerTable = """
        ### 2.1 The platform (the studio itself, built once)
        | Concern | Owner repo | Rule for everyone else |
        |---|---|---|
        | Credentials and secrets | MindAttic.Vault | Never read a raw token. |
        | LLM calls | MindAttic.Legion | Never call a provider SDK directly. |
        | Notifications | MindAttic.Psst | Texts, email and sounds to the owner. |
        """;

    [Test]
    public void An_owner_claim_matching_the_table_is_not_a_contradiction()
    {
        var design = """
            ### Parts
            - X-T1: does things

            ### Owners
            - Credentials: MindAttic.Vault
            - LLM calls: MindAttic.Legion
            """;
        Assert.That(DesignCheck.OwnerContradictions(design, OwnerTable), Is.Empty);
    }

    [Test]
    public void An_owner_claim_disagreeing_with_the_table_is_flagged()
    {
        var design = """
            ### Owners
            - Credentials: X.CustomVault
            """;
        var findings = DesignCheck.OwnerContradictions(design, OwnerTable);
        Assert.That(findings, Has.Count.EqualTo(1));
        Assert.That(findings[0], Does.Contain("Credentials").And.Contain("X.CustomVault").And.Contain("MindAttic.Vault"));
    }

    [Test]
    public void None_is_never_a_contradiction()
    {
        var design = "### Owners\n- Notifications: none\n";
        Assert.That(DesignCheck.OwnerContradictions(design, OwnerTable), Is.Empty);
    }

    [Test]
    public void A_concern_the_table_doesnt_know_is_never_flagged()
    {
        var design = "### Owners\n- Some concern nobody owns yet: X.Whatever\n";
        Assert.That(DesignCheck.OwnerContradictions(design, OwnerTable), Is.Empty);
    }

    [Test]
    public void No_owners_section_at_all_is_never_flagged()
    {
        var design = "### Parts\n- X-T1: does things\n";
        Assert.That(DesignCheck.OwnerContradictions(design, OwnerTable), Is.Empty);
    }

    [Test]
    public void No_owner_table_at_all_is_never_flagged()
    {
        var design = "### Owners\n- Credentials: X.CustomVault\n";
        Assert.That(DesignCheck.OwnerContradictions(design, null), Is.Empty);
    }

    [Test]
    public void ParseOwnerTable_skips_the_header_and_separator_rows()
    {
        var table = DesignCheck.ParseOwnerTable(OwnerTable);
        Assert.That(table.Keys, Is.EquivalentTo(new[] { "Credentials and secrets", "LLM calls", "Notifications" }));
        Assert.That(table["LLM calls"], Is.EqualTo("MindAttic.Legion"));
    }
}
