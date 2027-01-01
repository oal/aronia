namespace Aronia.PropertyTests;

/// <summary>The property model's notes on changeset publishing and updateScheduled, without a host.</summary>
public sealed class NoteModelTests
{
    /// <summary>
    /// #1158: a changeset publishes a referrer draft while setting an end time on a target with no live language. The
    /// time takes nothing down, so the referrer's required reference is what refuses it. Case 0 exercises the
    /// invariant guard branch. Case 1 covers the variant end-time path: ValidateChangeset only reaches EndSetProblem
    /// for a variant that is still published, so the variant guard branch mirrors core's direct setPublishUntil path
    /// and isn't reachable in a consistent state with a live referrer.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void An_end_time_on_an_entry_with_no_live_language_reports_the_referrers_required_reference(int part)
    {
        var model = new NoteModel(2, 1, [0, 1]);
        Assert.Null(model.UnpublishPart(1, 1));
        Assert.Null(model.UnpublishPart(0, 1));
        Assert.Null(model.Set(0, 1, 1, "heading", "Beta"));
        Assert.Null(model.SetPublishUntil(0, 0, part, 600));

        Assert.Equal("requiredRefNotLive", model.PublishChangeset(0));
    }

    /// <summary>
    /// #1158: a conflict-only part with no field differing from the current view still refuses updateScheduled when
    /// its locale is requested, for a marker in either the shared draft or the changeset draft.
    /// </summary>
    [Fact]
    public void UpdateScheduled_reports_a_conflict_only_part_with_no_differing_field()
    {
        var model = new NoteModel(1, 2, [0]);
        Assert.Null(model.Set(null, 0, 1, "heading", "A"));
        Assert.Null(model.Set(0, 0, 1, "heading", "B"));
        Assert.Null(model.MoveOut(0, 0));
        Assert.Null(model.Set(1, 0, 1, "heading", "A"));
        Assert.Null(model.PublishChangeset(1));
        Assert.Null(model.Set(0, 0, 0, "tagline", "X"));
        Assert.Null(model.Schedule(0));

        // The shared en draft has a conflict marker but heading is already published as A, so nothing differs.
        Assert.Equal("fieldConflict", model.UpdateScheduled(0, null, ["en"]).Reason);

        var changesetOnly = new NoteModel(1, 1, [0]);
        var part = changesetOnly.Entries[0].Parts[1];
        part.Shared = new NoteModel.Draft();
        part.Shared.Changed["heading"] = "Start";
        part.Changesets[0] = new NoteModel.Draft();
        part.Changesets[0].Changed["heading"] = "Start";
        part.Changesets[0].Theirs["heading"] = "Other";
        Assert.Null(changesetOnly.Set(0, 0, 0, "tagline", "X"));
        changesetOnly.Slots[0].State = NoteModel.SlotState.Scheduled;
        changesetOnly.Slots[0].DueTime = 600;

        // Only the changeset draft has the marker, and its merged heading still equals the published one.
        Assert.Equal("fieldConflict", changesetOnly.UpdateScheduled(0, null, ["en"]).Reason);
    }

    /// <summary>
    /// #1158: updateScheduled reports a requested taken-down part before conflicts collected from the entries it walks,
    /// including a taken-down shared-only note outside the model's entries.
    /// </summary>
    [Fact]
    public void UpdateScheduled_reports_a_requested_taken_down_part_before_a_collected_conflict()
    {
        var model = new NoteModel(1, 1, [0]);
        // A conflict in the shared draft plus a differing changeset draft, so the changeset still touches entry 0.
        Assert.Null(model.Set(0, 0, 1, "heading", "Mine"));
        Assert.Null(model.Set(null, 0, 1, "heading", "Ours"));
        Assert.Null(model.MoveOut(0, 0));
        Assert.Contains("heading", model.Entries[0].Parts[1].Shared!.Conflicts);
        Assert.Null(model.Set(0, 0, 1, "summary", "Mine too"));
        model.SharedOnlyDeletedIn(0, 1);
        Assert.Null(model.Schedule(0));

        // Walking every entry with en asked for hits the shared-only note's taken-down part before reporting the conflict.
        Assert.Equal("badInput", model.UpdateScheduled(0, null, ["en"]).Reason);

        // Naming the conflicting entry selects only it, so its conflict is reported.
        Assert.Equal("fieldConflict", model.UpdateScheduled(0, 0, ["en"]).Reason);
    }
}
