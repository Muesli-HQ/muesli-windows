using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace Muesli.Windows.WinUI.Themes;

internal static class MuesliIcons
{
    public static PathIcon Create(string dataKey) => new()
    {
        Width = 16,
        Height = 16,
        Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), Application.Current.Resources[dataKey])
    };
}
