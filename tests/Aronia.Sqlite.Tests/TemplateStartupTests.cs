using Example.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Assistant;
using Aronia.Hosting;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// A test template's service collection is built with <c>AddAroniaCore</c> alone: the assistant validator it registers
/// must still resolve its view of the host settings.
/// </summary>
public sealed class TemplateStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_template_with_the_assistant_starts_without_AddAronia()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-template-").FullName;
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.Configure<AroniaHostOptions>(options => options.EnvironmentKind = EnvironmentKind.Development);
            services.AddAroniaCore(cms =>
            {
                cms.UseSqlite(Path.Combine(folder, "aronia.db"))
                    .AddContentModel<ExampleModel>()
                    .AddSite<MainSite>()
                    .AddAssistant();
            });
            await using var provider = services.BuildServiceProvider();

            var initializer = provider.GetRequiredService<AroniaInitializer>();
            await initializer.InitializeAsync(Ct);

            Assert.True(initializer.Completed);
            Assert.Equal("development", provider.GetRequiredService<IOptions<AroniaHostOptions>>().Value.EnvironmentKind.ToString().ToLowerInvariant());
            Assert.NotNull(provider.GetRequiredService<IOptions<AssistantOptions>>().Value);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
