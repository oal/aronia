using Aronia;

[assembly: ContentPackage("extra")]

namespace Aronia.TestPackage.Dependent;

/// <summary>A notice a site prints beside a survey.</summary>
[Entry("extraNotice")]
public sealed record ExtraNotice : IEntry
{
    [Title]
    public required string Name { get; init; }
}
