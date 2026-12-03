using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Tests;

// F-260 number formats, F-261 conditional colouring, F-528/F-529 table display (03-12-26).
public sealed class WikiDatabaseDisplayOptionsTests
{
    [Theory]
    [InlineData(1234.5, "number", "1234.5")]
    [InlineData(1234.5, "commas", "1,234.5")]
    [InlineData(12.5, "percent", "12.5%")]
    [InlineData(1234.5, "dollar", "$1,234.50")]
    [InlineData(-3, "euro", "-€3.00")]
    [InlineData(99.99, "pound", "£99.99")]
    [InlineData(1500.4, "yen", "¥1,500")]
    public void NumberFormats_ShouldNotDependOnTheCulture(double value, string format, string expected) =>
        WikiNumberFormats.Format((decimal)value, format).Should().Be(expected);

    [Fact]
    public void DisplayText_ShouldUseTheNumberFormat_AndConfigShouldRoundTripIt()
    {
        var config = WikiDatabasePropertyConfig.Serialize(WikiDatabasePropertyConfiguration.Empty with { NumberFormat = WikiNumberFormats.Dollar });
        WikiDatabasePropertyConfig.Parse(config).NumberFormat.Should().Be(WikiNumberFormats.Dollar);
        var property = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Price", Type = WikiDatabasePropertyTypes.Number, ConfigJson = config };
        var values = new JsonObject { [property.Id.ToString()] = 42m };
        WikiPropertyValues.GetDisplayText(property, values, DateTimeOffset.UtcNow, null, "grant", null).Should().Be("$42.00");
    }

    [Fact]
    public void RowColor_ShouldTakeTheFirstMatchingRule_AndSkipBrokenOnes()
    {
        var status = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Done", Type = WikiDatabasePropertyTypes.Checkbox, ConfigJson = "{}" };
        var points = new WikiDatabaseProperty { Id = Guid.NewGuid(), Name = "Points", Type = WikiDatabasePropertyTypes.Number, ConfigJson = "{}" };
        WikiDatabaseRow Row(bool done, decimal value) => new()
        {
            WikiDatabaseId = Guid.NewGuid(), CreatedBy = "grant",
            PropertyValuesJson = new JsonObject { [status.Id.ToString()] = done, [points.Id.ToString()] = value }.ToJsonString()
        };
        IReadOnlyList<WikiDatabaseColorRule> rules =
        [
            new(new WikiDatabaseFilter(Guid.NewGuid().ToString(), "equals", "x"), "red"),
            new(new WikiDatabaseFilter(points.Id.ToString(), "greaterThan", "5"), "not-a-colour"),
            new(new WikiDatabaseFilter(status.Id.ToString(), "isChecked", ""), "green"),
            new(new WikiDatabaseFilter(points.Id.ToString(), "greaterThan", "5"), "orange")
        ];
        var properties = new[] { status, points };
        WikiDatabaseViewLogic.RowColor(Row(true, 9), properties, rules).Should().Be("green");
        WikiDatabaseViewLogic.RowColor(Row(false, 9), properties, rules).Should().Be("orange");
        WikiDatabaseViewLogic.RowColor(Row(false, 1), properties, rules).Should().BeNull();
        WikiDatabaseViewLogic.RowColor(Row(true, 1), properties, null).Should().BeNull();
    }

    [Fact]
    public void ViewConfig_ShouldKeepNewOptions_AndReadOldConfigsWithoutThem()
    {
        var old = WikiDatabaseViewConfigJson.Parse("""{"filters":[],"sorts":[],"groupByPropertyId":null}""");
        old.HideGridlines.Should().BeFalse();
        old.ColorRules.Should().BeNull();
        var config = WikiDatabaseViewConfig.Empty with { HideGridlines = true, HideNewRowButton = true, ColorRules = [new(new WikiDatabaseFilter("p", "equals", "v"), "blue")] };
        var back = WikiDatabaseViewConfigJson.Parse(WikiDatabaseViewConfigJson.Serialize(config));
        back.HideNewRowButton.Should().BeTrue();
        back.ColorRules!.Single().Color.Should().Be("blue");
    }
}
