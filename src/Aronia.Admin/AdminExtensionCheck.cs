using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Schema;
using Aronia.Webhooks;

namespace Aronia.Admin;

/// <summary>
/// Warns at startup about admin extensions the model and the host don't agree on: an extension built for another API
/// version (the admin falls back to its built-in editors), and <c>[Editor]</c> keys in the model that no registered
/// extension provides (docs/spec/13-admin.md#extensions).
/// </summary>
internal sealed partial class AdminExtensionCheck(IServiceProvider services, ILogger<AdminExtensionCheck> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        var registry = services.GetService(typeof(AdminExtensionRegistry)) as AdminExtensionRegistry;
        if (registry is null || registry.Failures.Count > 0)
        {
            return Task.CompletedTask;
        }
        foreach (var extension in registry.Extensions)
        {
            if (extension.Api != AdminExtensionRegistry.SupportedApi)
            {
                LogApiVersion(logger, extension.Name, extension.Api, AdminExtensionRegistry.SupportedApi);
            }
        }
        if (services.GetService(typeof(SchemaRegistry)) is not SchemaRegistry schema)
        {
            return Task.CompletedTask;
        }
        var missing = MissingEditors(schema.CodeSchema, registry);
        if (missing.Count > 0)
        {
            LogMissingEditors(logger, string.Join(", ", missing));
        }
        return Task.CompletedTask;
    }

    /// <summary>The model's <c>[Editor]</c> keys that no registered extension provides, sorted.</summary>
    internal static IReadOnlyList<string> MissingEditors(ContentSchema schema, AdminExtensionRegistry registry)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in schema.Types)
        {
            foreach (var field in type.Fields)
            {
                Add(field);
            }
        }
        foreach (var obj in schema.Objects)
        {
            foreach (var field in obj.Fields)
            {
                Add(field);
            }
        }
        return [.. keys];
        void Add(FieldSchema field)
        {
            if (field.Editor is { Length: > 0 } editor && !registry.HasEditor(editor))
            {
                keys.Add(editor);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The admin extension '{Extension}' was built for admin API version {Api}, but this host supports version {Supported}. " +
        "The admin will use its built-in editors; rebuild the extension for the supported API version.")]
    private static partial void LogApiVersion(ILogger logger, string extension, int api, int supported);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The content model names [Editor] keys that no registered admin extension provides: {Keys}. " +
        "Register the extension with AddAdminExtension(name, ...) and its editor with Editor(editor), or remove the attribute.")]
    private static partial void LogMissingEditors(ILogger logger, string keys);
}
