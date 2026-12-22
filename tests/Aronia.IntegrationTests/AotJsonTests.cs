using Aronia.Tests;

namespace Aronia.IntegrationTests;

/// <summary>
/// A headless host publishes as native AOT; what the analyzers miss about <c>JsonArray</c> in its packages is found here
/// (<see cref="JsonArrayAdds"/>). The CLI's own is in Aronia.Cli.Tests.
/// </summary>
public sealed class AotJsonTests
{
    [Fact]
    public void The_packages_never_call_the_generic_JsonArray_Add()
    {
        var assemblies = JsonArrayAdds.AotCompatibleAssemblies(ManifestTests.RepositoryRoot()).Where(a => a != "aronia").ToList();
        Assert.Contains("Aronia.Core", assemblies);
        JsonArrayAdds.AssertNone(assemblies);
    }
}
