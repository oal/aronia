using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Core.Tests;

public class FieldDecimalTests
{
    [Theory]
    [InlineData("1.50", "Ok")]
    [InlineData("15e-1", "Ok")]
    [InlineData("1e-40", "TooPrecise")]
    [InlineData("1e-2147483648", "TooPrecise")]
    [InlineData("1.5e-999999999999999999", "TooPrecise")]
    [InlineData("0e-999999999999999999", "Ok")]
    [InlineData("1e999999999999999999", "Invalid")]
    public void A_number_is_read_whatever_its_exponent(string json, string expected) =>
        Assert.Equal(expected, FieldDecimal.TryParse(JsonNode.Parse(json)!, out _).ToString());
}
