namespace Aronia.PropertyTests;

/// <summary>A publish's carry takes its own revision, which belongs to the shared draft, not to the published view.</summary>
public sealed class RevisionModelTests
{
    [Fact]
    public void A_worker_steps_carry_revision_is_a_shared_draft_revision()
    {
        var model = new RevisionModel();
        var changeset = Guid.NewGuid();
        const int entry = 1;
        model.Read(entry, null, 11);
        model.Read(entry, changeset, 10);

        model.Settle(new HashSet<(int, long)> { (entry, 10) }, worker: true);

        Assert.False(model.Elsewhere(entry, null, 11));
        Assert.True(model.Elsewhere(entry, changeset, 11));
        Assert.False(model.Elsewhere(entry, changeset, 10));
    }
}
