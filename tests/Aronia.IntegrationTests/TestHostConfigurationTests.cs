using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.TestModel;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>How a test host treats site addresses from the appsettings files a referenced host project leaves in the test output.</summary>
public sealed class TestHostConfigurationTests
{
    [Fact]
    public async Task A_file_site_the_test_does_not_register_is_ignored()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-test-host-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "appsettings.Development.json"), """
                { "Aronia": { "Sites": { "old": { "Origin": "https://old.example.com" } } } }
                """);
            await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>(), contentRoot: folder);

            Assert.Null(host.Services.GetRequiredService<SiteOrigins>().AddressOf("old").Origin);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_site_in_the_tests_own_configuration_is_still_refused()
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() =>
            AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>(),
                configuration: new Dictionary<string, string?> { ["Aronia:Sites:old:Origin"] = "https://old.example.com" }));

        Assert.Contains("Aronia:Sites names 'old', which this host doesn't serve", refused.Message, StringComparison.Ordinal);
    }
}
