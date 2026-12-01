using System.Configuration;
using System.Data;
using System.Windows;
using System.Windows.Media;

namespace PlexMatchGenerator;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    public void ApplyTheme(string theme)
    {
        var dark = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase);
        Resources["AppBackgroundBrush"] = Brush(dark ? "#171A21" : "#F3F5F8");
        Resources["SurfaceBrush"] = Brush(dark ? "#222733" : "#FFFFFF");
        Resources["TextBrush"] = Brush(dark ? "#E8ECF4" : "#172033");
        Resources["MutedTextBrush"] = Brush(dark ? "#AAB4C4" : "#5F6B7A");
        Resources["InputBrush"] = Brush(dark ? "#191E28" : "#FFFFFF");
        Resources["BorderBrush"] = Brush(dark ? "#414B5D" : "#CCD3DE");
        Resources["AccentBrush"] = Brush(dark ? "#647CFF" : "#405FEA");
        Resources["SelectedRowBrush"] = Brush(dark ? "#34415F" : "#DCE5FF");
        Resources["HoverBrush"] = Brush(dark ? "#30394A" : "#E9EEF9");
        Resources["PrimaryActionBrush"] = Brush(dark ? "#10141D" : "#172033");
        Resources["PrimaryActionTextBrush"] = Brush("#FFFFFF");
        Resources["DisabledBrush"] = Brush(dark ? "#292F3B" : "#E7EAF0");
        Resources["DisabledTextBrush"] = Brush(dark ? "#8791A5" : "#7B8491");
        Resources["DisabledBorderBrush"] = Brush(dark ? "#3A4352" : "#D4D9E1");
        Resources["ScrollTrackBrush"] = Brush(dark ? "#1A1F29" : "#E8EBF1");
        Resources["ScrollThumbBrush"] = Brush(dark ? "#586477" : "#A0A9B7");
        Resources["ScrollThumbHoverBrush"] = Brush(dark ? "#75839A" : "#7D899A");
        Resources[SystemColors.WindowBrushKey] = Resources["InputBrush"];
        Resources[SystemColors.WindowTextBrushKey] = Resources["TextBrush"];
        Resources[SystemColors.ControlBrushKey] = Resources["SurfaceBrush"];
        Resources[SystemColors.ControlTextBrushKey] = Resources["TextBrush"];
        Resources[SystemColors.MenuBrushKey] = Resources["SurfaceBrush"];
        Resources[SystemColors.MenuTextBrushKey] = Resources["TextBrush"];
        Resources[SystemColors.MenuHighlightBrushKey] = Resources["HoverBrush"];
        Resources[SystemColors.ScrollBarBrushKey] = Resources["ScrollTrackBrush"];
        Resources[SystemColors.ControlLightBrushKey] = Resources["ScrollTrackBrush"];
        Resources[SystemColors.ControlDarkBrushKey] = Resources["ScrollThumbBrush"];
        Resources[SystemColors.ControlDarkDarkBrushKey] = Resources["ScrollThumbHoverBrush"];
        Resources[SystemColors.HighlightBrushKey] = Resources["AccentBrush"];
        Resources[SystemColors.HighlightTextBrushKey] = Brush("#FFFFFF");
        Resources[SystemColors.InactiveSelectionHighlightBrushKey] = Resources["SelectedRowBrush"];
        Resources[SystemColors.InfoBrushKey] = Resources["SurfaceBrush"];
        Resources[SystemColors.InfoTextBrushKey] = Resources["TextBrush"];
    }

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color)!);
}

