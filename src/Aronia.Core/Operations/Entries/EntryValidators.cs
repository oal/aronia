using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Serialization;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// One <see cref="IValidator{T}"/> a host registered with <c>cms.AddValidator&lt;TEntry, TValidator&gt;()</c>: its entry
/// type, its own type (resolved from the validation's DI scope when it runs), and the typed call into it.
/// </summary>
internal sealed record ValidatorRegistration(Type EntryType, Type ValidatorType)
{
    public required Func<IServiceProvider, object, ValidationContext, CancellationToken, IEnumerable<ValidationProblem>> Check { get; init; }

    public static ValidatorRegistration For<TEntry, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TValidator>()
        where TEntry : class
        where TValidator : class, IValidator<TEntry> =>
        new(typeof(TEntry), typeof(TValidator))
        {
            Check = (services, value, context, cancellationToken) => services.GetRequiredService<TValidator>().Validate((TEntry)value, context, cancellationToken),
        };
}

/// <summary>
/// The DI scope of one publish validation's checks, created only when a check actually runs and disposed at the end of
/// the validation (also when it throws).
/// </summary>
internal sealed class ValidationScope(IServiceScopeFactory? scopeFactory) : IAsyncDisposable
{
    private AsyncServiceScope? _scope;

    public IServiceProvider Services
    {
        get
        {
            if (_scope is null)
            {
                _scope = scopeFactory?.CreateAsyncScope()
                    ?? throw new InvalidOperationException("Aronia: the host has no DI scope for its publish checks.");
            }
            return _scope.Value.ServiceProvider;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_scope is { } scope)
        {
            _scope = null;
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Runs the publish checks (<see cref="IValidator{T}"/>) registered for a content type, in the publish's validation and at
/// no other place (docs/spec/04-schema.md#validation). For a type without a check there is only the dictionary lookup
/// and no typed reading. A check that throws becomes an internal problem, logged without the entry's values or the
/// exception's message.
/// </summary>
internal sealed partial class EntryValidators
{
    private const string EntryPointer = "/entry";
    private const int MaxProblemsPerCheck = 100;

    private static readonly string CheckFailed = ReasonRef.From(ValidationReason.CheckFailed).Reason;

    private sealed record EntryTypeCheck(IContentTypeInfo Info, ValidatorRegistration[] Registrations);

    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ILogger<EntryValidators> _logger;
    private readonly Dictionary<string, EntryTypeCheck> _byType;

    public static EntryValidators None { get; } = new(EmptyServices.Instance, NullLogger<EntryValidators>.Instance);

    public EntryValidators(IEnumerable<ValidatorRegistration> registrations, IServiceProvider services, ILogger<EntryValidators> logger, SchemaRegistry registry)
    {
        _scopeFactory = services.GetService<IServiceScopeFactory>();
        _logger = logger;
        _byType = Build(registrations, registry);
    }

    /// <summary>Checks at startup that every registered check is for an entry type of the model.</summary>
    internal static void CheckRegistrations(IEnumerable<ValidatorRegistration> registrations, SchemaRegistry registry) => _ = Build(registrations, registry);

    private static Dictionary<string, EntryTypeCheck> Build(IEnumerable<ValidatorRegistration> registrations, SchemaRegistry registry)
    {
        var types = registry.Model.Types.ToDictionary(t => t.Key, StringComparer.Ordinal);
        var byType = new Dictionary<string, List<ValidatorRegistration>>(StringComparer.Ordinal);
        foreach (var registration in registrations)
        {
            var matched = false;
            foreach (var (key, info) in types)
            {
                if (registry.Schema.FindType(key) is not { CanBeEntry: true } || !registration.EntryType.IsAssignableFrom(info.ClrType))
                {
                    continue;
                }
                matched = true;
                if (!byType.TryGetValue(key, out var list))
                {
                    byType[key] = list = [];
                }
                // The same validator class registered under two entry types it matches still runs once for a concrete type.
                if (list.Any(r => r.ValidatorType == registration.ValidatorType))
                {
                    continue;
                }
                list.Add(registration);
            }
            if (!matched)
            {
                throw new InvalidOperationException(
                    $"Aronia: the publish check '{registration.ValidatorType.Name}' is for '{registration.EntryType.Name}', which isn't an entry type of the content model.");
            }
        }
        return byType.ToDictionary(p => p.Key, p => new EntryTypeCheck(types[p.Key], p.Value.ToArray()), StringComparer.Ordinal);
    }

    private EntryValidators(IServiceProvider services, ILogger<EntryValidators> logger)
    {
        _scopeFactory = services.GetService<IServiceScopeFactory>();
        _logger = logger;
        _byType = new Dictionary<string, EntryTypeCheck>(StringComparer.Ordinal);
    }

    /// <summary>The scope holder of one validation; its scope is made when a check runs.</summary>
    public ValidationScope CreateScope() => new(_scopeFactory);

    /// <summary>
    /// Checks the entry's values in each language this publish makes live (once for a type without variants), after the
    /// core's checks have passed. Throws the entry's validation problem when a check reports problems, or an internal
    /// problem when a check throws; a cancelled operation's cancellation propagates.
    /// </summary>
    public void Validate(FutureState state, EntryOutcome outcome, ValidationScope scope, CancellationToken ct)
    {
        if (_byType.Count == 0)
        {
            return;
        }
        var plan = outcome.Plan;
        if (plan.Publish.Count == 0)
        {
            return;
        }
        var after = outcome.After;
        var type = after.Type;
        if (!_byType.TryGetValue(type.Key, out var check))
        {
            return;
        }
        var live = state.LiveKeys(after);
        if (live.Count == 0)
        {
            return;
        }
        var locales = new List<string?>();
        if (!type.HasVariants)
        {
            // The entry has one set of values, checked once with no language.
            if (!plan.Publish.Any(p => p.IsInvariant || live.Any(k => k.Locale == p.Locale)))
            {
                return;
            }
            locales.Add(null);
        }
        else if (plan.Publish.Any(p => p.IsInvariant))
        {
            // The invariant part is shared by every live language, so all of them get new values.
            foreach (var key in live)
            {
                if (!locales.Contains(key.Locale, StringComparer.Ordinal))
                {
                    locales.Add(key.Locale);
                }
            }
        }
        else
        {
            foreach (var part in plan.Publish)
            {
                if (!part.IsInvariant && live.Any(k => k.Locale == part.Locale) && !locales.Contains(part.Locale, StringComparer.Ordinal))
                {
                    locales.Add(part.Locale);
                }
            }
        }
        if (locales.Count == 0)
        {
            return;
        }

        var provider = scope.Services;
        var errors = new List<ProblemError>();
        ValidationProblem? singleProblem = null;
        var seen = new HashSet<(string Pointer, string Locale, string Message)>();
        foreach (var locale in locales)
        {
            ct.ThrowIfCancellationRequested();
            var valueLocale = locale ?? live[0].Locale;
            var fields = type.Upgrade(Publishing.PublishedValues(after, valueLocale));
            // The typed read sees the entry without retired fields and what is inside them: the core accepts such stored
            // values (they are served as they are), but the generated reader may not understand their shape.
            var readFields = (JsonObject)fields.DeepClone();
            StripRetired(type.Schema!, type, readFields);
            object value;
            try
            {
                using (FieldJson.Lenient(removedMembers: true))
                {
                    value = check.Info.FromFields(readFields);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogReadFailed(_logger, after.Entry.Id, type.Key, locale ?? "invariant", ex.GetType().Name);
                throw Internal(after.Entry.Id, "The entry's values couldn't be read for a publish check, so nothing was published.");
            }
            // A pointer may name a computed field too: the document carries its value beside the stored fields.
            var pointerFields = fields;
            if (type.Computed.Count > 0 && outcome.Computed is { } computed && computed.TryGetValue(new DocumentKey(after.Entry.SiteId, valueLocale), out var computedValues))
            {
                pointerFields = (JsonObject)fields.DeepClone();
                ComputedValues.Set(type, pointerFields, computedValues);
            }
            var errorLocale = type.HasVariants ? locale : null;
            var context = new ValidationContext(after.Entry.Id, errorLocale);
            foreach (var registration in check.Registrations)
            {
                var count = 0;
                ct.ThrowIfCancellationRequested();
                try
                {
                    foreach (var problem in registration.Check(provider, value, context, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (problem is null)
                        {
                            continue;
                        }
                        count++;
                        var pointer = InFields(pointerFields, problem.Pointer) ? problem.Pointer : EntryPointer;
                        var message = problem.Title.En;
                        var key = (pointer, errorLocale ?? "", message);
                        if (seen.Add(key))
                        {
                            errors.Add(new ProblemError(pointer, CheckFailed, message)
                            {
                                Entry = after.Entry.Id,
                                Locale = errorLocale,
                                Title = problem.Title,
                            });
                            if (errors.Count == 1)
                            {
                                singleProblem = problem;
                            }
                        }
                        if (count >= MaxProblemsPerCheck)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogThrew(_logger, registration.ValidatorType.Name, after.Entry.Id, type.Key, errorLocale ?? "invariant", ex.GetType().Name);
                    throw Internal(after.Entry.Id, "A publish check threw an error, so nothing was published.");
                }
            }
        }
        if (errors.Count == 0)
        {
            return;
        }
        var detail = errors.Count == 1 && singleProblem is not null ? singleProblem.Detail ?? singleProblem.Title.En : null;
        var hint = errors.Count == 1 && singleProblem is not null ? singleProblem.Hint : null;
        throw Fail.Validation(ValidationReason.CheckFailed, "The entry can't be published", detail, hint, errors);
    }

    /// <summary>
    /// Removes retired fields from a copy of <paramref name="values"/>, at every level: entry fields, components,
    /// component lists, plain objects, object lists and components inside rich text.
    /// </summary>
    private static void StripRetired(ContentSchema schema, IFieldSet set, JsonObject values)
    {
        foreach (var field in set.Fields)
        {
            if (!values.ContainsKey(field.Key))
            {
                continue;
            }
            if (field.Retired)
            {
                values.Remove(field.Key);
                continue;
            }
            if (values[field.Key] is { } value)
            {
                StripRetiredValue(schema, field, value);
            }
        }
    }

    private static void StripRetiredValue(ContentSchema schema, FieldSchema field, JsonNode value)
    {
        switch (field.Kind)
        {
            case FieldKind.Object when value is JsonObject obj && field.Object is { } objectSchema:
                StripRetired(schema, objectSchema, obj);
                break;
            case FieldKind.Objects when value is JsonArray objects && field.Object is { } itemSchema:
                foreach (var item in objects)
                {
                    if (item is JsonObject entry && entry["fields"] is JsonObject fields)
                    {
                        StripRetired(schema, itemSchema, fields);
                    }
                }
                break;
            case FieldKind.Component when value is JsonObject component:
                StripRetiredComponent(schema, component);
                break;
            case FieldKind.Components when value is JsonArray components:
                foreach (var item in components)
                {
                    if (item is JsonObject component)
                    {
                        StripRetiredComponent(schema, component);
                    }
                }
                break;
            case FieldKind.RichText when value is JsonObject doc && field.Components.Count > 0:
                foreach (var (attrs, _, _) in ValueWalker.RichTextComponents(doc, ""))
                {
                    StripRetiredComponent(schema, attrs);
                }
                break;
        }
    }

    private static void StripRetiredComponent(ContentSchema schema, JsonObject component)
    {
        var typeKey = component.ContainsKey("componentType") ? "componentType" : "type";
        if (component[typeKey] is JsonValue name && name.GetValueKind() == JsonValueKind.String &&
            schema.FindTypeOrAlias(name.GetValue<string>()) is { IsComponent: true } type &&
            component["fields"] is JsonObject fields)
        {
            StripRetired(schema, type, fields);
        }
    }

    private static ProblemException Internal(Guid entry, string detail) =>
        new(new Problem
        {
            Code = ProblemCode.Internal,
            Title = "The entry couldn't be checked",
            Detail = detail,
            Hint = "Check the host's log for the error, then publish again.",
        })
        {
            Entry = entry,
        };

    /// <summary>Whether <paramref name="pointer"/> addresses a value inside the entry's <paramref name="fields"/>, as a JSON Pointer.</summary>
    private static bool InFields(JsonObject fields, string? pointer)
    {
        if (string.IsNullOrEmpty(pointer) || !pointer.StartsWith("/fields/", StringComparison.Ordinal))
        {
            return false;
        }
        JsonNode? current = fields;
        var segments = pointer.Split('/');
        for (var i = 2; i < segments.Length; i++)
        {
            var segment = Unescape(segments[i]);
            if (segment is null)
            {
                return false;
            }
            switch (current)
            {
                case JsonObject obj:
                    if (!obj.TryGetPropertyValue(segment, out current))
                    {
                        return false;
                    }
                    break;
                case JsonArray array:
                    if ((segment.Length > 1 && segment[0] == '0') || !int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
                        || index >= array.Count)
                    {
                        return false;
                    }
                    current = array[index];
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>A JSON Pointer segment unescaped (<c>~1</c> is <c>/</c>, <c>~0</c> is <c>~</c>), or null for a broken escape.</summary>
    private static string? Unescape(string segment)
    {
        if (!segment.Contains('~'))
        {
            return segment;
        }
        var text = new StringBuilder(segment.Length);
        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] != '~')
            {
                text.Append(segment[i]);
                continue;
            }
            if (++i >= segment.Length)
            {
                return null;
            }
            if (segment[i] == '0')
            {
                text.Append('~');
            }
            else if (segment[i] == '1')
            {
                text.Append('/');
            }
            else
            {
                return null;
            }
        }
        return text.ToString();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Publish check {Validator} for entry {Entry} of type {Type} in {Locale} threw {Error}")]
    private static partial void LogThrew(ILogger logger, string validator, Guid entry, string type, string locale, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reading values for publish checks of entry {Entry} of type {Type} in {Locale} failed with {Error}")]
    private static partial void LogReadFailed(ILogger logger, Guid entry, string type, string locale, string error);

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();

        public object? GetService(Type serviceType) => null;
    }
}
