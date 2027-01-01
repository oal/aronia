using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Aronia.AspNetCore;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Multi-core JIT at startup (docs/spec/02-architecture.md#multi-core-jit).</summary>
public sealed class JitProfileTests
{
    private const string LocalData = "/home/site/.local/share";

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "Site";

        public string ContentRootPath { get; set; } = Path.GetTempPath();

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Configuration(string? value = null)
    {
        var values = new Dictionary<string, string?>();
        if (value is not null)
        {
            values[JitProfile.Setting] = value;
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static IHostEnvironment Environment(string name = "Production") => new FakeEnvironment(name);

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("off")]
    [InlineData(" OFF ")]
    public void Off_values_turn_the_profile_off(string value)
    {
        Assert.Null(JitProfile.Resolve(Configuration(value), Environment(), "Site", null, LocalData));
        Assert.Null(JitProfile.Resolve(Configuration(), Environment(), "Site", value, LocalData));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("on")]
    [InlineData(" ON ")]
    public void Default_values_use_the_local_application_data_folder(string? value)
    {
        Assert.Equal(Path.Combine(LocalData, "aronia", "jit"), JitProfile.Resolve(Configuration(value), Environment(), "Site", null, LocalData));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("off")]
    [InlineData("/elsewhere/jit")]
    public void An_empty_environment_variable_wins_over_configuration_and_uses_the_default(string configured)
    {
        Assert.Equal(Path.Combine(LocalData, "aronia", "jit"), JitProfile.Resolve(Configuration(configured), Environment(), "Site", "", LocalData));
    }

    [Fact]
    public void A_set_environment_variable_wins_over_configuration()
    {
        Assert.Equal("/mounted/jit", JitProfile.Resolve(Configuration("off"), Environment(), "Site", " /mounted/jit ", LocalData));
    }

    [Fact]
    public void A_named_directory_is_used()
    {
        Assert.Equal("/var/cache/aronia/jit", JitProfile.Resolve(Configuration("/var/cache/aronia/jit"), Environment(), "Site", null, LocalData));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void Without_a_local_application_data_folder_the_default_is_off(string? localData)
    {
        Assert.Null(JitProfile.Resolve(Configuration("on"), Environment(), "Site", null, localData));
    }

    [Theory]
    [InlineData("Testing", "Site")]
    [InlineData("Production", "testhost")]
    [InlineData("Development", "Aronia.IntegrationTests")]
    [InlineData("Production", "Aronia.Cli.Tests")]
    [InlineData("Development", "Example.Cms.Tests")]
    [InlineData("Production", null)]
    public void Test_processes_dont_start_the_profile(string environment, string? entry)
    {
        Assert.Null(JitProfile.Resolve(Configuration(), Environment(environment), entry, null, LocalData));
    }

    [Fact]
    public void A_schema_check_doesnt_start_the_profile()
    {
        Assert.Null(JitProfile.Resolve(Configuration(), Environment(), "Aronia.SchemaCheck.Host", null, LocalData, schemaCheck: true));
    }

    [Fact]
    public void Start_does_nothing_for_a_schema_check_or_in_testing()
    {
        Assert.False(JitProfile.Started);
        JitProfile.Start(Configuration(), Environment("Testing"));
        JitProfile.Start(Configuration(), Environment(), schemaCheck: true);
        Assert.False(JitProfile.Started);
    }

    [Fact]
    public void A_folder_that_can_be_made_is_created()
    {
        var root = Path.Combine(Path.GetTempPath(), $"aronia-jit-{Guid.NewGuid():N}");
        try
        {
            Assert.Equal(Path.GetFullPath(root), JitProfile.Prepare(root));
            Assert.True(Directory.Exists(root));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void A_folder_that_cannot_be_made_is_skipped()
    {
        var file = Path.Combine(Path.GetTempPath(), $"aronia-jit-file-{Guid.NewGuid():N}");
        File.WriteAllText(file, "not a folder");
        try
        {
            Assert.Null(JitProfile.Prepare(Path.Combine(file, "jit")));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task The_test_host_turns_the_profile_off()
    {
        await using var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms => cms.AddSite<Aronia.TestModel.MainSite>());
        Assert.Equal("off", host.Services.GetRequiredService<IConfiguration>()[JitProfile.Setting]);
        Assert.False(JitProfile.Started);
    }
}
