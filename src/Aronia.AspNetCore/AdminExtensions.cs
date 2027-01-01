using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Hosting;

namespace Aronia.AspNetCore;

/// <summary>
/// Builds the registration of one admin extension (docs/spec/13-admin.md#extensions, ADR 0047): the files it serves
/// under <c>/admin/static/ext/{name}/</c> and the editors it adds. Without <c>AddAdmin()</c> the registration does nothing.
/// </summary>
public sealed class AdminExtensionBuilder
{
    internal AdminExtensionBuilder(string name) => Name = name;

    /// <summary>The extension's name: in its URL and as the prefix of its editor keys (<c>{name}/{editor}</c>).</summary>
    public string Name { get; }

    internal List<(Assembly Assembly, string Prefix)> Sources { get; } = [];

    internal List<string> Editors { get; } = [];

    /// <summary>
    /// Embeds a build output's files: the assembly's embedded resources whose logical name starts with <c>{prefix}/</c>.
    /// It must hold <c>extension.json</c> at its root. Call it for each assembly or prefix that has files.
    /// </summary>
    public AdminExtensionBuilder Files(Assembly assembly, string prefix)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(prefix);
        Sources.Add((assembly, prefix));
        return this;
    }

    /// <summary>Adds a field editor key, used as <c>[Editor("{name}/{editor}")]</c> in the content model.</summary>
    public AdminExtensionBuilder Editor(string editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        Editors.Add(editor);
        return this;
    }
}

/// <summary>The admin extension registrations, in the order <c>AddAdminExtension</c> was called.</summary>
internal sealed class AdminExtensionDeclarations
{
    private (List<AdminExtension> Extensions, List<string> Failures)? _loaded;

    public List<AdminExtensionBuilder> Extensions { get; } = [];

    /// <summary>Loads and checks the registrations once, shared by startup validation and the registry.</summary>
    public (List<AdminExtension> Extensions, List<string> Failures) Load() => _loaded ??= AdminExtensionLoader.Load(Extensions);

    /// <summary>Finds or adds the host's declarations singleton, so AddAdminExtension works before or after AddAdmin.</summary>
    public static AdminExtensionDeclarations For(IServiceCollection services)
    {
        var declarations = services.FirstOrDefault(descriptor => descriptor.ServiceType == typeof(AdminExtensionDeclarations))?.ImplementationInstance as AdminExtensionDeclarations;
        if (declarations is null)
        {
            declarations = new AdminExtensionDeclarations();
            services.AddSingleton(declarations);
        }
        return declarations;
    }
}

/// <summary>Validates the admin extension registrations at startup, through <c>MapAronia()</c>'s configuration check.</summary>
internal sealed class AdminExtensionValidationOptions
{
}

/// <summary>Checks every registered admin extension's declaration, name, editors, files and <c>extension.json</c>.</summary>
internal sealed class AdminExtensionRegistryValidator(AdminExtensionDeclarations declarations) : IValidateOptions<AdminExtensionValidationOptions>
{
    public ValidateOptionsResult Validate(string? name, AdminExtensionValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var (_, failures) = declarations.Load();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public static class AdminExtensionBuilderExtensions
{
    /// <summary>
    /// Registers an admin extension (docs/spec/13-admin.md#extensions, ADR 0047): its embedded files are served under
    /// <c>/admin/static/ext/{name}/</c> and named in the admin's <c>aronia-config</c> before any of its code loads.
    /// Without <c>AddAdmin()</c> the registration does nothing. Its script can do everything the signed-in person may.
    /// </summary>
    public static AroniaBuilder AddAdminExtension(this AroniaBuilder builder, string name, Action<AdminExtensionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(configure);
        var extension = new AdminExtensionBuilder(name);
        configure(extension);
        AdminExtensionDeclarations.For(builder.Services).Extensions.Add(extension);
        return builder;
    }
}

/// <summary>One loaded admin extension: its manifest's API version, files and editors, and the files it serves.</summary>
internal sealed record AdminExtension(
    string Name,
    int Api,
    string Script,
    IReadOnlyList<string> Styles,
    IReadOnlyList<string> Editors,
    IReadOnlyDictionary<string, EmbeddedFile> Files);

/// <summary>The root <c>extension.json</c> of an extension's build output.</summary>
internal sealed class AdminExtensionManifest
{
    public int? Api { get; set; }

    public string? Script { get; set; }

    public List<string?>? Styles { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AdminExtensionManifest))]
internal sealed partial class AdminExtensionJsonContext : JsonSerializerContext;

/// <summary>The registered admin extensions, loaded from their embedded files once and kept in memory.</summary>
internal sealed class AdminExtensionRegistry
{
    public const int SupportedApi = 1;

    public const string ManifestFile = "extension.json";

    private readonly Dictionary<string, AdminExtension> _byName;

    public AdminExtensionRegistry(AdminExtensionDeclarations declarations)
    {
        var (extensions, failures) = declarations.Load();
        Extensions = extensions;
        Failures = failures;
        _byName = extensions.ToDictionary(e => e.Name, StringComparer.Ordinal);
    }

    public IReadOnlyList<AdminExtension> Extensions { get; }

    public IReadOnlyList<string> Failures { get; }

    /// <summary>Finds a served file by extension name and path, both case-sensitive.</summary>
    public bool TryGetFile(string name, string path, out EmbeddedFile file)
    {
        if (_byName.TryGetValue(name, out var extension) && extension.Files.TryGetValue(path, out var found))
        {
            file = found;
            return true;
        }
        file = null!;
        return false;
    }

    /// <summary>Whether a registered extension provides an editor key (<c>{extension}/{editor}</c>).</summary>
    public bool HasEditor(string key)
    {
        var slash = key.IndexOf('/');
        return slash > 0 && slash < key.Length - 1
            && _byName.TryGetValue(key[..slash], out var extension)
            && extension.Editors.Contains(key[(slash + 1)..], StringComparer.Ordinal);
    }
}

internal static class AdminExtensionLoader
{
    /// <summary>Loads and checks every registration. Returns every failure, and the extensions that had none.</summary>
    public static (List<AdminExtension> Extensions, List<string> Failures) Load(IReadOnlyList<AdminExtensionBuilder> declarations)
    {
        var extensions = new List<AdminExtension>();
        var failures = new List<string>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
        {
            var name = declaration.Name;
            if (!IsValidName(name))
            {
                failures.Add($"The admin extension name '{name}' is not valid. Use a lowercase letter followed by lowercase letters, digits or hyphens, at most 64 characters.");
                continue;
            }
            if (!names.Add(name))
            {
                failures.Add($"The admin extension '{name}' is registered twice. Register each admin extension once with AddAdminExtension().");
                continue;
            }
            var valid = true;
            var editors = new List<string>();
            var editorNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var editor in declaration.Editors)
            {
                if (!IsValidEditor(editor))
                {
                    failures.Add($"The editor name '{editor}' of the admin extension '{name}' is not valid. Use a lowercase letter followed by letters or digits, at most 64 characters.");
                    valid = false;
                    continue;
                }
                if (!editorNames.Add(editor))
                {
                    failures.Add($"The admin extension '{name}' names the editor '{editor}' twice. Name each editor once with Editor().");
                    valid = false;
                    continue;
                }
                editors.Add(editor);
            }
            var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var hadResource = false;
            foreach (var (assembly, prefix) in declaration.Sources)
            {
                foreach (var (path, content) in EmbeddedFileLoader.Read(assembly, prefix))
                {
                    hadResource = true;
                    if (!IsSafeRelativePath(path))
                    {
                        failures.Add($"The admin extension '{name}' embeds the file '{path}', which is not a relative path inside its output. Keep every embedded file under '{prefix}/' without '..' or a leading slash.");
                        valid = false;
                        continue;
                    }
                    contents.TryAdd(path, content);
                }
            }
            if (!hadResource)
            {
                failures.Add($"The admin extension '{name}' has no files. Call Files(assembly, prefix) with an assembly whose embedded resources start with '{{prefix}}/'.");
                valid = false;
                continue;
            }
            if (!contents.TryGetValue(AdminExtensionRegistry.ManifestFile, out var manifestBytes))
            {
                failures.Add($"The admin extension '{name}' has no extension.json at the root of its files. Add extension.json with \"api\", \"script\" and \"styles\" to its embedded files.");
                continue;
            }
            AdminExtensionManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize(Encoding.UTF8.GetString(manifestBytes), AdminExtensionJsonContext.Default.AdminExtensionManifest);
            }
            catch (JsonException ex)
            {
                failures.Add($"The admin extension '{name}' has a malformed extension.json: {ex.Message} Give it the shape {{ \"api\": 1, \"script\": \"index-3f2a.js\", \"styles\": [\"index-9b1c.css\"] }}.");
                continue;
            }
            if (manifest is null || manifest.Api is not { } api)
            {
                failures.Add($"The admin extension '{name}' has an extension.json without \"api\". Name the API version it was built for, such as \"api\": 1.");
                continue;
            }
            if (manifest.Script is not { Length: > 0 } script)
            {
                failures.Add($"The admin extension '{name}' has an extension.json without \"script\". Name the script file its build made.");
                continue;
            }
            if (!IsSafeRelativePath(script))
            {
                failures.Add($"The admin extension '{name}' names the script '{script}' in extension.json. Use a relative path inside the build output, without a leading slash or '..'.");
                valid = false;
            }
            else if (script == AdminExtensionRegistry.ManifestFile)
            {
                failures.Add($"The admin extension '{name}' names extension.json as its script, and the admin doesn't serve extension.json. Name the script file its build made.");
                valid = false;
            }
            else if (!contents.ContainsKey(script))
            {
                failures.Add($"The admin extension '{name}' names the script '{script}' in extension.json, but no embedded file has that path. Add the file to the embedded resources or fix extension.json.");
                valid = false;
            }
            var styles = new List<string>();
            foreach (var style in manifest.Styles ?? [])
            {
                if (style is not { Length: > 0 } || !IsSafeRelativePath(style))
                {
                    failures.Add($"The admin extension '{name}' names the style '{style}' in extension.json. Use a relative path inside the build output, without a leading slash or '..'.");
                    valid = false;
                    continue;
                }
                if (style == AdminExtensionRegistry.ManifestFile)
                {
                    failures.Add($"The admin extension '{name}' names extension.json as a style, and the admin doesn't serve extension.json. Name the style file its build made.");
                    valid = false;
                    continue;
                }
                if (!contents.ContainsKey(style))
                {
                    failures.Add($"The admin extension '{name}' names the style '{style}' in extension.json, but no embedded file has that path. Add the file to the embedded resources or fix extension.json.");
                    valid = false;
                    continue;
                }
                styles.Add(style);
            }
            if (!valid)
            {
                continue;
            }
            var files = contents
                .Where(file => file.Key != AdminExtensionRegistry.ManifestFile)
                .ToDictionary(file => file.Key, file => EmbeddedFileLoader.Create(file.Key, file.Value), StringComparer.Ordinal);
            extensions.Add(new AdminExtension(name, api, script, styles, editors, files));
        }
        return (extensions, failures);
    }

    /// <summary>The extension name pattern from docs/spec/13-admin.md#extensions: <c>[a-z][a-z0-9-]{0,63}</c>.</summary>
    internal static bool IsValidName(string value) =>
        value.Length is > 0 and <= 64
        && value[0] is >= 'a' and <= 'z'
        && value.Skip(1).All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    /// <summary>The editor pattern of <c>[Editor("{extension}/{editor}")]</c>, as <c>ModelParser.EditorKeyPattern</c>: <c>[a-z][a-zA-Z0-9]{0,63}</c>.</summary>
    internal static bool IsValidEditor(string value) =>
        value.Length is > 0 and <= 64
        && value[0] is >= 'a' and <= 'z'
        && value.Skip(1).All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9');

    /// <summary>A relative path inside a build output: no leading slash, no drive, no backslash, no '..', and no empty segment.</summary>
    internal static bool IsSafeRelativePath(string path) =>
        path.Length > 0
        && !path.StartsWith('/')
        && !path.Contains('\\', StringComparison.Ordinal)
        && !path.Contains("..", StringComparison.Ordinal)
        && !path.Contains(':', StringComparison.Ordinal)
        && path.Split('/').All(segment => segment.Length > 0 && segment != ".");
}
