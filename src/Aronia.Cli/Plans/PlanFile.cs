using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Json;

namespace Aronia.Cli.Plans;

/// <summary>
/// A plan file (docs/spec/08-agents.md#plans), YAML or JSON, read into the plan document <c>plans.apply</c> takes:
/// <c>{ "$markdown": "@texts/hello.md" }</c> becomes the file's Markdown, <c>{ "$html": "@texts/page.html" }</c> the file's HTML, and <c>{ "$asset": "@files/hero.jpg" }</c> a local
/// file that applying the plan uploads (<see cref="PlanAssets"/>), as does a blob field's <c>{ "$blob": "@files/hero.jpg" }</c>. File references are relative to the plan's
/// folder (or, for <c>$asset</c> and <c>$blob</c> when <c>--files</c> is given, that folder) and never leave it: no absolute path, drive or <c>..</c> (the domain core refuses those too), and no symbolic
/// link that resolves outside the folder.
/// </summary>
internal static class PlanFile
{
    /// <param name="files">The folder <c>--files</c> names, where <c>$asset</c> and <c>$blob</c> paths are looked up instead of the plan's folder; <c>$markdown</c> files stay relative to the plan's folder.</param>
    public static JsonObject Read(CliContext context, string path, string? files = null)
    {
        var (plan, full, _) = ReadRaw(context, path);
        var folder = Path.GetDirectoryName(full)!;
        var filesFolder = folder;
        var filesGiven = files is not null;
        if (files is not null)
        {
            filesFolder = context.ResolvePath(files);
            if (!Directory.Exists(filesFolder))
            {
                throw new CliProblemException(new CliProblem("usage", "fileNotFound", $"There is no folder '{files}'.",
                    Hint: "--files names the folder the plan's $asset and $blob paths are relative to."));
            }
        }
        return (JsonObject)ResolveFiles(plan, folder, filesFolder, filesGiven, context.Display(full))!;
    }

    /// <summary>A plan file as written, its file references unread: the plan, the file's full path and its text.</summary>
    public static (JsonObject Plan, string FullPath, string Text) ReadRaw(CliContext context, string path)
    {
        var full = context.ResolvePath(path);
        if (!File.Exists(full))
        {
            throw new CliProblemException(new CliProblem("usage", "fileNotFound", $"There is no plan file '{path}'.", Hint: "Paths are relative to the working directory."));
        }
        var text = File.ReadAllText(full, Encoding.UTF8);
        var display = context.Display(full);
        JsonNode? document;
        if (full.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                document = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                // A property given twice and half a surrogate pair are otherwise thrown only when first read.
                RequestJson.Check(document);
            }
            catch (JsonException e)
            {
                throw new CliProblemException(new CliProblem("usage", "badPlan", $"{display} isn't valid JSON: {e.Message}"));
            }
        }
        else
        {
            document = Yaml.Parse(text, display);
        }
        if (document is not JsonObject plan)
        {
            throw new CliProblemException(new CliProblem("usage", "badPlan", $"{display} must hold a plan: a mapping with version, steps and so on.",
                Hint: "See docs/spec/08-agents.md#plans."));
        }
        return (plan, full, text);
    }

    private static JsonNode? ResolveFiles(JsonNode? node, string planFolder, string filesFolder, bool filesGiven, string display)
    {
        switch (node)
        {
            case JsonObject o when o.ContainsKey(PlanAssets.ReservedKey):
                throw new CliProblemException(new CliProblem("usage", "badPlan", $"{display}: '{PlanAssets.ReservedKey}' isn't a plan key.",
                    Hint: "Name a file with { $asset: \"@files/hero.jpg\" } or { $blob: \"@files/hero.jpg\" }, relative to the plan's folder or the folder --files names."));
            case JsonObject o when o.Count == 1 && o["$markdown"] is JsonValue value && value.TryGetValue<string>(out var text) && IsFileReference(text):
                return new JsonObject { ["$markdown"] = ReadReference(text, planFolder, display) };
            case JsonObject o when o.Count == 1 && o["$html"] is JsonValue htmlValue && htmlValue.TryGetValue<string>(out var htmlText) && IsHtmlFileReference(htmlText):
                return new JsonObject { ["$html"] = ReadReference(htmlText, planFolder, display) };
            case JsonObject o when o["$blob"] is JsonValue blobFile && blobFile.TryGetValue<string>(out var local) && local.Length > 1 && local[0] == '@':
            {
                // A blob field's value from a file (what export writes): uploaded when the plan is applied.
                var path = ResolveReference(local, filesFolder, display, asset: true, filesGiven);
                var copy = new JsonObject(o.Where(p => p.Key != "$blob").Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
                copy["name"] ??= Path.GetFileName(path);
                return PlanAssets.Local(copy, path, filesFolder);
            }
            case JsonObject o when o["$asset"] is JsonValue asset && asset.TryGetValue<string>(out var file) && file.Length > 1 && file[0] == '@':
            {
                // The file is uploaded when the plan is applied (PlanAssets); until then it is a local path.
                var copy = new JsonObject(o.Where(p => p.Key != "$asset").Select(p => KeyValuePair.Create(p.Key, ResolveFiles(p.Value, planFolder, filesFolder, filesGiven, display))));
                var path = ResolveReference(file, filesFolder, display, asset: true, filesGiven);
                copy["$asset"] = PlanAssets.Local(new JsonObject { ["name"] = Path.GetFileName(path) }, path, filesFolder);
                return copy;
            }
            case JsonObject o:
                return new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, ResolveFiles(p.Value, planFolder, filesFolder, filesGiven, display))));
            case JsonArray a:
                return new JsonArray([.. a.Select(i => ResolveFiles(i, planFolder, filesFolder, filesGiven, display))]);
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>The core's rule (Aronia.Plans.PlanOperations.IsFileReference): <c>@</c> and a path without whitespace ending in .md or .markdown.</summary>
    public static bool IsFileReference(string value) =>
        value.Length > 1 && value[0] == '@' && !value.Any(char.IsWhiteSpace)
        && (value.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? value.Length > 4 : value.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase) && value.Length > 10);

    /// <summary>The core's rule (Aronia.Plans.PlanOperations.IsHtmlFileReference): <c>@</c> and a path without whitespace ending in .html or .htm.</summary>
    public static bool IsHtmlFileReference(string value) =>
        value.Length > 1 && value[0] == '@' && !value.Any(char.IsWhiteSpace)
        && (value.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? value.Length > 5 : value.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) && value.Length > 4);

    /// <summary>Reads a file reference's Markdown, refusing paths that aren't relative or that leave the plan's folder.</summary>
    public static string ReadReference(string reference, string folder, string display) => File.ReadAllText(ResolveReference(reference, folder, display), Encoding.UTF8);

    /// <summary>A file reference's full path, refusing paths that aren't relative or that leave the plan's folder (symbolic links included).</summary>
    public static string ResolveReference(string reference, string folder, string display) => ResolveReference(reference, folder, display, asset: false, filesGiven: false);

    private static string ResolveReference(string reference, string folder, string display, bool asset, bool filesGiven)
    {
        var relative = reference[1..];
        if (relative.Contains('\0', StringComparison.Ordinal))
        {
            throw new CliProblemException(new CliProblem("usage", "badPlan", $"{display}: a file reference holds a NUL character.", Hint: "See docs/spec/08-agents.md#plans."));
        }
        if (relative[0] is '/' or '\\' || relative.Contains(':', StringComparison.Ordinal) || relative.Split('/', '\\').Any(s => s == ".."))
        {
            throw Escapes(reference, display, asset, filesGiven);
        }
        var root = Path.GetFullPath(folder);
        var target = Path.GetFullPath(Path.Combine(root, relative));
        if (!Inside(root, target))
        {
            throw Escapes(reference, display, asset, filesGiven);
        }
        if (!File.Exists(target))
        {
            throw Missing();
        }
        // A symbolic link (the file, a folder on the way, or anything their targets go through) must stay inside its folder too.
        string resolved, resolvedRoot;
        try
        {
            resolved = RealPath.Of(target);
            resolvedRoot = RealPath.Of(root);
        }
        catch (IOException)
        {
            // Links in a loop lead to no file.
            throw Missing();
        }
        if (!Inside(resolvedRoot, resolved))
        {
            throw Escapes(reference, display, asset, filesGiven);
        }
        if (!File.Exists(resolved))
        {
            throw Missing();
        }
        return target;

        CliProblemException Missing() => new(new CliProblem("usage", "fileNotFound", $"{display}: the file '{relative}' doesn't exist.",
            Hint: filesGiven ? "File references are relative to the folder given with --files." : "File references are relative to the plan file's folder."));
    }

    private static bool Inside(string root, string path)
    {
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static CliProblemException Escapes(string reference, string display, bool asset, bool filesGiven) =>
        new(new CliProblem("usage", "badInput", $"{display}: the file reference '{reference}' must be a relative path inside {(filesGiven ? "the folder given with --files" : "the plan's folder")}.",
            Hint: filesGiven
                ? "Write the path relative to the folder --files names, without '..', a leading '/' or a drive (hero.jpg), and keep linked files inside the folder."
                : $"Write the path relative to the plan file, without '..', a leading '/' or a drive ({(asset ? "files/hero.jpg" : "texts/hello.md")}), and keep linked files inside the folder."));
}
