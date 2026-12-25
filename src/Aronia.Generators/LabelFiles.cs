using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Aronia.Generators;

/// <summary>One translation in a labels file: its key, its text, and where it is.</summary>
internal sealed record LabelEntry(string Key, string Value, LocationInfo? Location);

/// <summary>A <c>Labels.{language}.resx</c> file as read: its language, its translations, and what was wrong with it.</summary>
internal sealed record LabelFile(string Language, string Path, EquatableArray<LabelEntry> Entries, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>
/// The model's label translations (docs/spec/13-admin.md#languages): <c>Labels.{language}.resx</c> files in the model
/// project, which the Aronia build passes to the generator as additional files. Keys name what they translate:
/// <c>{type}</c> and <c>{type}:description</c>; <c>{type}.{field}</c>, <c>{type}.{field}:description</c> and <c>{type}.{field}:placeholder</c> (a computed value's key the same, without a placeholder; a plain
/// object's fields by their path in the type, <c>{type}.{field}.{field}</c>, or once for every use as
/// <c>{object}.{field}</c>); <c>group:{name}</c>; <c>{enum}.{member}</c>; <c>visibility:{group}</c> and <c>visibility:{group}:description</c>; <c>site:{id}</c>. A key the model doesn't have is an error, and
/// a default text (<c>[Display]</c>) a language doesn't translate a warning. The translations go into the manifest's
/// <c>labels</c>, by language and key.
/// </summary>
internal static class LabelFiles
{
    private const string Prefix = "Labels.";
    private const string Suffix = ".resx";

    private static readonly Regex LanguagePattern = new(@"^[a-z]{2,3}(-[A-Za-z0-9]{2,8})*\z", RegexOptions.CultureInvariant);

    /// <summary>The separator of a description key (<c>article:description</c>): not a key character, so no field key collides with it.</summary>
    public const string DescriptionSuffix = ":description";

    /// <summary>The separator of a field's placeholder key (<c>article.summary:placeholder</c>).</summary>
    public const string PlaceholderSuffix = ":placeholder";

    /// <summary>The prefix of a group's key (<c>group:SEO</c>).</summary>
    public const string GroupPrefix = "group:";

    /// <summary>The prefix of a visibility group's key (<c>visibility:members</c>).</summary>
    public const string VisibilityPrefix = "visibility:";

    /// <summary>The prefix of a site's key (<c>site:main</c>).</summary>
    public const string SitePrefix = "site:";

    public static bool IsLabelFile(string path)
    {
        var name = FileName(path);
        return name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) &&
            name.Length > Prefix.Length + Suffix.Length;
    }

    private static string FileName(string path)
    {
        var slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return slash < 0 ? path : path.Substring(slash + 1);
    }

    public static LabelFile Parse(AdditionalText file, CancellationToken cancellationToken)
    {
        var name = FileName(file.Path);
        var language = name.Substring(Prefix.Length, name.Length - Prefix.Length - Suffix.Length);
        var diagnostics = new List<DiagnosticInfo>();
        var entries = new List<LabelEntry>();
        var fileLocation = new LocationInfo(file.Path, new TextSpan(0, 0), new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 0)));
        if (!LanguagePattern.IsMatch(language))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.InvalidLabels, fileLocation,
                new[] { name, $"'{language}' isn't a language code (such as nb or pt-BR); name the file Labels.{{language}}.resx" }.ToEquatableArray()));
            return new LabelFile(language, file.Path, default, diagnostics.ToEquatableArray());
        }
        var text = file.GetText(cancellationToken);
        if (text is null)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.InvalidLabels, fileLocation, new[] { name, "the file can't be read" }.ToEquatableArray()));
            return new LabelFile(language, file.Path, default, diagnostics.ToEquatableArray());
        }
        XDocument document;
        try
        {
            document = XDocument.Parse(text.ToString(), LoadOptions.SetLineInfo);
        }
        catch (XmlException ex)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.InvalidLabels, At(file.Path, text, ex.LineNumber, ex.LinePosition) ?? fileLocation,
                new[] { name, "it isn't a valid .resx file: " + ex.Message }.ToEquatableArray()));
            return new LabelFile(language, file.Path, default, diagnostics.ToEquatableArray());
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var data in document.Root?.Elements("data") ?? [])
        {
            var info = (IXmlLineInfo)data;
            var location = info.HasLineInfo() ? At(file.Path, text, info.LineNumber, info.LinePosition) : fileLocation;
            var key = (string?)data.Attribute("name");
            void Report(string message) => diagnostics.Add(new DiagnosticInfo(Diagnostics.InvalidLabels, location, new[] { name, message }.ToEquatableArray()));
            if (key is null || key.Length == 0)
            {
                Report("a <data> element has no name");
                continue;
            }
            if (data.Attribute("type") is not null || data.Attribute("mimetype") is not null)
            {
                Report($"'{key}' isn't a string; labels are text");
                continue;
            }
            var value = data.Element("value")?.Value ?? "";
            if (value.Trim().Length == 0)
            {
                Report($"'{key}' has no text; leave the key out to show the default");
                continue;
            }
            if (!seen.Add(key))
            {
                Report($"'{key}' is translated more than once");
                continue;
            }
            entries.Add(new LabelEntry(key, value, location));
        }
        return new LabelFile(language, file.Path, entries.ToEquatableArray(), diagnostics.ToEquatableArray());
    }

    private static LocationInfo? At(string path, SourceText text, int line, int column)
    {
        if (line < 1 || line > text.Lines.Count)
        {
            return null;
        }
        var start = text.Lines[line - 1].Start + Math.Max(0, Math.Min(column - 1, text.Lines[line - 1].Span.Length));
        var position = new LinePosition(line - 1, Math.Max(0, column - 1));
        return new LocationInfo(path, new TextSpan(start, 0), new LinePositionSpan(position, position));
    }

    /// <summary>
    /// Checks the files against the model and returns the manifest's <c>labels</c> (null without translations). Reports
    /// unknown keys and a language translating the same file twice as errors, and default texts a language lacks as a
    /// warning per file.
    /// </summary>
    public static JObject? Build(IReadOnlyList<LabelFile> files, IReadOnlyList<TypeModel> types, IReadOnlyList<ObjectModel> objects, IReadOnlyList<EnumModel> enums,
        List<Diagnostic> diagnostics, IReadOnlyList<GroupModel>? groups = null, IReadOnlyList<SiteModel>? sites = null)
    {
        var objectsByName = objects.ToDictionary(o => o.FullName, o => o, StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var defaults = new SortedSet<string>(StringComparer.Ordinal);

        void AddFields(string root, IEnumerable<FieldModel> fields, ImmutableStackSet visited, bool withDefaults, bool computed = false)
        {
            foreach (var field in fields)
            {
                var key = root + "." + field.Key;
                known.Add(key);
                known.Add(key + DescriptionSuffix);
                if (!computed)
                {
                    known.Add(key + PlaceholderSuffix);
                }
                if (withDefaults && field.Editor is { } editor)
                {
                    if (editor.Label is not null)
                    {
                        defaults.Add(key);
                    }
                    if (editor.Description is not null)
                    {
                        defaults.Add(key + DescriptionSuffix);
                    }
                    if (editor.Placeholder is not null)
                    {
                        defaults.Add(key + PlaceholderSuffix);
                    }
                }
                if (field.Editor?.Group is { } group)
                {
                    known.Add(GroupPrefix + group);
                    defaults.Add(GroupPrefix + group);
                }
                if (field.ObjectName is { } objectName && objectsByName.TryGetValue(objectName, out var obj) && !visited.Contains(objectName))
                {
                    // A plain object's fields by their path in the type: an override of the object's own labels for this use.
                    AddFields(key, obj.Fields, visited.Add(objectName), withDefaults: false);
                }
            }
        }

        foreach (var type in types)
        {
            known.Add(type.Key);
            known.Add(type.Key + DescriptionSuffix);
            // Aronia's built-in types can be translated, but their own texts aren't a site's to supply.
            if (!type.BuiltIn)
            {
                if (type.Label is not null)
                {
                    defaults.Add(type.Key);
                }
                if (type.Description is not null)
                {
                    defaults.Add(type.Key + DescriptionSuffix);
                }
            }
            AddFields(type.Key, type.Fields, ImmutableStackSet.Empty, withDefaults: !type.BuiltIn);
            AddFields(type.Key, type.Computed, ImmutableStackSet.Empty, withDefaults: !type.BuiltIn, computed: true);
        }
        foreach (var obj in objects)
        {
            AddFields(obj.Name, obj.Fields, ImmutableStackSet.Empty.Add(obj.FullName), withDefaults: true);
        }
        foreach (var group in groups ?? [])
        {
            known.Add(VisibilityPrefix + group.Name);
            known.Add(VisibilityPrefix + group.Name + DescriptionSuffix);
            if (group.Label is not null)
            {
                defaults.Add(VisibilityPrefix + group.Name);
            }
            if (group.Description is not null)
            {
                defaults.Add(VisibilityPrefix + group.Name + DescriptionSuffix);
            }
        }
        foreach (var site in sites ?? [])
        {
            known.Add(SitePrefix + site.Id);
            if (site.Label is not null)
            {
                defaults.Add(SitePrefix + site.Id);
            }
        }
        foreach (var e in enums)
        {
            foreach (var member in e.Members)
            {
                known.Add(e.Name + "." + member.Key);
                if (member.Label is not null)
                {
                    defaults.Add(e.Name + "." + member.Key);
                }
            }
        }

        var result = new JObject();
        foreach (var group in files.GroupBy(f => f.Language, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var list = group.ToList();
            foreach (var extra in list.Skip(1))
            {
                diagnostics.Add(Diagnostic.Create(Diagnostics.InvalidLabels, Location.Create(extra.Path, new TextSpan(0, 0), new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 0))),
                    FileName(extra.Path), $"the language '{group.Key}' already has {FileName(list[0].Path)}"));
            }
            var file = list[0];
            var translations = new JObject();
            foreach (var entry in file.Entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!known.Contains(entry.Key))
                {
                    diagnostics.Add(Diagnostic.Create(Diagnostics.InvalidLabels, entry.Location?.ToLocation(), FileName(file.Path),
                        $"the model has nothing the key '{entry.Key}' names (keys: {{type}}, {{type}}:description, {{type}}.{{field}}, {{type}}.{{field}}:description, {{object}}.{{field}}, group:{{name}}, {{enum}}.{{member}}, site:{{id}})"));
                    continue;
                }
                translations.Add(entry.Key, entry.Value);
            }
            var missing = defaults.Where(d => file.Entries.All(e => e.Key != d)).ToList();
            if (missing.Count > 0)
            {
                diagnostics.Add(Diagnostic.Create(Diagnostics.MissingLabels, Location.Create(file.Path, new TextSpan(0, 0), new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 0))),
                    FileName(file.Path), missing.Count == 1 ? "1 default text" : $"{missing.Count} default texts",
                    string.Join(", ", missing.Take(10)) + (missing.Count > 10 ? $" and {missing.Count - 10} more" : "")));
            }
            if (!translations.IsEmpty)
            {
                result.Add(group.Key, translations);
            }
        }
        return result.IsEmpty ? null : result;
    }

    /// <summary>A small persistent set of object names on the path being walked (plain objects aren't recursive, but a walk guards anyway).</summary>
    private sealed class ImmutableStackSet
    {
        public static readonly ImmutableStackSet Empty = new(null, null);

        private readonly string? _name;
        private readonly ImmutableStackSet? _rest;

        private ImmutableStackSet(string? name, ImmutableStackSet? rest)
        {
            _name = name;
            _rest = rest;
        }

        public ImmutableStackSet Add(string name) => new(name, this);

        public bool Contains(string name)
        {
            for (var set = this; set is not null; set = set._rest)
            {
                if (set._name == name)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
