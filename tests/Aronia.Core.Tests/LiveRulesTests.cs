using Aronia.Events;
using Aronia.Live;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>Field claim rules, live stream cursor and who may hear which hint (docs/spec/13-admin.md#working-together).</summary>
public sealed class LiveRulesTests
{
    private static LeaseRow Lease(string locale, string field, string user = "u1", bool agent = false, Guid? changeset = null) =>
        new(Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"), locale, changeset, field, new ActorRef(ActorKind.User, user, agent ? "Claude" : null), agent, null, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(2));

    [Fact]
    public void Claims_conflict_only_on_the_same_field_and_locale_while_a_whole_part_covers_its_locale_and_the_invariant_part()
    {
        Assert.True(EditLeases.Conflicts(Lease("en", "heading"), Lease("en", "heading", "u2")));
        Assert.False(EditLeases.Conflicts(Lease("en", "heading"), Lease("en", "summary", "u2")));
        Assert.False(EditLeases.Conflicts(Lease("en", "heading"), Lease("nb", "heading", "u2")));
        Assert.False(EditLeases.Conflicts(Lease("en", "heading"), Lease("en", "heading")));

        // A whole-part lease covers its own variant and the invariant part, not another variant.
        Assert.True(EditLeases.Conflicts(Lease("en", ""), Lease("en", "heading", "u2")));
        Assert.True(EditLeases.Conflicts(Lease("en", ""), Lease("", "publishedOn", "u2")));
        Assert.False(EditLeases.Conflicts(Lease("en", ""), Lease("nb", "heading", "u2")));
        Assert.True(EditLeases.Conflicts(Lease("en", ""), Lease("en", "", "u2")));
    }

    [Fact]
    public void A_claim_meets_a_write_only_when_the_write_changes_its_field()
    {
        var claim = Lease("en", "heading", "u1");
        Assert.False(EditLeases.ConflictsWithWrite(claim, "en", ["summary"]));
        Assert.True(EditLeases.ConflictsWithWrite(claim, "en", ["summary", "heading"]));
        // No field list means the whole part is written: a full replacement and a list move meet every claim.
        Assert.True(EditLeases.ConflictsWithWrite(claim, "en", null));
        Assert.False(EditLeases.ConflictsWithWrite(claim, "nb", ["heading"]));

        // An invariant claim (stored on the invariant part) meets a write of its field in any part, and not another part's.
        var invariant = Lease("", "publishedOn", "u1");
        Assert.True(EditLeases.ConflictsWithWrite(invariant, "", ["publishedOn"]));
        Assert.False(EditLeases.ConflictsWithWrite(invariant, "en", ["heading"]));

        // A whole-part lease keeps its old rule: it meets its locale and every write of the invariant part.
        var whole = Lease("en", "", "u1");
        Assert.True(EditLeases.ConflictsWithWrite(whole, "en", ["summary"]));
        Assert.False(EditLeases.ConflictsWithWrite(whole, "nb", ["summary"]));
        Assert.True(EditLeases.ConflictsWithWrite(whole, "", ["publishedOn"]));
    }

    [Fact]
    public void Hints_of_content_need_content_read_and_others_need_the_admin_scope_and_audit_read()
    {
        var reader = new Actor(ActorKind.User, "u1", "Um", "aronia-admin", [Scopes.ContentRead]) { Permissions = [Permissions.ContentRead] };
        var auditor = new Actor(ActorKind.User, "u2", "Aud", "aronia-admin", [Scopes.Admin]) { Permissions = [Permissions.ContentRead, Permissions.AuditRead] };
        Assert.True(LiveRules.MayAsk(reader, "entry.draftSaved"));
        Assert.True(LiveRules.MayAsk(reader, "changeset.published"));
        Assert.True(LiveRules.MayAsk(reader, "draft.leaseTakenOver"));
        Assert.True(LiveRules.MayAsk(reader, "comment.created"));
        Assert.True(LiveRules.MayAsk(reader, LiveEvents.Presence));
        Assert.True(LiveRules.MayAsk(reader, LiveEvents.Claim));
        Assert.False(LiveRules.MayAsk(reader, "users.created"));
        Assert.True(LiveRules.MayAsk(auditor, "users.created"));
    }

    [Fact]
    public void A_cursor_round_trips_and_rejects_what_it_did_not_write()
    {
        var cursor = new EventCursor(42, 7);
        Assert.Equal("42.7", LiveCursor.Format(cursor));
        Assert.True(LiveCursor.TryParse("42.7", out var parsed));
        Assert.Equal(cursor, parsed);
        Assert.False(LiveCursor.TryParse(null, out _));
        Assert.False(LiveCursor.TryParse("", out _));
        Assert.False(LiveCursor.TryParse("42", out _));
        Assert.False(LiveCursor.TryParse("4x.7", out _));
        Assert.False(LiveCursor.TryParse("-1.7", out _));
        Assert.False(LiveCursor.TryParse(new string('1', LiveCursor.MaxLength + 1), out _));
    }

    [Fact]
    public void Presence_holders_keep_a_person_per_session_and_an_agent_per_client()
    {
        var one = new Actor(ActorKind.User, "u1", "Um", "aronia-admin", [Scopes.ContentRead]) { TokenId = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90") };
        var two = one with { TokenId = Guid.Parse("0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01") };
        var agentA = one with { Agent = true, Client = "Claude" };
        var agentB = one with { Agent = true, Client = "other" };
        Assert.NotEqual(Presence.HolderOf(one), Presence.HolderOf(two));
        Assert.NotEqual(Presence.HolderOf(agentA), Presence.HolderOf(agentB));
        Assert.NotEqual(Presence.HolderOf(one), Presence.HolderOf(agentA));
        Assert.Equal(Presence.HolderOf(one), Presence.HolderOf(one with { Name = "Renamed" }));
        // The same person's two tabs of one session share a holder.
        var sameSession = one with { };
        Assert.Equal(Presence.HolderOf(one), Presence.HolderOf(sameSession));
    }

    [Fact]
    public void Payload_fields_are_capped_and_only_strings_are_read()
    {
        Assert.Equal(["title", "summary"], EventHint.FieldsOf("""["title","summary"]"""));
        Assert.Equal(["ok"], EventHint.FieldsOf("""[1, null, "ok"]"""));
        Assert.Empty(EventHint.FieldsOf(null));
        Assert.Empty(EventHint.FieldsOf("""{"not":"an array"}"""));
        var many = "[" + string.Join(",", Enumerable.Range(0, 150).Select(i => $"\"f{i}\"")) + "]";
        Assert.Equal(EventHint.MaxFields, EventHint.FieldsOf(many).Count);
    }
}
