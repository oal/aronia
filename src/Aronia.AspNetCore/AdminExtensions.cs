using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Users;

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

    internal List<AdminSectionBuilder> Sections { get; } = [];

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

    /// <summary>
    /// Adds the section this extension puts in the admin at <c>/admin/{name}</c> (docs/spec/13-admin.md#extensions).
    /// An extension has one section. Call <c>Title</c>, <c>Icon</c> and <c>ShownFor</c> on it.
    /// </summary>
    public AdminExtensionBuilder Section(Action<AdminSectionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var section = new AdminSectionBuilder();
        configure(section);
        Sections.Add(section);
        return this;
    }
}

/// <summary>
/// Declares one admin extension's section: its title in each UI language, its icon and the operations that show it.
/// Checked at startup.
/// </summary>
public sealed class AdminSectionBuilder
{
    internal List<(string Language, string Text)> Titles { get; } = [];

    internal string? IconName { get; set; }

    internal List<string> Operations { get; } = [];

    /// <summary>Sets the section's title in one UI language (<c>en</c>, <c>nb</c>, <c>da</c>, <c>sv</c>, <c>de</c> or <c>fr</c>). English is required.</summary>
    public AdminSectionBuilder Title(string language, string text)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(text);
        Titles.Add((language, text));
        return this;
    }

    /// <summary>The admin's icon, by name, beside the section's name in the panel, Find and the loading page.</summary>
    public AdminSectionBuilder Icon(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        IconName = name;
        return this;
    }

    /// <summary>One or more operations; the section shows when the person may run any of them (<c>access.mine</c>).</summary>
    public AdminSectionBuilder ShownFor(params string[] operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        Operations.AddRange(operations);
        return this;
    }
}

/// <summary>The admin extension registrations, in the order <c>AddAdminExtension</c> was called.</summary>
internal sealed class AdminExtensionDeclarations
{
    private (List<AdminExtension> Extensions, List<string> Failures)? _loaded;

    public List<AdminExtensionBuilder> Extensions { get; } = [];

    /// <summary>Loads and checks the registrations once, shared by startup validation and the registry.</summary>
    public (List<AdminExtension> Extensions, List<string> Failures) Load(OperationCatalog catalog) => _loaded ??= AdminExtensionLoader.Load(Extensions, catalog);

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

/// <summary>Checks every registered admin extension's declaration, name, editors, section, files and <c>extension.json</c>.</summary>
internal sealed class AdminExtensionRegistryValidator(AdminExtensionDeclarations declarations, OperationCatalog catalog) : IValidateOptions<AdminExtensionValidationOptions>
{
    public ValidateOptionsResult Validate(string? name, AdminExtensionValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var (_, failures) = declarations.Load(catalog);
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

/// <summary>One loaded admin extension: its manifest's API version, files, editors and section, and the files it serves.</summary>
internal sealed record AdminExtension(
    string Name,
    int Api,
    string Script,
    IReadOnlyList<string> Styles,
    IReadOnlyList<string> Editors,
    AdminSection? Section,
    IReadOnlyDictionary<string, EmbeddedFile> Files);

/// <summary>A section an admin extension adds: its icon, titles by UI language, and the operations that show it.</summary>
internal sealed record AdminSection(string Icon, IReadOnlyDictionary<string, string> Titles, IReadOnlyList<string> Operations);

/// <summary>The icon names an admin extension's section may use (the short list the public API offers).</summary>
internal static class AdminSectionIcons
{
    public static readonly IReadOnlyList<string> Names =
    [
        "home", "changesets", "settings", "chart", "inbox", "content", "folder", "pencil", "trash", "restore",
        "menu", "filter", "close", "chevronDown", "chevronUp", "chevronRight", "arrowLeft", "arrowRight", "check",
        "plus", "copy", "more", "history", "arrowUp", "arrowDown", "upload", "alert", "review", "clock", "agent",
        "mine", "system", "play", "bolt", "people", "signOut", "globe", "key", "link", "site", "preview",
        "external", "reload", "desktop", "tablet", "phone", "collapse", "expand", "info", "image", "search",
        "grid", "list", "video", "audio", "file", "focus", "lock", "point", "swap", "spark",
    ];
}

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

    /// <summary>The admin's own top-level addresses, which no extension's section may take (tests/fixtures/admin-sections/addresses.json).</summary>
    public static readonly IReadOnlyList<string> ReservedNames =
        ["assets", "changesets", "content", "entries", "forms", "people", "preview", "schema", "settings", "static", "statistics", "system"];

    private readonly Dictionary<string, AdminExtension> _byName;

    public AdminExtensionRegistry(AdminExtensionDeclarations declarations, OperationCatalog catalog)
    {
        var (extensions, failures) = declarations.Load(catalog);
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
    public static (List<AdminExtension> Extensions, List<string> Failures) Load(IReadOnlyList<AdminExtensionBuilder> declarations, OperationCatalog catalog)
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
            if (AdminExtensionRegistry.ReservedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                failures.Add($"The admin extension '{name}' has the name of one of the admin's own addresses. Choose another name for it.");
                continue;
            }
            if (!TryReadSection(name, declaration.Sections, catalog, failures, out var section))
            {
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
            extensions.Add(new AdminExtension(name, api, script, styles, editors, section, files));
        }
        return (extensions, failures);
    }

    /// <summary>Checks and reads one extension's section declaration. False when it has failures (which are added).</summary>
    private static bool TryReadSection(string name, IReadOnlyList<AdminSectionBuilder> calls, OperationCatalog catalog, List<string> failures, out AdminSection? section)
    {
        section = null;
        if (calls.Count == 0)
        {
            return true;
        }
        if (calls.Count > 1)
        {
            failures.Add($"The admin extension '{name}' calls Section() more than once. An extension has one section.");
            return false;
        }
        var declaration = calls[0];
        var before = failures.Count;
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (language, text) in declaration.Titles)
        {
            if (!UiLanguages.All.Contains(language))
            {
                failures.Add($"The admin extension '{name}' has a section title in '{language}', which isn't a UI language. Use one of {string.Join(", ", UiLanguages.All)}.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                failures.Add($"The admin extension '{name}' has an empty section title in '{language}'. Give it a title with Title(\"{language}\", \"...\").");
                continue;
            }
            if (!titles.TryAdd(language, text))
            {
                failures.Add($"The admin extension '{name}' sets its section's '{language}' title twice. Set each language's title once.");
            }
        }
        if (!titles.ContainsKey(UiLanguages.English))
        {
            failures.Add($"The admin extension '{name}' has a section without an English title. Call Title(\"en\", \"...\") on its Section().");
        }
        if (string.IsNullOrEmpty(declaration.IconName))
        {
            failures.Add($"The admin extension '{name}' has a section without an icon. Call Icon(\"...\") with one of: {string.Join(", ", AdminSectionIcons.Names)}.");
        }
        else if (!AdminSectionIcons.Names.Contains(declaration.IconName, StringComparer.Ordinal))
        {
            failures.Add($"The admin extension '{name}' names the section icon '{declaration.IconName}', which isn't one of the admin's icons. Use one of: {string.Join(", ", AdminSectionIcons.Names)}.");
        }
        if (declaration.Operations.Count == 0)
        {
            failures.Add($"The admin extension '{name}' has a section without an operation. Call ShownFor(\"...\") with at least one operation.");
        }
        foreach (var operation in declaration.Operations)
        {
            if (string.IsNullOrWhiteSpace(operation) || catalog.Find(operation) is null)
            {
                failures.Add($"The admin extension '{name}' names the section operation '{operation}', which the host doesn't have. Call ShownFor() with operations from the operation catalog.");
            }
        }
        if (failures.Count != before)
        {
            return false;
        }
        section = new AdminSection(declaration.IconName!, titles, [.. declaration.Operations]);
        return true;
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
