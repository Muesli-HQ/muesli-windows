using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class NumberField : NumberBox
{
    public NumberField()
    {
        Width = 96;
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact;
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("InputBox") is TextBox input) input.TextAlignment = TextAlignment.Right;
    }
}
