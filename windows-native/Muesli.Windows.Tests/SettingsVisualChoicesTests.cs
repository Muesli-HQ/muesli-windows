using System.Text.RegularExpressions;
using System.Xml.Linq;
using Muesli.Windows.Core.Services;

namespace Muesli.Windows.Tests;

/// <summary>The inline accent swatches and indicator style cards, and the number fields' event order.</summary>
public sealed class SettingsVisualChoicesTests
{
    private static string Source(params string[] path) =>
        File.ReadAllText(TestRepositoryLayout.Combine(["windows-native", "Muesli.Windows.WinUI", .. path]));

    [Theory]
    [InlineData(700, 7, 7)]
    [InlineData(580, 7, 7)]   // exactly seven 76-wide swatches and six gaps
    [InlineData(579, 7, 6)]
    [InlineData(300, 7, 3)]
    [InlineData(50, 7, 1)]
    [InlineData(0, 7, 1)]
    [InlineData(double.NaN, 7, 1)]
    [InlineData(double.PositiveInfinity, 7, 7)]
    [InlineData(2000, 2, 2)]
    [InlineData(2000, 0, 1)]
    public void Choices_wrap_into_as_many_equal_columns_as_fit(double width, int count, int columns) =>
        Assert.Equal(columns, ChoiceGridLayout.Columns(width, minItemWidth: 76, spacing: 8, count));

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(6, 1, 0)]
    [InlineData(0, -1, 6)]
    [InlineData(3, -1, 2)]
    public void Arrow_keys_follow_reading_order_and_wrap_around(int from, int step, int expected) =>
        Assert.Equal(expected, ChoiceGridLayout.Step(from, step, count: 7));

    [Fact]
    public void Seven_named_swatches_show_the_colours_that_are_saved_in_the_same_order()
    {
        var palette = Regex.Matches(
                Regex.Match(Source("ViewModels", "SettingsPageViewModel.cs"), @"RecordingColors =\s*\[(.*?)\];", RegexOptions.Singleline).Groups[1].Value,
                "\\(\"([0-9a-f]{6})\", \"(\\w+)\"\\)")
            .Select(match => (Name: match.Groups[2].Value, Hex: match.Groups[1].Value)).ToList();
        var swatches = Choices("AccentColorPicker").Select(choice => (
            Name: Attribute(choice, "AutomationProperties.Name"),
            Label: Attribute(choice.Descendants().Single(element => element.Name.LocalName == "TextBlock"), "Text"),
            Fill: choice.Descendants().Single(element => element.Name.LocalName == "Ellipse").Attribute("Fill")?.Value)).ToList();

        Assert.Equal(7, palette.Count);
        Assert.Equal(palette.Select(color => color.Name), swatches.Select(swatch => swatch.Name));
        Assert.Equal(palette.Select(color => color.Name), swatches.Select(swatch => swatch.Label));
        // The default accent is the theme's own, so it has no single colour to show.
        Assert.Null(swatches[0].Fill);
        Assert.Equal(palette.Skip(1).Select(color => "#" + color.Hex.ToUpperInvariant()), swatches.Skip(1).Select(swatch => swatch.Fill));
    }

    [Fact]
    public void The_indicator_styles_are_classic_and_minimal_previews_in_saved_order()
    {
        var styles = Choices("IndicatorStylePicker");

        // Index 1 is saved as Minimal. Windows has no notch, so there is no third style.
        Assert.Equal(["Classic", "Minimal"], styles.Select(style => Attribute(style, "AutomationProperties.Name")));
        Assert.Equal([null, "True"], styles.Select(style =>
            style.Descendants().Single(element => element.Name.LocalName == "IndicatorPreview").Attribute("IsMinimal")?.Value));
        Assert.DoesNotContain("notch", Source("Pages", "SettingsPage.xaml"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// ValueChanged is raised before a two-way binding updates the view model, so a handler that
    /// read the view model saved the previous delay.
    /// </summary>
    [Theory]
    [InlineData("SettingsPage", "HotkeyThreshold_ValueChanged", "HotkeyTriggerThresholdMs")]
    [InlineData("ShortcutsPage", "HoldThreshold_ValueChanged", "HoldThresholdMs")]
    public void The_activation_delay_is_saved_from_the_number_fields_own_new_value(string page, string handler, string property)
    {
        var box = XDocument.Parse(Source("Pages", page + ".xaml")).Descendants()
            .Single(element => element.Attribute("ValueChanged")?.Value == handler);
        var code = Source("Pages", page + ".xaml.cs");
        var body = code[code.IndexOf("void " + handler, StringComparison.Ordinal)..];

        Assert.Equal($"{{x:Bind ViewModel.{property}, Mode=OneWay}}", box.Attribute("Value")?.Value);
        Assert.Contains("(args.NewValue);", body[..body.IndexOf('}')], StringComparison.Ordinal);
    }

    private static List<XElement> Choices(string automationId) =>
        XDocument.Parse(Source("Pages", "SettingsPage.xaml")).Descendants()
            .Single(element => element.Attribute("AutomationProperties.AutomationId")?.Value == automationId)
            .Elements().Where(element => element.Name.LocalName == "RadioButton").ToList();

    private static string Attribute(XElement element, string name) => element.Attribute(name)?.Value ?? "";
}
