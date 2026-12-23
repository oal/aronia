using System.Security.Cryptography;
using System.Text;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>The Query API's cursors (docs/spec/06-api.md): sealed, the same for the same position, and bound to their query.</summary>
public sealed class CursorTests
{
    private static readonly byte[] Key = SHA256.HashData("a key"u8);
    private static readonly byte[] Other = SHA256.HashData("another key"u8);
    private static readonly Guid Entry = Guid.CreateVersion7();
    private static readonly string Fingerprint = QueryCursor.Fingerprint("main", "en");
    private static readonly byte[] TreeFingerprint = TreeCursor.Fingerprint("main", "en", null, 3);

    private static string Listing(byte[] key) => QueryCursor.Encode(new KeysetPosition(["The last title"], Entry), Fingerprint, key);

    private static string Tree(byte[] key) => TreeCursor.Encode(new TreePosition(["sortkey"], [Entry], false, null, null), TreeFingerprint, key);

    [Fact]
    public void A_cursor_says_nothing_about_where_it_stands()
    {
        foreach (var cursor in new[] { Listing(Key), Tree(Key) })
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            var bytes = Convert.FromBase64String(padded + new string('=', (4 - (padded.Length % 4)) % 4));
            foreach (var secret in new[] { "The last title"u8.ToArray(), "sortkey"u8.ToArray(), Encoding.UTF8.GetBytes(Entry.ToString()), Entry.ToByteArray(bigEndian: true), Encoding.UTF8.GetBytes(Fingerprint), TreeFingerprint })
            {
                Assert.Equal(-1, bytes.AsSpan().IndexOf(secret));
            }
        }
    }

    [Fact]
    public void The_same_position_is_the_same_cursor_and_reads_back()
    {
        Assert.Equal(Listing(Key), Listing(Key));
        Assert.Equal(Tree(Key), Tree(Key));
        var position = QueryCursor.Decode(Listing(Key), Fingerprint, Key, 1);
        Assert.Equal((Entry, "The last title"), (position.EntryId, Assert.Single(position.Values)));
        Assert.Equal(Entry, Assert.Single(TreeCursor.Decode(Tree(Key), TreeFingerprint, Key, 3).Ids));
        Assert.True(QueryCursor.Matches(Listing(Key), Fingerprint, Key));
    }

    [Fact]
    public void Only_a_cursor_of_this_server_and_query_is_taken()
    {
        static void Refused(Action read) => Assert.Equal("badCursor", Assert.Throws<ProblemException>(read).Problem.Reason);
        var changed = Listing(Key).ToCharArray();
        changed[30] = changed[30] == 'A' ? 'B' : 'A';
        foreach (var cursor in new[] { Listing(Other), Tree(Key), new string(changed), "", "x", "a.b", "æ", new string('A', 200) })
        {
            Refused(() => QueryCursor.Decode(cursor, Fingerprint, Key, 1));
            Assert.False(QueryCursor.Matches(cursor, Fingerprint, Key));
        }
        Refused(() => QueryCursor.Decode(Listing(Key), "another query", Key, 1));
        foreach (var cursor in new[] { Tree(Other), Listing(Key), "", "x", "a.b", new string('A', 200) })
        {
            Refused(() => TreeCursor.Decode(cursor, TreeFingerprint, Key, 3));
        }
    }
}
