using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Pages;

internal static class MeetingTemplateMenu
{
    private const string AutomaticTemplate = "Auto";
    private const string SelectedGlyph = "\uE73E";
    private const string ManageGlyph = "\uE932";

    public static void Fill(IList<MenuFlyoutItemBase> items, IEnumerable<string> names, string selected, bool isEnabled,
        Action<string> choose, Frame frame)
    {
        var templates = names.ToList();
        var customIcons = App.Library.LoadMeetingTemplates().ToLookup(template => template.Name, template => template.Icon, StringComparer.OrdinalIgnoreCase);

        items.Clear();
        AddTemplates(templates.Where(name => name == AutomaticTemplate));
        AddSection("Built-in Templates", templates.Where(name => name != AutomaticTemplate && MeetingSummaryService.IsBuiltInTemplate(name)));
        AddSection("Custom Templates", templates.Where(name => !MeetingSummaryService.IsBuiltInTemplate(name)));
        items.Add(new MenuFlyoutSeparator());
        var manage = new MenuFlyoutItem { Text = "Manage Templates…", Icon = new FontIcon { Glyph = ManageGlyph } };
        manage.Click += (_, _) => frame.Navigate(typeof(MeetingTemplatesPage));
        items.Add(manage);

        void AddSection(string heading, IEnumerable<string> section)
        {
            var before = items.Count;
            AddTemplates(section);
            if (items.Count == before) return;
            items.Insert(before, new MenuFlyoutItem { Text = heading, FontSize = 12, IsEnabled = false });
            items.Insert(before, new MenuFlyoutSeparator());
        }

        void AddTemplates(IEnumerable<string> section)
        {
            foreach (var name in section)
            {
                var isSelected = string.Equals(name, selected, StringComparison.OrdinalIgnoreCase);
                var icon = MeetingTemplateEditing.BuiltInIcon(name) ?? MeetingTemplateEditing.Icon(customIcons[name].FirstOrDefault());
                var item = new MenuFlyoutItem
                {
                    Text = name,
                    IsEnabled = isEnabled,
                    Icon = new FontIcon { Glyph = isSelected ? SelectedGlyph : icon.Glyph }
                };
                if (isSelected) AutomationProperties.SetName(item, $"{name}, selected");
                item.Click += (_, _) => choose(name);
                items.Add(item);
            }
        }
    }
}
