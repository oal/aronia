using System.Text.Json.Nodes;

namespace Aronia.PropertyTests;

/// <summary>
/// The in-memory model of a form's matched inputs for the matched-list property suite. It states the rules of
/// docs/spec/03-content-model.md#components and docs/adr/0043 on its own: each language (en and nb) keeps its own list,
/// a change's added, removed, reordered items and invariant values (name, option and choice values) carry to the other
/// language; texts (labels, option and choice texts, and the separate summary) stay per language. A command returns the
/// typed reason Aronia must refuse it with, or null, and whether it changed nothing and which other language it changed.
/// </summary>
internal sealed record OptionModel(string Key, string? Value, string? Text);

internal sealed record ChoiceModel(string Key, string? Value, string? Text);

internal sealed class InputModel
{
    public required string Key { get; init; }

    public string? Label { get; set; }

    public string? Name { get; set; }

    public List<OptionModel> Options { get; set; } = [];

    public List<ChoiceModel> Choices { get; set; } = [];

    public InputModel Clone() => new()
    {
        Key = Key,
        Label = Label,
        Name = Name,
        Options = [.. Options],
        Choices = [.. Choices],
    };
}

internal sealed class FieldsModel
{
    public string? Summary { get; set; }

    public List<InputModel> Inputs { get; set; } = [];

    public FieldsModel Clone() => new()
    {
        Summary = Summary,
        Inputs = [.. Inputs.Select(i => i.Clone())],
    };
}

internal abstract record MatchedCommand(int Actor, bool Changeset, int Locale)
{
    public abstract string Kind { get; }
}

internal enum PathTarget
{
    Summary,
    Label,
    Name,
    OptionValue,
    OptionText,
    ChoiceValue,
    ChoiceText,
}

/// <summary>A field patch at a path: set (or unset) a summary, an item's label or invariant name, or a nested option's or choice's value (invariant) or text.</summary>
internal sealed record PathWrite(int Actor, bool Changeset, int Locale, PathTarget Target, string ItemKey, string? SubKey, string? Value, bool Unset) : MatchedCommand(Actor, Changeset, Locale)
{
    public override string Kind => $"set-{Target}{(Unset ? "-unset" : "")}";
}

internal sealed record InsertInput(int Actor, bool Changeset, int Locale, string Key, string? Label, string? Name) : MatchedCommand(Actor, Changeset, Locale)
{
    public override string Kind => "insert-input";
}

internal sealed record RemoveInput(int Actor, bool Changeset, int Locale, string Key) : MatchedCommand(Actor, Changeset, Locale)
{
    public override string Kind => "remove-input";
}

internal sealed record MoveInput(int Actor, bool Changeset, int Locale, string Key, string? Before) : MatchedCommand(Actor, Changeset, Locale)
{
    public override string Kind => "move-input";
}

/// <summary>An insert, move or remove in an item's nested options or choices list (Choices picks the plain-object list).</summary>
internal sealed record NestedOp(int Actor, bool Changeset, int Locale, string ItemKey, bool Choices, string Op, string ChildKey, string? InvariantValue, string? Text,
    string? Before) : MatchedCommand(Actor, Changeset, Locale)
{
    public override string Kind => $"{Op}-{(Choices ? "choice" : "option")}";
}

internal sealed record WholeItem(string Key, string? Label, string? Name);

/// <summary>A whole-list set of the matched inputs, with labels in the writing language and invariant names.</summary>
internal sealed record SetWhole(int Actor, bool Changeset, int Locale, IReadOnlyList<WholeItem> Items) : MatchedCommand(Actor, Changeset, Locale)
{
    public override string Kind => "set-whole";
}

internal sealed class MatchedModel
{
    public static readonly string[] Locales = ["en", "nb"];

    public FieldsModel[] Published { get; } = [Initial(0), Initial(1)];

    public FieldsModel?[] Shared { get; } = new FieldsModel?[2];

    public FieldsModel?[] Changeset { get; } = new FieldsModel?[2];

    private static FieldsModel Initial(int locale)
    {
        var suffix = locale == 0 ? "en" : "nb";
        return new FieldsModel
        {
            Summary = $"Start {suffix}",
            Inputs =
            [
                new InputModel
                {
                    Key = "a",
                    Label = $"A {suffix}",
                    Name = "name-a",
                    Options = [new OptionModel("o1", "value-a", $"Option {suffix}")],
                    Choices = [new ChoiceModel("c1", "choice-a", $"Choice {suffix}")],
                },
            ],
        };
    }

    public FieldsModel View(bool changeset, int locale) =>
        (changeset ? Changeset[locale] : Shared[locale])?.Clone() ?? Published[locale].Clone();

    public static bool Same(FieldsModel a, FieldsModel b) => Canon(FieldsJson(a)) == Canon(FieldsJson(b));

    public void Execute(MatchedCommand command, out string? reason, out bool unchanged, out IReadOnlyList<string> otherLocales)
    {
        reason = null;
        unchanged = false;
        otherLocales = [];
        var writer = command.Locale;
        var other = 1 - writer;
        var before = View(command.Changeset, writer);
        var after = before.Clone();
        reason = Apply(after, command);
        if (reason is not null)
        {
            return;
        }
        if (Same(before, after))
        {
            unchanged = true;
            return;
        }
        var otherBefore = View(command.Changeset, other);
        var otherAfter = otherBefore.Clone();
        otherAfter.Inputs = CarryInputs(before.Inputs, after.Inputs, otherBefore.Inputs);
        Store(command.Changeset, writer, after);
        if (!Same(otherBefore, otherAfter))
        {
            Store(command.Changeset, other, otherAfter);
            otherLocales = [Locales[other]];
        }
    }

    private void Store(bool changeset, int locale, FieldsModel after)
    {
        if (changeset)
        {
            Changeset[locale] = after;
        }
        else
        {
            Shared[locale] = Same(after, Published[locale]) ? null : after;
        }
    }

    private static string? Apply(FieldsModel fields, MatchedCommand command)
    {
        switch (command)
        {
            case PathWrite p:
            {
                if (p.Target == PathTarget.Summary)
                {
                    fields.Summary = p.Unset ? null : p.Value;
                    return null;
                }
                var input = fields.Inputs.FirstOrDefault(i => i.Key == p.ItemKey);
                if (input is null)
                {
                    return "badPath";
                }
                switch (p.Target)
                {
                    case PathTarget.Label:
                        input.Label = p.Unset ? null : p.Value;
                        return null;
                    case PathTarget.Name:
                        input.Name = p.Unset ? null : p.Value;
                        return null;
                    case PathTarget.OptionValue or PathTarget.OptionText:
                    {
                        var index = input.Options.FindIndex(o => o.Key == p.SubKey);
                        if (index < 0)
                        {
                            return "badPath";
                        }
                        var option = input.Options[index];
                        input.Options[index] = p.Target == PathTarget.OptionValue
                            ? option with { Value = p.Unset ? null : p.Value }
                            : option with { Text = p.Unset ? null : p.Value };
                        return null;
                    }
                    case PathTarget.ChoiceValue or PathTarget.ChoiceText:
                    {
                        var index = input.Choices.FindIndex(c => c.Key == p.SubKey);
                        if (index < 0)
                        {
                            return "badPath";
                        }
                        var choice = input.Choices[index];
                        input.Choices[index] = p.Target == PathTarget.ChoiceValue
                            ? choice with { Value = p.Unset ? null : p.Value }
                            : choice with { Text = p.Unset ? null : p.Value };
                        return null;
                    }
                    default:
                        return "badPath";
                }
            }
            case InsertInput insert:
                if (fields.Inputs.Any(i => i.Key == insert.Key))
                {
                    return "badInput";
                }
                if (AllKeys(fields).Contains(insert.Key))
                {
                    return "fieldInvalid";
                }
                fields.Inputs.Add(new InputModel { Key = insert.Key, Label = insert.Label, Name = insert.Name });
                return null;
            case RemoveInput remove:
            {
                var index = fields.Inputs.FindIndex(i => i.Key == remove.Key);
                if (index < 0)
                {
                    return "component";
                }
                fields.Inputs.RemoveAt(index);
                return null;
            }
            case MoveInput move:
            {
                var index = fields.Inputs.FindIndex(i => i.Key == move.Key);
                if (index < 0 || (move.Before is not null && (move.Before == move.Key || !fields.Inputs.Any(i => i.Key == move.Before))))
                {
                    return "component";
                }
                var item = fields.Inputs[index];
                fields.Inputs.RemoveAt(index);
                if (move.Before is { } before)
                {
                    fields.Inputs.Insert(fields.Inputs.FindIndex(i => i.Key == before), item);
                }
                else
                {
                    fields.Inputs.Add(item);
                }
                return null;
            }
            case NestedOp op:
            {
                var input = fields.Inputs.FirstOrDefault(i => i.Key == op.ItemKey);
                if (input is null)
                {
                    return "component";
                }
                if (op.Choices)
                {
                    switch (op.Op)
                    {
                        case "insert":
                            if (input.Choices.Any(c => c.Key == op.ChildKey))
                            {
                                return "badInput";
                            }
                            if (AllKeys(fields).Contains(op.ChildKey))
                            {
                                return "fieldInvalid";
                            }
                            input.Choices.Add(new ChoiceModel(op.ChildKey, op.InvariantValue, op.Text));
                            return null;
                        case "remove":
                        {
                            var index = input.Choices.FindIndex(c => c.Key == op.ChildKey);
                            if (index < 0)
                            {
                                return "component";
                            }
                            input.Choices.RemoveAt(index);
                            return null;
                        }
                        default:
                        {
                            var index = input.Choices.FindIndex(c => c.Key == op.ChildKey);
                            if (index < 0 || (op.Before is not null && (op.Before == op.ChildKey || !input.Choices.Any(c => c.Key == op.Before))))
                            {
                                return "component";
                            }
                            var moved = input.Choices[index];
                            input.Choices.RemoveAt(index);
                            if (op.Before is { } before)
                            {
                                input.Choices.Insert(input.Choices.FindIndex(c => c.Key == before), moved);
                            }
                            else
                            {
                                input.Choices.Add(moved);
                            }
                            return null;
                        }
                    }
                }
                else
                {
                    switch (op.Op)
                    {
                        case "insert":
                            if (input.Options.Any(o => o.Key == op.ChildKey))
                            {
                                return "badInput";
                            }
                            if (AllKeys(fields).Contains(op.ChildKey))
                            {
                                return "fieldInvalid";
                            }
                            input.Options.Add(new OptionModel(op.ChildKey, op.InvariantValue, op.Text));
                            return null;
                        case "remove":
                        {
                            var index = input.Options.FindIndex(o => o.Key == op.ChildKey);
                            if (index < 0)
                            {
                                return "component";
                            }
                            input.Options.RemoveAt(index);
                            return null;
                        }
                        default:
                        {
                            var index = input.Options.FindIndex(o => o.Key == op.ChildKey);
                            if (index < 0 || (op.Before is not null && (op.Before == op.ChildKey || !input.Options.Any(o => o.Key == op.Before))))
                            {
                                return "component";
                            }
                            var moved = input.Options[index];
                            input.Options.RemoveAt(index);
                            if (op.Before is { } before)
                            {
                                input.Options.Insert(input.Options.FindIndex(o => o.Key == before), moved);
                            }
                            else
                            {
                                input.Options.Add(moved);
                            }
                            return null;
                        }
                    }
                }
            }
            case SetWhole whole:
            {
                if (whole.Items.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != whole.Items.Count)
                {
                    return "fieldInvalid";
                }
                fields.Inputs = [.. whole.Items.Select(i => new InputModel { Key = i.Key, Label = i.Label, Name = i.Name })];
                return null;
            }
            default:
                return "badInput";
        }
    }

    /// <summary>The other language's inputs after carrying this write's difference: by key, added, removed, reordered, invariant values copied; texts stay theirs.</summary>
    public static List<InputModel> CarryInputs(List<InputModel> before, List<InputModel> after, List<InputModel> other)
    {
        var beforeByKey = before.ToDictionary(i => i.Key, StringComparer.Ordinal);
        var otherByKey = other.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var result = new List<InputModel>();
        foreach (var item in after)
        {
            if (beforeByKey.TryGetValue(item.Key, out var prior) && otherByKey.TryGetValue(item.Key, out var theirs))
            {
                result.Add(new InputModel
                {
                    Key = item.Key,
                    Label = theirs.Label,
                    Name = item.Name,
                    Options = CarryOptions(prior.Options, item.Options, theirs.Options),
                    Choices = CarryChoices(prior.Choices, item.Choices, theirs.Choices),
                });
            }
            else
            {
                result.Add(new InputModel
                {
                    Key = item.Key,
                    Label = null,
                    Name = item.Name,
                    Options = [.. item.Options.Select(o => new OptionModel(o.Key, o.Value, null))],
                    Choices = [.. item.Choices.Select(c => new ChoiceModel(c.Key, c.Value, null))],
                });
            }
        }
        return result;
    }

    private static List<OptionModel> CarryOptions(List<OptionModel> before, List<OptionModel> after, List<OptionModel> other)
    {
        var beforeKeys = before.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        var otherByKey = other.GroupBy(o => o.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Text, StringComparer.Ordinal);
        var result = new List<OptionModel>();
        foreach (var item in after)
        {
            result.Add(new OptionModel(item.Key, item.Value, beforeKeys.Contains(item.Key) && otherByKey.TryGetValue(item.Key, out var text) ? text : null));
        }
        return result;
    }

    private static List<ChoiceModel> CarryChoices(List<ChoiceModel> before, List<ChoiceModel> after, List<ChoiceModel> other)
    {
        var beforeKeys = before.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var otherByKey = other.GroupBy(c => c.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Text, StringComparer.Ordinal);
        var result = new List<ChoiceModel>();
        foreach (var item in after)
        {
            result.Add(new ChoiceModel(item.Key, item.Value, beforeKeys.Contains(item.Key) && otherByKey.TryGetValue(item.Key, out var text) ? text : null));
        }
        return result;
    }

    private static HashSet<string> AllKeys(FieldsModel fields) =>
    [
        .. fields.Inputs.Select(i => i.Key)
            .Concat(fields.Inputs.SelectMany(i => i.Options.Select(o => o.Key)))
            .Concat(fields.Inputs.SelectMany(i => i.Choices.Select(c => c.Key))),
    ];

    public static JsonObject FieldsJson(FieldsModel fields) => new()
    {
        ["summary"] = fields.Summary,
        ["inputs"] = new JsonArray([.. fields.Inputs.Select(i => (JsonNode?)InputJson(i))]),
    };

    public static JsonObject InputJson(InputModel item) => new()
    {
        ["key"] = item.Key,
        ["type"] = "formInput",
        ["sys"] = new JsonObject { ["ref"] = null },
        ["fields"] = new JsonObject
        {
            ["label"] = item.Label,
            ["name"] = item.Name,
            ["options"] = new JsonArray([.. item.Options.Select(o => (JsonNode?)new JsonObject
            {
                ["key"] = o.Key,
                ["type"] = "formOption",
                ["sys"] = new JsonObject { ["ref"] = null },
                ["fields"] = new JsonObject { ["value"] = o.Value, ["text"] = o.Text },
            })]),
            ["choices"] = new JsonArray([.. item.Choices.Select(c => (JsonNode?)new JsonObject
            {
                ["key"] = c.Key,
                ["fields"] = new JsonObject { ["value"] = c.Value, ["text"] = c.Text },
            })]),
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = null,
        },
    };

    public static string Canon(JsonNode? node) => node switch
    {
        JsonObject obj => "{" + string.Join(",", obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{JsonValue.Create(p.Key)!.ToJsonString()}:{Canon(p.Value)}")) + "}",
        JsonArray array => "[" + string.Join(",", array.Select(Canon)) + "]",
        _ => node?.ToJsonString() ?? "null",
    };
}
