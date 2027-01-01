namespace Aronia;

/// <summary>
/// Declares a routable content type (a page). The key is the type's persistent identifier in storage, the API and
/// the manifest. It must survive refactoring, so it is a string, not the C# name.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PageAttribute(string key) : Attribute
{
    public string Key { get; } = key;

    /// <summary>The plural GraphQL names its listing with (<c>people</c> for <c>person</c>); default: an English plural of the key.</summary>
    public string? Plural { get; set; }
}

/// <summary>Declares a content type that is not routable. Every page is also an entry; this declares one that isn't.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EntryAttribute(string key) : Attribute
{
    public string Key { get; } = key;

    /// <summary>The plural GraphQL names its listing with (<c>people</c> for <c>person</c>); default: an English plural of the key.</summary>
    public string? Plural { get; set; }
}

/// <summary>Marks the text field whose value is an entry's display title (<c>sys.title</c>).</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class TitleAttribute : Attribute;

/// <summary>
/// The maximum length of a text value, enforced when a publish is validated (a draft only warns). On an operation's input it is the
/// schema's <c>maxLength</c>, and a longer text is refused.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class MaxLengthAttribute(int length) : Attribute
{
    public int Length { get; } = length;
}

/// <summary>The minimum length of a text value, enforced when a publish is validated (a draft only warns).</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class MinLengthAttribute(int length) : Attribute
{
    public int Length { get; } = length;
}

/// <summary>The inclusive range of a number value, enforced when a publish is validated (a draft only warns).</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class RangeAttribute(double minimum, double maximum) : Attribute
{
    public double Minimum { get; } = minimum;
    public double Maximum { get; } = maximum;
}

/// <summary>
/// Declares a component type: a structured fragment embedded in an entry's fields. With <see cref="Standalone"/> it
/// may also exist as its own (shared) entry that component lists reference.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ComponentAttribute(string key) : Attribute
{
    public string Key { get; } = key;

    /// <summary>The component type may also exist as a shared entry, referenced from component lists.</summary>
    public bool Standalone { get; set; }

    /// <summary>The plural GraphQL names its listing with (<c>people</c> for <c>person</c>); default: an English plural of the key.</summary>
    public string? Plural { get; set; }
}

/// <summary>
/// Declares an asset type: an entry whose content is a file plus its metadata. The type implements
/// <see cref="IImage"/>, <see cref="IVideo"/>, <see cref="IAudio"/> or <see cref="IFile"/>. The built-in
/// <see cref="Assets.Image"/>, <see cref="Assets.Video"/>, <see cref="Assets.Audio"/> and <see cref="Assets.File"/>
/// cover the common case.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AssetAttribute(string key) : Attribute
{
    public string Key { get; } = key;

    /// <summary>The plural GraphQL names its listing with (<c>people</c> for <c>person</c>); default: an English plural of the key.</summary>
    public string? Plural { get; set; }
}

/// <summary>
/// On a content type: its fields are localized (one value per locale) unless marked <see cref="InvariantAttribute"/>.
/// On a field: the field is localized whatever the type's default.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = false)]
public sealed class LocalizedAttribute : Attribute;

/// <summary>
/// On a field of an embedded component type or a plain object in a list: the value is an item field, the same in every
/// language of its matched list and carried like a move. Outside a matched list it does nothing and the build warns.
/// On a type's own field: the field has one value shared by all locales, on a type whose fields are localized by default.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class InvariantAttribute : Attribute;

/// <summary>
/// On a localized <c>Components&lt;T&gt;</c> field: its items are a matched list, kept the same in every language an
/// entry has, each with its own texts (docs/spec/03-content-model.md#components). Nested component lists and lists of
/// plain objects inside a matched item are matched too; components inside rich text are not.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class MatchedAttribute : Attribute;

/// <summary>
/// On a <c>Ref&lt;T&gt;</c> or <c>Refs&lt;T&gt;</c> field: when the entry is published, every target must have a variant
/// in each language the entry will be live in. The variant needn't be live, and a fallback language doesn't count. A target
/// whose type has no localized fields passes, and an empty reference passes. The mark is separate from <c>required</c>.
/// Recorded in the manifest as <c>requiresTargetLanguage: true</c>; the build refuses it on a field that isn't a reference
/// or list of references (ARN0053). Adding or removing it changes no stored values.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class RequiresTargetLanguageAttribute : Attribute;

/// <summary>
/// The maximum number of items in a list field (references or components), enforced when a publish is validated. On an operation's
/// input it is the schema's <c>maxItems</c> (an object's <c>maxProperties</c>), and a longer list is refused.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class MaxItemsAttribute(int count) : Attribute
{
    public int Count { get; } = count;
}

/// <summary>
/// A regular expression a text value must match, enforced when a publish is validated. <c>$</c> is the end of the text, not
/// also before a final newline as in .NET; in multiline mode (<c>(?m)</c>) it is the end of a line, as in .NET.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class PatternAttribute(string pattern) : Attribute
{
    public string Pattern { get; } = pattern;
}

/// <summary>
/// The value is unique per site, type and locale among live entries, enforced when a publish is validated (under the
/// publish lock, so two publishes can't both take a value).
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class UniqueAttribute : Attribute;

/// <summary>An explicit union of component types for a component field, when the types share no interface.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AllowComponentsAttribute<T1> : Attribute where T1 : IComponent;

/// <inheritdoc cref="AllowComponentsAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AllowComponentsAttribute<T1, T2> : Attribute where T1 : IComponent where T2 : IComponent;

/// <inheritdoc cref="AllowComponentsAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AllowComponentsAttribute<T1, T2, T3> : Attribute where T1 : IComponent where T2 : IComponent where T3 : IComponent;

/// <inheritdoc cref="AllowComponentsAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AllowComponentsAttribute<T1, T2, T3, T4> : Attribute
    where T1 : IComponent where T2 : IComponent where T3 : IComponent where T4 : IComponent;

/// <inheritdoc cref="AllowComponentsAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AllowComponentsAttribute<T1, T2, T3, T4, T5> : Attribute
    where T1 : IComponent where T2 : IComponent where T3 : IComponent where T4 : IComponent where T5 : IComponent;

/// <inheritdoc cref="AllowComponentsAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class AllowComponentsAttribute<T1, T2, T3, T4, T5, T6> : Attribute
    where T1 : IComponent where T2 : IComponent where T3 : IComponent where T4 : IComponent where T5 : IComponent where T6 : IComponent;

/// <summary>
/// A fallback chain for one of a site's locales: where entries read by id, in a listing or as a singleton fall back to when
/// they aren't live in the locale (<c>[Fallback("nb-NO", "nb", "en")]</c>). Without one, a locale falls back to the
/// site's default locale.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class FallbackAttribute(string locale, params string[] chain) : Attribute
{
    public string Locale { get; } = locale;
    public string[] Chain { get; } = chain;
}

/// <summary>
/// Declares a site: its id and its locales. The first locale is the default. Host names come from configuration,
/// never from code.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SiteAttribute(string id, params string[] locales) : Attribute
{
    public string Id { get; } = id;
    public string[] Locales { get; } = locales;

    /// <summary>How a locale shows in a URL. <see cref="UrlStrategy.Default"/> picks
    /// <see cref="UrlStrategy.SingleLocale"/> for one locale and <see cref="UrlStrategy.LocalePrefix"/> otherwise.</summary>
    public UrlStrategy UrlStrategy { get; set; } = UrlStrategy.Default;

    /// <summary>
    /// What a path in a locale where a page isn't live does when it is live in a fallback locale: nothing
    /// (<see cref="FallbackRouting.None"/>, the default), a redirect, or serving the fallback with a canonical link.
    /// </summary>
    public FallbackRouting FallbackRouting { get; set; } = FallbackRouting.None;

    /// <summary>
    /// Field fallback: a live variant's empty optional localized field shows the fallback locale's value when read.
    /// Declared in the manifest; applied by Query API reads (M4).
    /// </summary>
    public bool FieldFallback { get; set; }
}

/// <summary>
/// A named image preset, declared on the model class (<c>[ImagePreset("card", Width = 640, Height = 360)] public sealed
/// partial class SiteModel : IContentModel;</c>). Presets appear in the manifest, are requested in <c>select</c> on an
/// asset field (<c>hero:card</c>) and are always unsigned (docs/spec/07-frontend.md#images): the URL names the preset,
/// rendered in its first format (the others with <c>&amp;fmt=</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ImagePresetAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    /// <summary>The width in pixels (0 for none).</summary>
    public int Width { get; set; }

    /// <summary>The height in pixels (0 for none).</summary>
    public int Height { get; set; }

    public ImageFit Fit { get; set; } = ImageFit.Cover;

    /// <summary>The formats it is rendered in, the first by default (WebP, then JPEG when none are named).</summary>
    public ImageFormat[]? Formats { get; set; }
}

/// <summary>An image transform's output format.</summary>
public enum ImageFormat
{
    Webp,
    Jpeg,
    Png,

    /// <summary>AVIF (M10-A): encoded within a CPU budget, WebP when the budget is full while it is generated in the background.</summary>
    Avif,
}

/// <summary>How an image fills a preset's box.</summary>
public enum ImageFit
{
    Cover,
    Contain,
    Fill,
    Inside,
}

/// <summary>How a site routes a page in a locale where it isn't live but a locale of the fallback chain is.</summary>
public enum FallbackRouting
{
    /// <summary>No route: a 404. Links and alternates use the fallback locale's URL.</summary>
    None = 0,

    /// <summary>A 302 to the fallback locale's URL.</summary>
    Redirect = 1,

    /// <summary>The fallback content at the locale's path, with <c>rel=canonical</c> to the fallback locale's URL.</summary>
    Canonical = 2,
}

/// <summary>
/// Exactly one entry of the type per site (site settings, a footer). With <see cref="Key"/>, one per site and value
/// of that field (a menu per menu key). Singletons belong to a site and can't be deleted.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SingletonAttribute : Attribute
{
    /// <summary>The key of an invariant required text field whose value names the singleton within its site; set when it is created.</summary>
    public string? Key { get; set; }
}

/// <summary>How a site's locale appears in its URLs.</summary>
public enum UrlStrategy
{
    /// <summary>Single locale for one-locale sites, locale prefix otherwise.</summary>
    Default = 0,

    /// <summary>One locale and no prefix: <c>/news/hello</c>.</summary>
    SingleLocale = 1,

    /// <summary>Every path starts with the locale: <c>/en/news/hello</c>.</summary>
    LocalePrefix = 2,

    /// <summary>Every path but the default locale's starts with the locale: <c>/news/hello</c> and <c>/nb/nyheter/hei</c>.</summary>
    LocalePrefixExceptDefault = 3,

    /// <summary>
    /// Each locale on its own host, no locale in the path: <c>https://www.example.com/news/hello</c> and
    /// <c>https://www.example.no/nyheter/hei</c>. The hosts are each locale's origin in configuration
    /// (<c>Aronia:Sites:{site}:Locales:{locale}:Origin</c>); a path alone doesn't say its locale, so reads by path name it.
    /// </summary>
    HostPerLocale = 4,
}

/// <summary>
/// The tree pages that may be children of this page (<c>[ChildTypes&lt;LandingPage, NewsPage&gt;]</c>). A marker
/// interface expands to every page type implementing it. Without tree rules, any page may be a child.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ChildTypesAttribute<T1> : Attribute where T1 : IPage;

/// <inheritdoc cref="ChildTypesAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ChildTypesAttribute<T1, T2> : Attribute where T1 : IPage where T2 : IPage;

/// <inheritdoc cref="ChildTypesAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ChildTypesAttribute<T1, T2, T3> : Attribute where T1 : IPage where T2 : IPage where T3 : IPage;

/// <inheritdoc cref="ChildTypesAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ChildTypesAttribute<T1, T2, T3, T4> : Attribute where T1 : IPage where T2 : IPage where T3 : IPage where T4 : IPage;

/// <summary>
/// The tree pages this page may be a child of (<c>[ParentTypes&lt;NewsPage&gt;]</c>). A marker interface expands to
/// every page type implementing it.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ParentTypesAttribute<T1> : Attribute where T1 : IPage;

/// <inheritdoc cref="ParentTypesAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ParentTypesAttribute<T1, T2> : Attribute where T1 : IPage where T2 : IPage;

/// <inheritdoc cref="ParentTypesAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ParentTypesAttribute<T1, T2, T3> : Attribute where T1 : IPage where T2 : IPage where T3 : IPage;

/// <inheritdoc cref="ParentTypesAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ParentTypesAttribute<T1, T2, T3, T4> : Attribute where T1 : IPage where T2 : IPage where T3 : IPage where T4 : IPage;

/// <summary>A page that takes no tree children.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LeafPageAttribute : Attribute;

/// <summary>The sites entries of this type may belong to (<c>[AllowedIn&lt;MainSite&gt;]</c>). Without it, every site.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class AllowedInAttribute<T1> : Attribute where T1 : ISite;

/// <summary>
/// On the class that implements <see cref="IContentModel"/>: which of the model's sites allow a package's type
/// (<c>[AllowedIn(typeof(SurveyForm), typeof(MainSite))]</c>). Without it, every site allows the type. A component
/// type belongs to the entry that holds it and can't be limited to sites; leave it out with
/// <see cref="ContentModelAttribute.Except"/> instead.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class AllowedInAttribute(Type type, params Type[] sites) : Attribute
{
    /// <summary>The package type whose entries are limited to the sites.</summary>
    public Type Type { get; } = type;

    /// <summary>The model's sites that allow the type; name at least one.</summary>
    public Type[] Sites { get; } = sites;
}

/// <inheritdoc cref="AllowedInAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class AllowedInAttribute<T1, T2> : Attribute where T1 : ISite where T2 : ISite;

/// <inheritdoc cref="AllowedInAttribute{T1}"/>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class AllowedInAttribute<T1, T2, T3> : Attribute where T1 : ISite where T2 : ISite where T3 : ISite;

/// <summary>
/// A get-only property computed from the entry's fields when it is published, and returned (and typed) with them:
/// <c>[Computed] public int ReadingMinutes => Body.WordCount() / 220;</c>. It is read-only on every surface. A computed
/// value is stored and returned like an ordinary field, and has rules of its own: the ones of the fields it is computed from don't
/// follow it. Give it <see cref="VisibilityAttribute"/>, <see cref="PersonalDataAttribute"/> or
/// <see cref="RequiresPermissionAttribute{TPermission}"/> itself (the build warns, ARN0041, of a getter that reads a field with one of the
/// first two and lacks it). With a <see cref="VisibilityAttribute"/> the property is <c>partial</c> and a private method computes it:
/// <c>[Computed, Visibility("members")] public partial string? Teaser { get; }</c> with <c>private string? ComputeTeaser() => …;</c>. The
/// generator writes the getter, which gives nothing on an instance read for someone the rule doesn't admit.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class ComputedAttribute : Attribute;

/// <summary>
/// An enum member's key, when its camelCase name isn't the one to store and send (<c>[EnumKey("csharp")] CSharp</c>, not
/// <c>cSharp</c>). Like every key it must survive refactoring; renaming it later needs <see cref="RenamedFromAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class EnumKeyAttribute(string key) : Attribute
{
    public string Key { get; } = key;
}

/// <summary>
/// The persistent key something had before it was renamed: a field, a type, or an enum member. Keys must survive
/// refactoring, so a rename names the old key.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Field, Inherited = false, AllowMultiple = true)]
public sealed class RenamedFromAttribute(string key) : Attribute
{
    public string Key { get; } = key;
}

/// <summary>
/// The field (or content type) is retired: its data stays and it is still served, read-only and deprecated, until it
/// is pruned (by removing the property or type once consumers have moved off it). A schema plan records the retirement
/// as a consumer-safe <c>retire</c> step; removing a retired member is a destructive <c>prune</c> step. A route pattern that uses
/// the field, or a singleton whose key it is, still needs a value nobody can set any more, and a pattern that needs an entry of the
/// type one nobody can create (ARN0040): change the pattern first.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class, Inherited = false)]
public sealed class RetiredAttribute : Attribute;

/// <summary>
/// Queries may filter on the field: the schema plan creates an expression index on the read model for it, named after
/// the manifest field, while the plan is applied. A text or slug with a value index holds at most 2 048 bytes (UTF-8): publishing refuses a longer one.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class FilterableAttribute : Attribute;

/// <summary>
/// Queries may sort on the field: the schema plan creates an expression index for it, like <see cref="FilterableAttribute"/>.
/// A sortable text field is sorted by a stored language key, indexed by its bounded key rather than its value.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class SortableAttribute : Attribute;

/// <summary>A full-text weight: <see cref="A"/> ranks highest (the title is always <see cref="A"/>), <see cref="D"/> lowest.</summary>
public enum SearchWeight
{
    A,
    B,
    C,
    D,
}

/// <summary>
/// The field is part of the entry's full-text search document, with a weight (docs/spec/10-platform.md#search). Text,
/// slug, rich-text, reference and reference-list fields can be searchable, on an entry type's own fields or inside its
/// embedded components and plain objects (at any depth, in rich text too; a shared component's fields are its own entry's).
/// A searchable reference indexes the published title of what it refers to, in the referrer's locale fallback chain,
/// only when every reader of the referrer can read the target; an asset's title is never indexed. The entry's title is
/// always indexed with weight A.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class SearchableAttribute(SearchWeight weight = SearchWeight.B) : Attribute
{
    public SearchWeight Weight { get; } = weight;
}

/// <summary>
/// The field holds personal data (a person's email address, phone number or name): <c>aronia sync pull --scrub</c> replaces
/// its values when content is copied into another environment (docs/spec/11-dx-testing.md#environment-sync). Recorded in
/// the manifest; on an entry type's own fields (not inside a component or plain object). An optional field is scrubbed to
/// null (its default when it can't be null, an empty list for a list), a required text field to <c>scrubbed-{8 hex}</c>,
/// or to <see cref="Placeholder"/> when one is declared. The build refuses a field scrubbing would leave unpublishable
/// (ARN0029): a required field of another kind, or one whose constraints the placeholder doesn't meet. The value is withheld from the
/// admin's assistant and never sent to an embedding provider, though full-text search may have it. On a <see cref="ComputedAttribute"/>
/// property too, without a placeholder (it is computed again from the scrubbed fields).
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class PersonalDataAttribute : Attribute
{
    /// <summary>
    /// What scrubbing puts in a text or slug field's place, such as <c>"user-{hash}@example.invalid"</c>: <c>{hash}</c>
    /// becomes 8 hex characters, the same for the same entry and field (a [Unique] field needs it). Checked against the
    /// field's constraints when the model builds.
    /// </summary>
    public string? Placeholder { get; set; }
}

/// <summary>Editing the field needs this permission (a type implementing <see cref="IPermission"/>). Recorded in the manifest; enforced with authorization. A webhook whose reader lacks it gets documents without the field; that is all it does on a computed value, which nobody edits. It hides nothing from a site's readers: that is <see cref="VisibilityAttribute"/>.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class RequiresPermissionAttribute<TPermission> : Attribute where TPermission : IPermission;

/// <summary>
/// The rich-text nodes and marks a field allows (<c>[RichText(Allow = RichTextFeatures.Paragraph | RichTextFeatures.Bold)]</c>).
/// Without it, a field allows every node and mark. Text, list items and table rows and cells come with their parents;
/// embedded components are allowed by the field's component types.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class RichTextAttribute : Attribute
{
    public RichTextFeatures Allow { get; set; } = RichTextFeatures.All;
}

/// <summary>Rich-text nodes and marks, for <see cref="RichTextAttribute.Allow"/>.</summary>
[Flags]
public enum RichTextFeatures : long
{
    None = 0,
    Paragraph = 1 << 0,
    Heading = 1 << 1,
    BulletList = 1 << 2,
    OrderedList = 1 << 3,
    Blockquote = 1 << 4,
    CodeBlock = 1 << 5,
    Table = 1 << 6,
    HorizontalRule = 1 << 7,
    HardBreak = 1 << 8,
    Bold = 1 << 9,
    Italic = 1 << 10,
    Underline = 1 << 11,
    Strike = 1 << 12,
    Code = 1 << 13,
    Subscript = 1 << 14,
    Superscript = 1 << 15,
    Link = 1 << 16,

    /// <summary>Both kinds of list.</summary>
    Lists = BulletList | OrderedList,

    /// <summary>Paragraphs, bold, italic and links: a short formatted text.</summary>
    Basic = Paragraph | Bold | Italic | Link,

    All = (1 << 17) - 1,
}

/// <summary>
/// Labels for the admin (docs/spec/04-schema.md#editor-and-query-metadata): on a content, component or asset type
/// (<see cref="Name"/> and <see cref="Description"/>), on a field (all five, <see cref="Placeholder"/> included), on a <c>[Computed]</c> property (all but <see cref="Placeholder"/>), and on an enum member (<see cref="Name"/>).
/// The text is the default (English by convention); <c>Labels.{language}.resx</c> files in the model project translate it.
/// They are recorded in the manifest and change no storage.
/// </summary>
/// <remarks>
/// <c>System.ComponentModel.DataAnnotations</c> has an attribute of the same name, as it has <c>MaxLength</c> and
/// <c>Range</c>: a model file that imports both namespaces names Aronia' with an alias
/// (<c>using DisplayAttribute = Aronia.DisplayAttribute;</c>). The generator reads only Aronia' own.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Field, Inherited = false)]
public sealed class DisplayAttribute : Attribute
{
    public DisplayAttribute()
    {
    }

    /// <summary>A label: <c>[Display("Heading")]</c> is <c>[Display(Name = "Heading")]</c>.</summary>
    public DisplayAttribute(string name) => Name = name;

    /// <summary>The label the admin shows instead of the key.</summary>
    public string? Name { get; set; }

    /// <summary>Help text shown with the type or field.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// A hint the admin shows in an empty field (<c>"Say it in a sentence"</c>), translated like <see cref="Description"/>.
    /// Fields only: a computed property, a type, an enum member or a site takes none.
    /// </summary>
    public string? Placeholder { get; set; }

    /// <summary>The section of the form the field is in, named (and labelled) by this text. Groups are ordered by their first field.</summary>
    public string? Group { get; set; }

    /// <summary>Where the field comes in the form: fields with an order come by it, then the rest in declaration order.</summary>
    public int Order { get; set; }
}

/// <summary>The admin's forms don't show the field or <c>[Computed]</c> property (the API still reads it, and writes a field).</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class HiddenAttribute : Attribute;

/// <summary>
/// The admin shows the field read-only (the API still writes it). Not <c>System.ComponentModel.ReadOnlyAttribute</c>,
/// which the generator doesn't read.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class ReadOnlyAttribute : Attribute;

/// <summary>
/// Whether the field's values carry stega marks in the admin's preview (docs/spec/07-frontend.md#stega): text, rich
/// text and lists of text do by default; <c>[Stega(false)]</c> turns it off for text a front end compares or computes
/// with. On a field that is never marked it is ARN0033.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class StegaAttribute(bool enabled) : Attribute
{
    /// <summary>Whether the field is marked (only <c>false</c> changes anything).</summary>
    public bool Enabled { get; } = enabled;
}

/// <summary>
/// The admin's entry editor opens the type in write mode (docs/spec/13-admin.md#write-mode): the entry laid out as one
/// document from its fields' order, every field without a <see cref="DisplayAttribute.Group"/> a place in the flow and every
/// grouped field a chip under the title. Entry and page types only, with at least one ungrouped text, rich-text or
/// component-list field to write in (ARN0039). It changes no storage and no API.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class WriteModeAttribute : Attribute;

/// <summary>A text field the admin edits in a textarea rather than a one-line input.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class MultiLineAttribute : Attribute;

/// <summary>
/// Names a custom editor for the admin (docs/spec/04-schema.md#editor-and-query-metadata): <c>{extension}/{editor}</c>,
/// such as <c>"opening-hours/week"</c>. The admin uses the extension's editor when it has it, and its built-in editor
/// otherwise. It changes no storage, validation, API, GraphQL schema, generated type or schema plan.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class EditorAttribute(string key) : Attribute
{
    /// <summary>The editor's key: <c>{extension}/{editor}</c>.</summary>
    public string Key { get; } = key;
}

/// <summary>
/// What a text field (or each text in a list) holds: <see cref="TextFormats.Email"/>, <see cref="TextFormats.Url"/> or
/// <see cref="TextFormats.Color"/>. The admin picks its input by it; a value that doesn't have the format is a warning
/// on a draft write and refused when a publish is validated.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class FormatAttribute(string format) : Attribute
{
    public string Format { get; } = format;
}

/// <summary>The formats <see cref="FormatAttribute"/> takes.</summary>
public static class TextFormats
{
    /// <summary>An email address: one <c>@</c>, text on both sides, a dot in the domain, no spaces.</summary>
    public const string Email = "email";

    /// <summary>An absolute <c>https</c> or <c>http</c> URL.</summary>
    public const string Url = "url";

    /// <summary>A colour as <c>#rgb</c> or <c>#rrggbb</c> (hexadecimal).</summary>
    public const string Color = "color";
}

/// <summary>
/// A visibility group: a named set of site visitors that an entry's visibility, a type's minimum and read tokens can
/// name (docs/spec/04-schema.md#visibility-groups-m20). Declared once per model assembly
/// (<c>[assembly: VisibilityGroup("members")]</c>). A name starts with a lowercase ASCII letter and holds ASCII letters,
/// digits and hyphens; <c>public</c>, <c>signedIn</c> and <c>nobody</c> are reserved. Its label comes from <see cref="Label"/> and the
/// <c>Labels.*.resx</c> files (key <c>visibility:{name}</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, Inherited = false, AllowMultiple = true)]
public sealed class VisibilityGroupAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    /// <summary>The group's label in the admin (English, or the model's default language).</summary>
    public string? Label { get; set; }

    /// <summary>What the group is for, shown beside its label.</summary>
    public string? Description { get; set; }

    /// <summary>Earlier names of the group: a schema plan rewrites stored visibility and read tokens under the new name.</summary>
    public string[]? RenamedFrom { get; set; }
}

/// <summary>
/// On an entry type: the least restricted visibility its entries can have (<c>[Visibility("members")]</c>; an entry
/// narrows it, never widens it). On an entry type's own field (M20-B): who reads the field on the Query API; a reader it
/// doesn't admit gets the entry without the field (left out, never null), and the field is never indexed for search.
/// <see cref="Visibility.Nobody"/> keeps a field for authoring only. Names are <see cref="Visibility.SignedIn"/> or
/// declared visibility groups, any of which admits a reader (docs/spec/09-security.md#visibility-m20). On a
/// <see cref="ComputedAttribute"/> property as on a field: it doesn't take the rule from the fields it is computed from, and the
/// property is <c>partial</c>, so that a C# instance (a template's <c>Entry</c>) keeps the rule too.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = false)]
public sealed class VisibilityAttribute(params string[] names) : Attribute
{
    public IReadOnlyList<string> Names { get; } = names;
}

/// <summary>The visibilities that aren't groups.</summary>
public static class Visibility
{
    /// <summary>Everyone, signed in or not (the default).</summary>
    public const string Public = "public";

    /// <summary>Any signed-in visitor, whatever their groups.</summary>
    public const string SignedIn = "signedIn";

    /// <summary>On a field: no reader on the Query API (a preview's included); the field is for authoring only.</summary>
    public const string Nobody = "nobody";
}

/// <summary>
/// On the class that implements <see cref="IContentModel"/>: the package assemblies whose content types the model
/// includes (<c>[ContentModel(Include = typeof(IFormInput))]</c>), one attribute for each package's type. A package
/// assembly is one that declares <see cref="ContentPackageAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ContentModelAttribute : Attribute
{
    public ContentModelAttribute()
    {
    }

    public ContentModelAttribute(Type include) => Include = include;

    /// <summary>Any public type of the package's assembly: its assembly is read for content types from its metadata.</summary>
    public Type? Include { get; set; }

    /// <summary>
    /// Component types of the included package to leave out of the model, such as one the site replaces with its own
    /// (<c>Except = [typeof(EmailInput)]</c>). Only component types can be left out, and not one a field names directly.
    /// </summary>
    public Type[]? Except { get; set; }
}

/// <summary>
/// On a package assembly (<c>[assembly: ContentPackage("form")]</c>): it brings content types to sites that name it,
/// and declares the prefix its type keys start with (<c>form</c> or a key such as <c>formEmailInput</c>). The package's
/// own build checks what a compiled assembly can express and writes no manifest.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, Inherited = false)]
public sealed class ContentPackageAttribute(string prefix) : Attribute
{
    /// <summary>The prefix its type keys start with, a key itself or followed by an uppercase letter.</summary>
    public string Prefix { get; } = prefix;
}

/// <summary>
/// A default value other than the one a compiled assembly can read from an initializer (empty, zero, <c>false</c> or
/// the enum member whose value is 0), such as <c>[Default(true)]</c>. The generator reads it for a package's types and
/// a site's own. A package's initializer must agree with it. A list takes its items as several values or an array.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class DefaultAttribute : Attribute
{
    public DefaultAttribute(bool value) => Value = value;

    public DefaultAttribute(int value) => Value = value;

    public DefaultAttribute(long value) => Value = value;

    public DefaultAttribute(double value) => Value = value;

    public DefaultAttribute(string value) => Value = value;

    public DefaultAttribute(object value) => Value = value;

    public DefaultAttribute(params string[] values) => Value = values;

    public DefaultAttribute(params int[] values) => Value = values;

    public DefaultAttribute(params long[] values) => Value = values;

    public DefaultAttribute(params double[] values) => Value = values;

    public DefaultAttribute(params bool[] values) => Value = values;

    public DefaultAttribute(params object[] values) => Value = values;

    /// <summary>The default as declared: a scalar constant, or an array of them for a list.</summary>
    public object Value { get; }
}
