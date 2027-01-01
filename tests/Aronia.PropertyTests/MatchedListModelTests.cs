namespace Aronia.PropertyTests;

public sealed class MatchedListModelTests
{
    [Fact]
    public void Carry_places_an_item_only_the_other_language_has_before_the_next_item_both_have()
    {
        var before = new List<InputModel> { new() { Key = "a" } };
        var after = new List<InputModel> { new() { Key = "d" }, new() { Key = "a" }, new() { Key = "c" } };
        var other = new List<InputModel> { new() { Key = "b" }, new() { Key = "c" }, new() { Key = "e" } };
        Assert.Equal(["d", "a", "b", "c", "e"], MatchedModel.CarryInputs(before, after, other).Select(i => i.Key));
    }

    [Fact]
    public void Carry_places_nested_options_and_choices_before_the_next_item_both_have()
    {
        var before = new List<InputModel>
        {
            new()
            {
                Key = "a",
                Options = [new("o1", "v", "O") { Options = [new OptionModel("n1", "v", "N")] }],
                Choices = [new ChoiceModel("c1", "v", "C")],
            },
        };
        var after = new List<InputModel>
        {
            new()
            {
                Key = "a",
                Options =
                [
                    new("od", "v", "D"),
                    new("o1", "v", "O") { Options = [new OptionModel("nd", "v", "D"), new OptionModel("n1", "v", "N"), new OptionModel("nc", "v", "C")] },
                    new("oc", "v", "C"),
                ],
                Choices = [new ChoiceModel("xd", "v", "D"), new ChoiceModel("c1", "v", "C"), new ChoiceModel("xc", "v", "C")],
            },
        };
        var other = new List<InputModel>
        {
            new()
            {
                Key = "a",
                Options =
                [
                    new("ob", "v", "B"),
                    new("o1", "v", "O") { Options = [new OptionModel("nb", "v", "B"), new OptionModel("nc", "v", "C")] },
                    new("oc", "v", "C"),
                    new("oe", "v", "E"),
                ],
                Choices = [new ChoiceModel("xb", "v", "B"), new ChoiceModel("xc", "v", "C"), new ChoiceModel("xe", "v", "E")],
            },
        };
        var result = MatchedModel.CarryInputs(before, after, other).Single();
        Assert.Equal(["od", "ob", "o1", "oc", "oe"], result.Options.Select(o => o.Key));
        Assert.Equal(["nd", "n1", "nb", "nc"], result.Options[2].Options.Select(o => o.Key));
        Assert.Equal(["xd", "c1", "xb", "xc", "xe"], result.Choices.Select(c => c.Key));
    }

    [Fact]
    public void Carry_places_leading_and_several_leftovers_together_in_order()
    {
        var before = new List<InputModel>
        {
            new()
            {
                Key = "a",
                Options = [new("o1", "v", "O")],
                Choices = [new ChoiceModel("c1", "v", "C")],
            },
        };
        var after = new List<InputModel>
        {
            new() { Key = "d" },
            new()
            {
                Key = "a",
                Options = [new("od", "v", "D"), new("o1", "v", "O"), new("oc", "v", "C")],
                Choices = [new ChoiceModel("xd", "v", "D"), new ChoiceModel("c1", "v", "C"), new ChoiceModel("xc", "v", "C")],
            },
            new() { Key = "c" },
        };
        var other = new List<InputModel>
        {
            new() { Key = "p" },
            new() { Key = "q" },
            new() { Key = "d" },
            new()
            {
                Key = "a",
                Options = [new("op", "v", "P"), new("oq", "v", "Q"), new("od", "v", "D"), new("o1", "v", "O"), new("ob1", "v", "B1"), new("ob2", "v", "B2"), new("oc", "v", "C")],
                Choices = [new ChoiceModel("xp", "v", "P"), new ChoiceModel("xq", "v", "Q"), new ChoiceModel("xd", "v", "D"), new ChoiceModel("c1", "v", "C"),
                    new ChoiceModel("xb1", "v", "B1"), new ChoiceModel("xb2", "v", "B2"), new ChoiceModel("xc", "v", "C")],
            },
            new() { Key = "b1" },
            new() { Key = "b2" },
            new() { Key = "c" },
        };
        var result = MatchedModel.CarryInputs(before, after, other);
        Assert.Equal(["p", "q", "d", "a", "b1", "b2", "c"], result.Select(i => i.Key));
        var input = result.Single(i => i.Key == "a");
        Assert.Equal(["op", "oq", "od", "o1", "ob1", "ob2", "oc"], input.Options.Select(o => o.Key));
        Assert.Equal(["xp", "xq", "xd", "c1", "xb1", "xb2", "xc"], input.Choices.Select(c => c.Key));
    }
}
