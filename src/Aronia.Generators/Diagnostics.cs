using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Aronia.Generators;

/// <summary>The model and catalog diagnostics. Ids match the analyzer table in docs/spec/04-schema.md.</summary>
internal static class Diagnostics
{
    private const string Model = "Aronia.Model";
    private const string Catalog = "Aronia.Catalog";

    public static readonly DiagnosticDescriptor UnsupportedFieldType = new(
        "ARN0001", "Unsupported field type", "The property '{0}' has type '{1}', which isn't a supported field type{2}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NameCollision = new(
        "ARN0027", "Generated name collision", "The name '{0}' can't be used: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor PersonalDataNested = new(
        "ARN0028", "Personal data inside a component or object", "'{0}' can't be [PersonalData]: mark the entry type's own field that holds it (sync scrubs an entry's own fields)",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor PersonalDataUnscrubbable = new(
        "ARN0029", "Personal data sync can't scrub", "'{0}' can't be [PersonalData] as it is: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor EditorAttributeMisuse = new(
        "ARN0030", "Editor attribute doesn't apply", "[{0}] doesn't apply to '{1}': {2}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidLabels = new(
        "ARN0031", "Invalid label translation", "{0}: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MissingLabels = new(
        "ARN0032", "Label translation missing", "{0} has no translation of {1} (the default text shows instead): {2}",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor StegaMisuse = new(
        "ARN0033", "Stega doesn't apply", "[Stega] doesn't apply to '{0}': {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateKey = new(
        "ARN0002", "Two types share a key", "The key '{0}' is used by more than one {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor EmptyComponentUnion = new(
        "ARN0006", "Component union has no component types", "The component field '{0}' allows no component types: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NotIndexable = new(
        "ARN0007", "Field kind can't be indexed", "'{0}' can't be [{1}]: {2}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidKey = new(
        "ARN0008", "Invalid key", "The key '{0}' isn't valid: keys start with a lowercase letter and contain only letters and digits",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedRoutePattern = new(
        "ARN0009", "Unsupported route pattern", "The route pattern of '{0}' isn't supported: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor WrongInterface = new(
        "ARN0011", "Content type has the wrong interface", "'{0}' is declared with [{1}] and must implement {2}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NoDefault = new(
        "ARN0012", "Field has no representable default",
        "The property '{0}' is optional but has no default the manifest can record: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ConstraintKind = new(
        "ARN0013", "Constraint doesn't apply to the field's kind", "[{0}] doesn't apply to '{1}', a {2} field",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidTitle = new(
        "ARN0014", "Invalid title field", "{0}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NoTitle = new(
        "ARN0037", "Type has no title field", "{0}",
        Model, DiagnosticSeverity.Info, true);

    public static readonly DiagnosticDescriptor InvalidWriteMode = new(
        "ARN0039", "Write mode doesn't apply", "[WriteMode] doesn't apply to '{0}': {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ReservedKey = new(
        "ARN0015", "Reserved field key", "The field key '{0}' on '{1}' is reserved: {2}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NotConstructible = new(
        "ARN0016", "Content type can't be constructed",
        "'{0}' needs an accessible parameterless constructor and init or set accessors on its fields",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidSite = new(
        "ARN0017", "Invalid site declaration", "The site '{0}' is invalid: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NoContentModel = new(
        "ARN0018", "No content model declared",
        "This assembly declares content types but no content model, so no manifest is written. Add 'public sealed partial class SiteModel : Aronia.IContentModel;'.",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor MultipleContentModels = new(
        "ARN0019", "More than one content model", "An assembly declares at most one content model; found '{0}' and '{1}'",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidReferenceTarget = new(
        "ARN0020", "Invalid reference target", "The reference field '{0}' has no valid target: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor LocalizationMisuse = new(
        "ARN0021", "Localization attribute doesn't apply", "[Localized]/[Invariant] on '{0}' doesn't apply: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidObject = new(
        "ARN0022", "Invalid plain object type", "The plain object type '{0}' can't be used as a field: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor JsonField = new(
        "ARN0023", "JsonElement field", "The field '{0}'{1} is a JsonElement: an escape hatch with no schema, validation or typed front-end shape. Prefer a plain record.",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor InvalidEnum = new(
        "ARN0024", "Invalid enum type", "The enum type '{0}' can't be used as a field: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidComputed = new(
        "ARN0025", "Invalid computed property", "The computed property '{0}' can't be used: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidTreeRule = new(
        "ARN0005", "Tree rule names a type that isn't a tree page", "The tree rule on '{0}' doesn't apply: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor LeafWithChildren = new(
        "ARN0010", "A leaf page declares children", "'{0}' is a [LeafPage] and also declares [ChildTypes<…>]",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor CollectionWithTreeRules = new(
        "ARN0010", "A collection declares tree rules", "'{0}' isn't a tree page (its route pattern doesn't use .Parent()), so it can't declare {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidSingleton = new(
        "ARN0026", "Invalid singleton", "'{0}' can't be a [Singleton]: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidVisibility = new(
        "ARN0036", "Invalid visibility", "{0}: {1}",
        Model, DiagnosticSeverity.Error, true);

    /// <summary>A warning: what is published and has a value stays right, so a model a site already runs may be meant this way.</summary>
    public static readonly DiagnosticDescriptor RetiredNeeded = new(
        "ARN0040", "A retired field or type is still needed", "'{0}' is [Retired], so nobody can {1}, but {2}",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor InvalidStartingContent = new(
        "ARN0042", "Invalid starting content", "The starting content of '{0}' is invalid: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidContentModelInclude = new(
        "ARN0043", "Invalid content model include", "[ContentModel(Include = typeof({0}))] doesn't work: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ContentPackageError = new(
        "ARN0044", "Content package error", "'{0}' in assembly '{1}': {2}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DefaultAttributeMisuse = new(
        "ARN0045", "Default attribute doesn't fit the field", "[Default] doesn't fit the field '{0}': {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MatchedMisuse = new(
        "ARN0046", "Matched attribute doesn't apply", "[Matched] on '{0}' doesn't apply: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MatchedInvariantOutsideList = new(
        "ARN0047", "An invariant item field is outside a matched list", "[Invariant] on '{0}' does nothing outside a matched list: {1}",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor InvalidContentPackageSetting = new(
        "ARN0048", "Invalid content package setting", "{0} doesn't apply: {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor LabelsNotPacked = new(
        "ARN0049", "Content package labels aren't packed",
        "Content package '{0}' ships label files, but the project doesn't set AroniaContentPackage=true, so they won't be packed: add <AroniaContentPackage>true</AroniaContentPackage> to the package's project",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor HiddenFieldRule = new(
        "ARN0050", "A new field drops a base field's rule",
        "The field '{0}' hides '{1}.{2}', which has the attribute [{3}], but doesn't repeat it: repeat [{3}], or add ARN0050 to NoWarn in the model project if losing it is meant",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor HiddenField = new(
        "ARN0051", "A derived declaration hides a base field",
        "'{0}' hides or overrides the field '{1}' from a base type, but isn't a field itself: a field must be a public property with a getter and an init or set accessor",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ConstructorAssignment = new(
        "ARN0052", "A constructor assigns a stored field",
        "A constructor of '{0}' assigns the stored field '{1}.{2}', which the manifest doesn't record: give the field an initializer matching what a new instance holds, or add ARN0052 to NoWarn in the model project if a constructor value is meant",
        Model, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor TargetLanguageMisuse = new(
        "ARN0053", "Target language mark doesn't apply",
        "[RequiresTargetLanguage] doesn't apply to '{0}': {1}",
        Model, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MissingHandler = new(
        "ARN0101", "Operation has no handler", "The operation '{0}' ({1}) has no IOperationHandler implementation",
        Catalog, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateHandler = new(
        "ARN0102", "Operation has more than one handler", "The operation type '{0}' has more than one handler",
        Catalog, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateOperation = new(
        "ARN0103", "Two operations share a name", "The operation name '{0}' is used more than once",
        Catalog, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor NotAnOperation = new(
        "ARN0104", "Operation doesn't implement IOperation<TResult>", "'{0}' has [Operation] but doesn't implement IOperation<TResult>",
        Catalog, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UndeclaredAccess = new(
        "ARN0105", "Operation doesn't name its effect and scope", "The operation '{0}' doesn't name its {1}: set {2} on [Operation] (Scope = Scopes.None where whoever is signed in may run it)",
        Catalog, DiagnosticSeverity.Error, true);
}

/// <summary>A diagnostic captured in a pipeline model, with a location that compares by value.</summary>
internal sealed record DiagnosticInfo(DiagnosticDescriptor Descriptor, LocationInfo? Location, EquatableArray<string> Arguments)
{
    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, Location? location, params string[] arguments) =>
        new(descriptor, LocationInfo.From(location), arguments.ToEquatableArray());

    public Diagnostic ToDiagnostic() =>
        Diagnostic.Create(Descriptor, Location?.ToLocation(), Arguments.Items.Select(a => (object)a).ToArray());
}

internal sealed record LocationInfo(string FilePath, TextSpan Span, LinePositionSpan LineSpan)
{
    public static LocationInfo? From(Location? location) =>
        location is null || location.SourceTree is null
            ? null
            : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);

    public Location ToLocation() => Location.Create(FilePath, Span, LineSpan);
}
