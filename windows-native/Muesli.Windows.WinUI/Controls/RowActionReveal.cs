using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Muesli.Windows.WinUI.Controls;

internal sealed class RowActionReveal
{
    private readonly FrameworkElement _row;
    private readonly UIElement _actions;
    private SelectorItem? _container;
    private bool _hovered;
    private bool _pinned;

    public RowActionReveal(FrameworkElement row, UIElement actions)
    {
        _row = row;
        _actions = actions;
        row.Loaded += (_, _) => Attach();
        row.Unloaded += (_, _) =>
        {
            if (!row.IsLoaded) Detach();
        };
        Update();
    }

    public void Pin(bool pinned)
    {
        _pinned = pinned;
        Update();
    }

    private void Attach()
    {
        Detach();
        _container = Ancestors(_row).OfType<SelectorItem>().FirstOrDefault();
        if (_container is null) return;
        _container.PointerEntered += OnPointerEntered;
        _container.PointerExited += OnPointerExited;
        _container.PointerCanceled += OnPointerExited;
        _container.GotFocus += OnFocusChanged;
        _container.LostFocus += OnFocusChanged;
        Update();
    }

    private void Detach()
    {
        _hovered = false;
        if (_container is null) return;
        _container.PointerEntered -= OnPointerEntered;
        _container.PointerExited -= OnPointerExited;
        _container.PointerCanceled -= OnPointerExited;
        _container.GotFocus -= OnFocusChanged;
        _container.LostFocus -= OnFocusChanged;
        _container = null;
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e) => Hover(true);

    private void OnPointerExited(object sender, PointerRoutedEventArgs e) => Hover(false);

    private void OnFocusChanged(object sender, RoutedEventArgs e) => Update();

    private void Hover(bool hovered)
    {
        _hovered = hovered;
        Update();
    }

    private void Update()
    {
        var visible = _pinned || _hovered || HasKeyboardFocus();
        _actions.Opacity = visible ? 1 : 0;
        _actions.IsHitTestVisible = visible;
    }

    private bool HasKeyboardFocus() =>
        _container?.XamlRoot is { } root &&
        FocusManager.GetFocusedElement(root) is Control { FocusState: FocusState.Keyboard } focused &&
        (ReferenceEquals(focused, _container) || Ancestors(focused).Contains(_container));

    private static IEnumerable<DependencyObject> Ancestors(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            yield return parent;
    }
}
