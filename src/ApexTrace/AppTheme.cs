using System.Windows;
using System.Windows.Media;

namespace ApexTrace;

internal static class AppTheme
{
    private static ResourceDictionary? palette;

    public static void Apply(bool dark)
    {
        string name = dark ? "Dark" : "Light";
        var source = new Uri($"/apexrecoilcontrol;component/Themes/{name}.xaml", UriKind.Relative);
        if (palette?.Source == source) return;

        var next = new ResourceDictionary { Source = source };
        var merged = Application.Current.Resources.MergedDictionaries;
        if (palette is null) merged.Add(next);
        else merged[merged.IndexOf(palette)] = next;
        palette = next;
    }

    public static Brush Brush(string key) => (Brush)palette![key];
}
