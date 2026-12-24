using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingChatView
{
    private sealed class HoverActions
    {
        private readonly Border _slot;
        private string? _signature;
        private bool _pointerInside;
        private bool _focusInside;
        private bool _menuOpen;

        public HoverActions(FrameworkElement message, HorizontalAlignment side)
        {
            _slot = new Border { HorizontalAlignment = side, Opacity = 0 };
            Host = new Grid
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Children = { new StackPanel { Spacing = 2, Children = { message, _slot } } }
            };
            Host.PointerEntered += (_, _) => Update(ref _pointerInside, true);
            Host.PointerExited += (_, args) =>
            {
                if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch) Update(ref _pointerInside, false);
            };
            _slot.GotFocus += (_, args) => Update(ref _focusInside, args.OriginalSource is Control { FocusState: FocusState.Keyboard });
            _slot.LostFocus += (_, _) => Update(ref _focusInside, false);
        }

        public Grid Host { get; }

        public void Set(string? signature, Func<HoverActions, UIElement?> build)
        {
            if (_signature == signature) return;
            _signature = signature;
            _slot.Child = signature is null ? null : build(this);
            _slot.Visibility = Show(_slot.Child is not null);
        }

        public void KeepVisibleWhileOpen(FlyoutBase menu)
        {
            menu.Opened += (_, _) => Update(ref _menuOpen, true);
            menu.Closed += (_, _) => Update(ref _menuOpen, false);
        }

        private void Update(ref bool state, bool value)
        {
            state = value;
            _slot.Opacity = _pointerInside || _focusInside || _menuOpen ? 1 : 0;
        }
    }
}
