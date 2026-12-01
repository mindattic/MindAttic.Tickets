using MindAttic.Tickets.Buildup;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>An assigned row the ledger can't parse cleanly is warned about and kept, never silently dropped (M.TIX-T633).</summary>
public sealed class CodeLedgerTests
{
    private string path = "";

    [TearDown]
    public void TearDown()
    {
        if (path.Length > 0 && File.Exists(path)) File.Delete(path);
    }

    private string WriteLedger(string body)
    {
        path = Path.Combine(Path.GetTempPath(), "wf-ledger-" + Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(path, body);
        return path;
    }

    [Test]
    public void A_well_formed_assigned_row_is_read_with_no_warning()
    {
        var (assigned, warnings) = CodeLedger.ReadAssigned(WriteLedger("| `src/Foo.cs` | AA-T1 | assigned | note here |\n"));
        Assert.That(assigned, Is.EqualTo(new[] { new LedgerAssignment("src/Foo.cs", "AA-T1", "note here") }));
        Assert.That(warnings, Is.Empty);
    }

    [Test]
    public void A_row_whose_how_isnt_literally_assigned_is_kept_and_warned_about()
    {
        var (assigned, warnings) = CodeLedger.ReadAssigned(WriteLedger("| `src/Foo.cs` | AA-T1 | comb | leftover note |\n"));
        Assert.That(assigned, Is.EqualTo(new[] { new LedgerAssignment("src/Foo.cs", "AA-T1", "leftover note") }), "never silently dropped");
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("src/Foo.cs").And.Contain("comb"));
    }

    [Test]
    public void An_every_file_table_row_is_never_mistaken_for_an_assigned_one()
    {
        // "## Every file": | Path | Status | Ticket | From | Other tickets |  - its 2nd column is a status word, not a ticket id.
        var (assigned, warnings) = CodeLedger.ReadAssigned(WriteLedger("| `src/Foo.cs` | accounted | AA-T1 | history | |\n"));
        Assert.That(assigned, Is.Empty);
        Assert.That(warnings, Is.Empty);
    }

    [Test]
    public void No_ledger_file_means_no_assignments_and_no_warnings()
    {
        var (assigned, warnings) = CodeLedger.ReadAssigned(Path.Combine(Path.GetTempPath(), "wf-ledger-missing-" + Guid.NewGuid().ToString("N") + ".md"));
        Assert.That(assigned, Is.Empty);
        Assert.That(warnings, Is.Empty);
    }
}
