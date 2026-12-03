using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

public sealed class SetupConfigTests
{
    private string file = "";

    [SetUp]
    public void SetUp() => file = Path.Combine(Path.GetTempPath(), $"setup-{Guid.NewGuid():N}.json");

    [TearDown]
    public void TearDown() => File.Delete(file);

    private static string? NoEnvironment(string _) => null;

    [Test]
    public void No_file_and_no_variables_is_todays_defaults()
    {
        var setup = SetupConfig.Load(file, NoEnvironment);

        Assert.That(setup.Workspace, Is.EqualTo(@"D:\Projects\MindAttic"));
        Assert.That(setup.TempFolder, Is.EqualTo(@"R:\"));
        Assert.That(setup.ReleaseExe("MindAttic.Browser", "MindAttic.Browser.exe"),
            Is.EqualTo(@"R:\MindAttic\Apps\MindAttic.Browser\Release\MindAttic.Browser.exe"));
    }

    [Test]
    public void The_file_beats_the_defaults_and_is_trimmed()
    {
        File.WriteAllText(file, """{ "workspace": " E:\\Work\\ ", "tempFolder": "S:\\" }""");

        var setup = SetupConfig.Load(file, NoEnvironment);

        Assert.That(setup.Workspace, Is.EqualTo(@"E:\Work"));
        Assert.That(setup.TempFolder, Is.EqualTo(@"S:\"));
    }

    [Test]
    public void Variables_beat_the_file()
    {
        File.WriteAllText(file, """{ "Workspace": "E:\\Work", "TempFolder": "S:\\" }""");
        var variables = new Dictionary<string, string?>
        {
            [SetupConfig.WorkspaceVariable] = @"F:\Repos\",
            [SetupConfig.TempVariable] = @"T:\Scratch\",
        };

        var setup = SetupConfig.Load(file, name => variables.GetValueOrDefault(name));

        Assert.That(setup.Workspace, Is.EqualTo(@"F:\Repos"));
        Assert.That(setup.TempFolder, Is.EqualTo(@"T:\Scratch"));
    }

    [Test]
    public void Release_folder_defaults_to_temp_apps()
    {
        File.WriteAllText(file, """{ "TempFolder": "S:\\" }""");

        var setup = SetupConfig.Load(file, NoEnvironment);

        Assert.That(setup.ReleaseFolder, Is.EqualTo(@"S:\Apps"));
        Assert.That(setup.ReleaseAppFolder("MindAttic.Browser"), Is.EqualTo(@"S:\Apps\MindAttic.Browser"));
        Assert.That(SetupConfig.Load(file + ".missing", NoEnvironment).ReleaseFolder, Is.EqualTo(@"R:\Apps"));
    }

    [Test]
    public void Release_folder_variable_beats_the_file_which_beats_the_default()
    {
        File.WriteAllText(file, """{ "TempFolder": "S:\\", "ReleaseFolder": " F:\\Builds\\ " }""");

        Assert.That(SetupConfig.Load(file, NoEnvironment).ReleaseFolder, Is.EqualTo(@"F:\Builds"));
        Assert.That(SetupConfig.Load(file, name => name == SetupConfig.ReleaseVariable ? @"G:" : null).ReleaseFolder,
            Is.EqualTo(@"G:\"));
    }

    [Test]
    public void ReleaseAppFolder_requires_a_repo() =>
        Assert.Throws<ArgumentException>(() => SetupConfig.Load(file, NoEnvironment).ReleaseAppFolder(" "));

    [Test]
    public void A_malformed_file_is_the_defaults()
    {
        File.WriteAllText(file, "{ not json");

        var setup = SetupConfig.Load(file, NoEnvironment);

        Assert.That(setup.Workspace, Is.EqualTo(SetupConfig.DefaultWorkspace));
        Assert.That(setup.TempFolder, Is.EqualTo(SetupConfig.DefaultTempFolder));
    }
}
