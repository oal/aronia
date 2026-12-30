using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Aronia.Sqlite.Tests;

/// <summary>SQLite's <c>etag()</c> is the quoted, lowercase 32-character SHA-256 prefix of the document's UTF-8 bytes.</summary>
public sealed class EtagFunctionTests
{
    private static string Expected(string document) =>
        "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document)))[..32] + "\"";

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"a\":1}")]
    [InlineData("{\"title\":\"Blåbærsyltetøy\",\"emoji\":\"😀\",\"text\":\"<b>&'\\\"</b>\"}")]
    [InlineData("line\nbreak\ttab\u0001control")]
    public void Etag_is_the_sha256_prefix_of_the_utf8_bytes(string document)
    {
        SQLitePCL.Batteries_V2.Init();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        SqliteDb.Register(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT etag($1)";
        command.Parameters.AddWithValue("$1", document);
        var actual = (string)command.ExecuteScalar()!;
        Assert.Equal(Expected(document), actual);
        Assert.Equal(34, actual.Length);
        Assert.Matches("^\"[0-9a-f]{32}\"$", actual);
    }

    [Fact]
    public void Etag_of_null_is_null_and_of_a_blob_hashes_its_bytes()
    {
        SQLitePCL.Batteries_V2.Init();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        SqliteDb.Register(connection);
        using var nullCommand = connection.CreateCommand();
        nullCommand.CommandText = "SELECT etag(NULL)";
        Assert.Equal(DBNull.Value, nullCommand.ExecuteScalar());

        using var blobCommand = connection.CreateCommand();
        blobCommand.CommandText = "SELECT etag($1)";
        blobCommand.Parameters.Add(new SqliteParameter("$1", new byte[] { 0, 1, 2, 255 }));
        var actual = (string)blobCommand.ExecuteScalar()!;
        var expected = "\"" + Convert.ToHexStringLower(SHA256.HashData(new byte[] { 0, 1, 2, 255 }))[..32] + "\"";
        Assert.Equal(expected, actual);
    }
}
