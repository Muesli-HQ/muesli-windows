using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Themes;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>Formatting commands keep notes as portable Markdown, including existing whitespace.</summary>
public sealed class NotesFormattingBar : UserControl
{
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    public static readonly DependencyProperty EditorProperty = DependencyProperty.Register(nameof(Editor), typeof(MarkdownNotesEditor),
        typeof(NotesFormattingBar), new PropertyMetadata(null, EditorChanged));
    public MarkdownNotesEditor? Editor { get => (MarkdownNotesEditor?)GetValue(EditorProperty); set => SetValue(EditorProperty, value); }

    public NotesFormattingBar()
    {
        Content = _buttons;
        HorizontalAlignment = HorizontalAlignment.Left;
        Loaded += (_, _) => PaintIcons();
        ActualThemeChanged += (_, _) => PaintIcons();
        // macOS compactFormattingToolbar: Heading, Bold, Bullet, Checkbox. Italic stays on Ctrl+I.
        Add("Heading", "\uE8D2", "# ");
        var bold = Add("Bold", "\uE8DD", "**", VirtualKey.B);
        AddShortcut(bold, VirtualKey.I, "_");
        Add("Bullets", "\uE8FD", "- ");
        Add("Checklist", "\uE73A", "- [ ] ");
    }

    private Button Add(string label, string glyph, string marker, VirtualKey? key = null)
    {
        // macOS markdownToolbarButton: 34x30, surfacePrimary fill, hairline border, 13pt secondary icon.
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"],
            Content = new FontIcon { Glyph = glyph, FontSize = 13 },
            Width = 34, Height = 30, MinWidth = 34, MinHeight = 30, Padding = new Thickness(0),
        };
        AutomationProperties.SetAutomationId(button, $"NotesFormat{label}");
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) => Format(marker);
        if (key is { } shortcut) AddShortcut(button, shortcut, marker);
        _buttons.Children.Add(button);
        return button;
    }

    private void PaintIcons()
    {
        var foreground = ThemeBrushes.Get("MuesliTextSecondaryBrush", ActualTheme);
        foreach (var button in _buttons.Children.OfType<Button>()) ((FontIcon)button.Content).Foreground = foreground;
    }

    private void AddShortcut(Button button, VirtualKey key, string marker)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
        accelerator.Invoked += (_, args) => { Format(marker); args.Handled = true; };
        button.KeyboardAccelerators.Add(accelerator);
    }

    private static void EditorChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var bar = (NotesFormattingBar)sender;
        bar.IsEnabled = bar.Editor?.IsEnabled == true;
        if (args.OldValue is MarkdownNotesEditor oldEditor) oldEditor.IsEnabledChanged -= bar.EditorEnabledChanged;
        if (args.NewValue is MarkdownNotesEditor newEditor) newEditor.IsEnabledChanged += bar.EditorEnabledChanged;
        foreach (var button in bar._buttons.Children.OfType<Button>())
            foreach (var accelerator in button.KeyboardAccelerators) accelerator.ScopeOwner = bar.Editor;
    }

    private void EditorEnabledChanged(object sender, DependencyPropertyChangedEventArgs args) => IsEnabled = Editor?.IsEnabled == true;

    private void Format(string marker)
    {
        if (Editor is not { IsEnabled: true } editor || editor.IsReadOnly) return;
        editor.Format(marker);
    }
}
