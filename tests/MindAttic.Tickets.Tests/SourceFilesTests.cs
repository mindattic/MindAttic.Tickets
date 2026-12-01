using MindAttic.Tickets.Buildup;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>What counts as source is one shared setting (M.TIX-T627: Buildup/source-patterns.json, embedded), read through
/// SourceFiles.IsSource instead of regex text duplicated across the ledger, build order and plan check.</summary>
public sealed class SourceFilesTests
{
    [TestCase("src/Foo.cs")]
    [TestCase("tools/install.ps1")]
    [TestCase("src/Shaders/Lit.shader")]
    [TestCase(".githooks/pre-commit")]
    [TestCase(".githooks/commit-msg")]
    public void Tracked_source_and_extensionless_hooks_count(string path) => Assert.That(SourceFiles.IsSource(path), Is.True);

    [TestCase("node_modules/left-pad/index.js")]
    [TestCase("ThirdParty/Foo/Foo.cs")]
    [TestCase("bin/Debug/net10.0/App.dll")]
    [TestCase("wwwroot/lib/jquery/jquery.min.js")]
    [TestCase("README.md")]
    public void Vendored_generated_and_non_source_paths_are_excluded(string path) => Assert.That(SourceFiles.IsSource(path), Is.False);

    [TestCase("bin/x64/plugins/cyber_engine_tweaks/mods/ShootDodge/init.lua")]
    [TestCase("Plugins/MindAtticShared/Source/MindAtticShared/Foo.cpp")]
    public void Product_exceptions_override_a_vendor_looking_path(string path) => Assert.That(SourceFiles.IsSource(path), Is.True);
}
