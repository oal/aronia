using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Aronia.Cli.IntegrationTests;

/// <summary>The AppHost seeds with <c>aronia seed --if-empty</c>, so a start leaves content that is already there alone.</summary>
public sealed class AspireSeedTests
{
    private sealed class SampleProject : IProjectMetadata
    {
        public string ProjectPath => Repo.PathOf("samples", "Example.Cms", "Example.Cms.csproj");
    }

    [Fact]
    public async Task The_AppHost_runs_the_seed_with_if_empty()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = [],
            AssemblyName = typeof(AspireSeedTests).Assembly.GetName().Name,
            DisableDashboard = true,
        });
        builder.AddAronia<SampleProject>("cms", new AroniaResourceOptions { ProjectRoot = Repo.PathOf("samples") });

        var seed = Assert.Single(builder.Resources.OfType<ExecutableResource>(), resource => resource.Name == "cms-seed");
        Assert.Equal("dotnet", seed.Command);
        var values = new List<object>();
        foreach (var annotation in seed.Annotations.OfType<CommandLineArgsCallbackAnnotation>())
        {
            await annotation.Callback(new CommandLineArgsCallbackContext(values, seed));
        }
        Assert.Equal(["aronia", "seed", "--if-empty", "--text"], values.Select(argument => argument?.ToString()));
    }
}
