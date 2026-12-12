using System.Windows;
using System.Windows.Media;

namespace TranSnowEmber;

internal static class WorkspaceTheme
{
    private static readonly (string Key, string Light, string Dark)[] Colors =
    [
        ("EmberBackground", "#FFFFFF", "#1C2026"),
        ("EmberSurface", "#FFFFFF", "#1C2026"),
        ("EmberRail", "#F5F6F8", "#242830"),
        ("EmberHover", "#F0F2F5", "#2C323B"),
        ("EmberSelected", "#E8EBEF", "#333B46"),
        ("EmberLine", "#E6E8EC", "#343A44"),
        ("EmberText", "#25282D", "#E9EDF2"),
        ("EmberMuted", "#626A75", "#A6AFBC"),
        ("EmberPrimary", "#2C3036", "#E3E6EB"),
        ("EmberPrimaryText", "#FFFFFF", "#25282D"),
        ("EmberPrimaryHover", "#444951", "#F3F5F7"),
        ("EmberSupport", "#36699D", "#A9C8F5"),
        ("EmberSupportTint", "#E8EFFA", "#303F55"),
        ("EmberFocus", "#3972B3", "#9BBDFF"),
        ("EmberSuccess", "#1E7154", "#8BDBB2"),
        ("EmberSuccessTint", "#E6F4EC", "#233F38"),
        ("EmberWarning", "#88600B", "#EFC674"),
        ("EmberPaper", "#A8462A", "#FFAD8D"),
        ("EmberPaperTint", "#FCEFE8", "#452E2A"),
        ("RouteCanvas", "#FAFBFC", "#21262E"),
        ("RouteDot", "#E0E5EB", "#303743"),
        ("Route0", "#557FC2", "#91B8EF"),
        ("Route1", "#438C83", "#7AC7BA"),
        ("Route2", "#9274B7", "#BDA2E3"),
        ("Route3", "#B78546", "#DCB272"),
        ("EmberDanger", "#A22945", "#FFA7BA")
    ];

    private static ResourceDictionary? palette;

    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    public static void SetDark(bool dark)
    {
        if (palette != null && IsDark == dark) return;

        var next = new ResourceDictionary();
        foreach (var (key, lightValue, darkValue) in Colors)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkValue : lightValue));
            brush.Freeze();
            next.Add(key, brush);
        }

        var dictionaries = Application.Current.Resources.MergedDictionaries;
        if (palette == null) dictionaries.Add(next);
        else dictionaries[dictionaries.IndexOf(palette)] = next;

        palette = next;
        IsDark = dark;
        Changed?.Invoke();
    }

    public static Brush Brush(string resourceKey)
    {
        if (palette == null) SetDark(false);
        return (Brush)palette![resourceKey];
    }
}