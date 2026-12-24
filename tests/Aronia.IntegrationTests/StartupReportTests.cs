using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Assistant;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Mcp;
using Aronia.Postgres;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Startup configuration validation (docs/spec/02-architecture.md): every registered options validator runs before
/// endpoints are mapped, the failures are reported together in one <see cref="AroniaStartupException"/>, logged once as
/// one critical message, and invalid settings stop the host.
/// </summary>
public sealed class StartupReportTests
{
    [Fact]
    public async Task A_production_host_with_several_mistakes_reports_all_of_them_once_and_together()
    {
        var logs = new CapturingLoggerProvider();
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddMcp();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "production",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Roles"] = "web,console",
            ["Aronia:ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/33",
        }));
        var lines = refused.Message.Split('\n');
        Assert.StartsWith("Aronia can't start:", lines[0], StringComparison.Ordinal);
        Assert.Equal(3, lines.Length - 1);
        Assert.Contains(lines, line => line.Contains("Aronia:Identity:Issuer isn't set, and the environment isn't development", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Aronia:Roles has 'console'", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Aronia:ForwardedHeaders:KnownNetworks has '10.0.0.0/33'", StringComparison.Ordinal));
        Assert.Null(refused.InnerException);
        // One critical message, the same list: not one log per mistake, and no separate stack-trace crash.
        var critical = Assert.Single(logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Equal(refused.Message, critical.Message);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData("Aronia:RateLimits:Window", "not-a-timespan")]
    [InlineData("Aronia:RateLimits:MaxKeys", "many")]
    [InlineData("Aronia:Worker:RunInterval", "not-a-duration")]
    public async Task An_unparsable_value_is_reported_with_the_other_mistakes(string key, string value)
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddMcp(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "production",
                ["Aronia:Authoring:DevelopmentToken"] = null,
                ["Aronia:Roles"] = "web,console",
                [key] = value,
            }));
        Assert.Contains(key, refused.Message, StringComparison.Ordinal);
        Assert.Contains("Failed to convert configuration value", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Identity:Issuer isn't set, and the environment isn't development", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Roles has 'console'", refused.Message, StringComparison.Ordinal);
        Assert.Null(refused.InnerException);
    }

    [Fact]
    public async Task A_same_type_mistake_after_an_unparsable_rate_limit_key_is_reported_too()
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddMcp(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "production",
                ["Aronia:Authoring:DevelopmentToken"] = null,
                ["Aronia:Identity:Issuer"] = "https://cms.example.com",
                ["Aronia:RateLimits:Window"] = "abc",
                ["Aronia:RateLimits:ExemptNetworks:0"] = "10.0.0.0/33",
                ["Aronia:Media:SigningKey"] = "c2hvcnQ=",
            }));
        Assert.Contains("Aronia:Media:SigningKey is 5 bytes; it must be at least 32", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Failed to convert configuration value 'abc' at 'Aronia:RateLimits:Window'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:RateLimits:ExemptNetworks has '10.0.0.0/33'", refused.Message, StringComparison.Ordinal);
        Assert.Null(refused.InnerException);
    }

    [Fact]
    public async Task A_same_type_mistake_after_an_unparsable_nested_key_is_reported_too()
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddMcp(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "production",
                ["Aronia:Authoring:DevelopmentToken"] = null,
                ["Aronia:Identity:Issuer"] = "https://cms.example.com",
                ["Aronia:Worker:RunInterval"] = "bad",
                ["Aronia:Plans:ChunkSize"] = "0",
            }));
        Assert.Contains("Failed to convert configuration value 'bad' at 'Aronia:Worker:RunInterval'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Plans:DryRunStepLimit, Aronia:Plans:ChunkSize and Aronia:Plans:MaxUnfinishedRuns must be at least 1.", refused.Message, StringComparison.Ordinal);
        Assert.Null(refused.InnerException);
    }

    [Fact]
    public void Configuration_added_after_AddAronia_is_seen_by_the_identity_check()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
        });
        builder.AddAronia(cms => cms
            .UsePostgres("Host=localhost;Database=unused;Username=unused;Password=unused")
            .AddContentModel<Aronia.TestModel.TestModel>()
            .AddSite<MainSite>()
            .AddMcp());
        // Configuration added after AddAronia switches the host to production.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "production",
            ["Aronia:Authoring:DevelopmentToken"] = null,
        });
        using var app = builder.Build();

        var refused = Assert.Throws<AroniaStartupException>(() => app.MapAroniaHealth());
        Assert.Contains("Aronia:Identity:Issuer isn't set, and the environment isn't development", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Code_changes_after_AddAronia_are_seen_by_the_identity_and_assistant_checks()
    {
        static WebApplication Build(Action<AroniaHostOptions> configure, bool invalidAssistant = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            var configuration = new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "production",
                ["Aronia:Authoring:DevelopmentToken"] = null,
            };
            if (invalidAssistant)
            {
                // The CMS host's assistant is misconfigured, but a site-only host doesn't run it.
                configuration["Aronia:Assistant:MaxStepsPerTurn"] = "0";
                configuration["Aronia:Assistant:Models:default:Protocol"] = "anthropic";
            }
            builder.Configuration.AddInMemoryCollection(configuration);
            builder.AddAronia(cms => cms
                .UsePostgres("Host=localhost;Database=unused;Username=unused;Password=unused")
                .AddContentModel<Aronia.TestModel.TestModel>()
                .AddSite<MainSite>()
                .AddMcp()
                .AddAssistant());
            builder.Services.Configure<AroniaHostOptions>(configure);
            return builder.Build();
        }

        // Setting development in code avoids the production issuer requirement.
        using (var development = Build(o => o.Environment = "development"))
        {
            development.MapAroniaHealth();
        }
        // A site-only host set in code skips the issuer and assistant checks (the CMS host's settings aren't for it).
        using (var siteOnly = Build(o => o.Roles = "site", invalidAssistant: true))
        {
            siteOnly.MapAroniaHealth();
        }
    }

    [Fact]
    public async Task Assistant_and_admin_settings_are_checked_in_the_same_report()
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
            cms.AddSite<MainSite>().AddMcp().AddAdmin().AddAssistant(), configuration: new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "production",
                ["Aronia:Authoring:DevelopmentToken"] = null,
                ["Aronia:Identity:Issuer"] = "https://cms.example.com",
                ["Aronia:Admin:Origin"] = "not-a-url",
                ["Aronia:Assistant:MaxStepsPerTurn"] = "0",
                ["Aronia:Assistant:Models:default:Protocol"] = "anthropic",
            }));
        Assert.Contains("Aronia:Admin:Origin is 'not-a-url'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Assistant has an invalid MaxStepsPerTurn", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Assistant:Models:default:Model is required", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia:Assistant:Models:default:ApiKey is required", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_modules_options_validator_takes_part_in_the_same_report()
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddMcp();
            cms.Services.AddOptions<ModuleSettings>().Configure(options => options.Max = 0).ValidateOnStart();
            cms.Services.AddSingleton<IValidateOptions<ModuleSettings>, ModuleSettingsValidator>();
        }, configuration: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "production",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:Issuer"] = "https://cms.example.com",
        }));
        Assert.Contains("Aronia:Module:Max is 0; use at least 1.", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mcp")]
    [InlineData("health")]
    public void Standalone_mapping_entry_points_validate_first_and_log_once(string surface)
    {
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(logs);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "production",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Roles"] = "web,console",
        });
        builder.AddAronia(cms => cms
            .UsePostgres("Host=localhost;Database=unused;Username=unused;Password=unused")
            .AddContentModel<Aronia.TestModel.TestModel>()
            .AddSite<MainSite>()
            .AddMcp());
        using var app = builder.Build();

        AroniaStartupException Map(string which)
        {
            return Assert.Throws<AroniaStartupException>(() =>
            {
                if (which == "mcp")
                {
                    app.MapAroniaMcp();
                }
                else
                {
                    app.MapAroniaHealth();
                }
            });
        }

        var refused = Map(surface);
        var lines = refused.Message.Split('\n');
        Assert.StartsWith("Aronia can't start:", lines[0], StringComparison.Ordinal);
        Assert.Equal(2, lines.Length - 1);
        Assert.Contains(lines, line => line.Contains("Aronia:Identity:Issuer isn't set, and the environment isn't development", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("Aronia:Roles has 'console'", StringComparison.Ordinal));
        Assert.Null(refused.InnerException);
        var critical = Assert.Single(logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Equal(refused.Message, critical.Message);
        Assert.DoesNotContain(logs.Entries, e => e.Level == LogLevel.Error);

        // A second map entry point on the same app sees the same failure, without logging it again.
        var again = Map(surface == "mcp" ? "health" : "mcp");
        Assert.Equal(refused.Message, again.Message);
        Assert.Single(logs.Entries, e => e.Level == LogLevel.Critical);
    }

    [Fact]
    public void Template_services_with_identity_and_the_assistant_resolve_both_validators_without_AddAronia()
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<AroniaHostOptions>(options => options.EnvironmentKind = EnvironmentKind.Development);
        services.AddAroniaCore(cms => cms
            .UsePostgres("Host=localhost;Database=unused;Username=unused;Password=unused")
            .AddContentModel<Aronia.TestModel.TestModel>()
            .AddSite<MainSite>()
            .AddIdentity()
            .AddAssistant());
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IOptions<AroniaIdentityOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<AssistantOptions>>().Value);
    }

    [Fact]
    public void A_custom_options_setup_failure_is_not_reported_as_a_configuration_binding_failure()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.AddAronia(cms => cms
            .UsePostgres("Host=localhost;Database=unused;Username=unused;Password=unused")
            .AddContentModel<Aronia.TestModel.TestModel>()
            .AddSite<MainSite>());
        builder.Services.AddOptions<CustomSettings>()
            .Configure(_ => throw new InvalidOperationException("custom setup failed", new ArgumentException("bad")))
            .ValidateOnStart();
        using var app = builder.Build();

        var thrown = Assert.Throws<InvalidOperationException>(() => app.MapAroniaHealth());
        Assert.Equal("custom setup failed", thrown.Message);
        Assert.IsType<ArgumentException>(thrown.InnerException);
    }

    [Fact]
    public void A_binding_failure_fallback_keeps_code_set_environment_and_roles()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "production",
            ["Aronia:Roles"] = "web",
            ["Aronia:Worker:RunInterval"] = "bad",
        });
        builder.AddAronia(cms => cms
            .UsePostgres("Host=localhost;Database=unused;Username=unused;Password=unused")
            .AddContentModel<Aronia.TestModel.TestModel>()
            .AddSite<MainSite>()
            .AddIdentity());
        builder.Services.Configure<AroniaHostOptions>(options =>
        {
            options.Environment = "development";
            options.Roles = "web";
        });
        builder.Services.AddSingleton<IConfigureOptions<AroniaHostOptions>>(
            new NonResumableBinding(builder.Configuration.GetSection(AroniaHostOptions.Section)));
        using var app = builder.Build();

        var refused = Assert.Throws<AroniaStartupException>(() => app.MapAroniaHealth());
        Assert.Contains("Failed to convert configuration value 'bad'", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Aronia:Identity:Issuer", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_binding_failure_fallback_keeps_code_set_site_only_roles()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "staging",
            ["Aronia:Roles"] = "web",
            ["Aronia:Worker:RunInterval"] = "bad",
        });
        builder.AddAronia(cms => cms
            .UsePostgres("Host=localhost;Database=unused;Username=unused;Password=unused")
            .AddContentModel<Aronia.TestModel.TestModel>()
            .AddSite<MainSite>()
            .AddIdentity());
        builder.Services.Configure<AroniaHostOptions>(options =>
        {
            options.Environment = "staging";
            options.Roles = "site";
        });
        builder.Services.AddSingleton<IConfigureOptions<AroniaHostOptions>>(
            new NonResumableBinding(builder.Configuration.GetSection(AroniaHostOptions.Section)));
        using var app = builder.Build();

        var refused = Assert.Throws<AroniaStartupException>(() => app.MapAroniaHealth());
        Assert.Contains("Failed to convert configuration value 'bad'", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Aronia:Identity:Issuer", refused.Message, StringComparison.Ordinal);
    }

    private sealed class CustomSettings
    {
        public int Value { get; set; }
    }

    private sealed class NonResumableBinding(IConfigurationSection section) : IConfigureOptions<AroniaHostOptions>
    {
        public void Configure(AroniaHostOptions options) => section.Bind(options);
    }

    private sealed class ModuleSettings
    {
        public int Max { get; set; } = 1;
    }

    private sealed class ModuleSettingsValidator : IValidateOptions<ModuleSettings>
    {
        public ValidateOptionsResult Validate(string? name, ModuleSettings options) =>
            options.Max >= 1 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail("Aronia:Module:Max is 0; use at least 1.");
    }
}
