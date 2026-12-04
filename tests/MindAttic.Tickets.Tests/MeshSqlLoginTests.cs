using System.Text.Json;
using Microsoft.Data.SqlClient;
using MindAttic.Tickets.Data;
using NUnit.Framework;

namespace MindAttic.Tickets.Tests;

/// <summary>M.TIX-T805: a connection without its password takes the mesh login's sealed one; one with its password keeps it.</summary>
public sealed class MeshSqlLoginTests
{
    private const string Bare = "Data Source=tcp:db-host,1433;Initial Catalog=MindAttic.Tickets;User ID=mesh_test;Encrypt=True";

    /// <summary>A stand-in for DPAPI's unseal: XOR behind a marker byte, refusing anything else.</summary>
    private static byte[]? FakeUnprotect(byte[] d) => d.Length > 0 && d[0] == 0x5A ? d.Skip(1).Select(x => (byte)(x ^ 0x33)).ToArray() : null;

    private static string FakeSeal(string password) =>
        Convert.ToHexString([0x5A, .. System.Text.Encoding.UTF8.GetBytes(password).Select(x => (byte)(x ^ 0x33))]).ToLowerInvariant();

    private string root = null!;
    private string LoginFile => Path.Combine(root, "sql-login.json");

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("tickets-sql-login-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private void Seal(string login, string password) =>
        File.WriteAllText(LoginFile, JsonSerializer.Serialize(new { Login = login, Protected = FakeSeal(password) }));

    [Test]
    public void Fill_AddsTheSealedPassword_ForTheSameLogin_AnyCase()
    {
        Seal("MESH_TEST", "s3cret");
        Assert.That(new SqlConnectionStringBuilder(MeshSqlLogin.Fill(Bare, LoginFile, FakeUnprotect)).Password, Is.EqualTo("s3cret"));
    }

    [Test]
    public void Fill_LeavesTheConnection_ForAnotherLogin_AnInlinePassword_OrNoUser()
    {
        Seal("mesh_test", "s3cret");
        var other = Bare.Replace("mesh_test", "mesh_other");
        Assert.That(MeshSqlLogin.Fill(other, LoginFile, FakeUnprotect), Is.EqualTo(other));
        var inline = Bare + ";Password=inline";
        Assert.That(MeshSqlLogin.Fill(inline, LoginFile, FakeUnprotect), Is.EqualTo(inline));
        var integrated = "Data Source=localhost;Integrated Security=True";
        Assert.That(MeshSqlLogin.Fill(integrated, LoginFile, FakeUnprotect), Is.EqualTo(integrated));
    }

    [Test]
    public void Fill_LeavesTheConnection_WhenNothingUnseals()
    {
        Assert.That(MeshSqlLogin.Fill(Bare, LoginFile, FakeUnprotect), Is.EqualTo(Bare));
        File.WriteAllText(LoginFile, """{"Login":"mesh_test","Protected":"00ff"}""");
        Assert.That(MeshSqlLogin.Fill(Bare, LoginFile, FakeUnprotect), Is.EqualTo(Bare));
        File.WriteAllText(LoginFile, """{"Login":"mesh_test","Protected":"not hex"}""");
        Assert.That(MeshSqlLogin.Fill(Bare, LoginFile, FakeUnprotect), Is.EqualTo(Bare));
        File.WriteAllText(LoginFile, "not json");
        Assert.That(MeshSqlLogin.Fill(Bare, LoginFile, FakeUnprotect), Is.EqualTo(Bare));
    }

    [Test]
    public void MeshFence_ConnectionString_KeepsAnInlinePassword()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(MeshFence.EnvVar))) Assert.Ignore("The mesh connection is overridden here.");
        var file = Path.Combine(root, "database.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { SqlServer = Bare + ";Password=inline", Machine = "box1" }));
        var fence = MeshFence.Load(file)!;
        Assert.That(new SqlConnectionStringBuilder(fence.ConnectionString(file)).Password, Is.EqualTo("inline"));
    }
}
