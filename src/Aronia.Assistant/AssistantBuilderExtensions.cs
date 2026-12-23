using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Operations.Users;
using Aronia.Postgres;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Assistant;

public static class AssistantBuilderExtensions
{
    /// <summary>
    /// Adds the admin assistant (docs/spec/08-agents.md#the-admin-assistant-m22, ADR 0034): a turn endpoint on the Authoring
    /// API that runs a model with the assistant's tools as the signed-in person, the usage table and budget, and the
    /// <c>assistant</c> entry in the admin's <c>aronia-config</c>. Configured by <c>Aronia:Assistant</c> (and
    /// <paramref name="configure"/>); off until a model is configured. A model's client is the host's own keyed
    /// <c>IChatClient</c> registered under the model's name, when there is one, else the built-in client for its
    /// <c>Protocol</c> (<c>anthropic</c> or <c>openai</c>). Needs <c>UsePostgres()</c>, or
    /// a storage provider that registers an <see cref="IAssistantUsageStore"/>.
    /// </summary>
    public static AroniaBuilder AddAssistant(this AroniaBuilder builder, Action<AssistantOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddOptions<AssistantOptions>()
            .BindResumable(AssistantOptions.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        if (configure is not null)
        {
            services.Configure(configure);
        }
        // A host built through AddAroniaCore alone (test templates) still registers this validator, which reads the
        // host's environment and roles through AroniaHostSettings; AddAronia registers the same singleton.
        services.TryAddSingleton<AroniaHostSettings>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AssistantOptions>, AssistantOptionsValidator>());
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<AssistantOptions>>().Value);
        services.TryAddSingleton<AssistantState>();
        services.TryAddSingleton<IAdminAssistantInfo>(sp => sp.GetRequiredService<AssistantState>());
        // UsePostgres()'s database, unless the storage provider brings the tables itself.
        services.TryAddSingleton<IAssistantUsageStore>(sp => new AssistantUsageStore(sp.GetRequiredService<PostgresStorageOptions>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUserRecords, AssistantUserRecords>());
        services.TryAddSingleton<AssistantBudget>();
        services.TryAddSingleton<PendingConfirmations>();
        services.TryAddSingleton<AssistantTools>();
        services.TryAddSingleton<AssistantPrompt>();
        services.TryAddSingleton<AssistantTurn>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, AssistantStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, AssistantConnections>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, AssistantEndpoints>());
        builder.AddJob<AssistantUsagePruneJob>();
        return builder;
    }
}

/// <summary>The models' endpoints, which get the conversation and a key.</summary>
internal sealed class AssistantConnections(AssistantOptions options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() => options.Models.SelectMany(m => UnencryptedConnection.OfUrl($"{AssistantOptions.Section}:Models:{m.Key}:Endpoint", m.Value.Endpoint));
}

/// <summary>A deleted user's tokens per day and running turn go with them: both are kept by the user's id, an email address.</summary>
internal sealed class AssistantUserRecords(IAssistantUsageStore store) : IUserRecords
{
    public Task DeleteUserAsync(string userId, CancellationToken cancellationToken) => store.DeleteUserAsync(userId, cancellationToken);
}
