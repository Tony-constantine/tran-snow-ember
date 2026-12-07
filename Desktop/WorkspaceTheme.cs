using System.Windows;
using System.Windows.Media;

namespace TranSnowEmber;

internal static class WorkspaceTheme
{
    private static readonly (string Key, string Light, string Dark)[] Colors =
    [
        ("EmberBackground", "#F4F6FA", "#171D25"),
        ("EmberSurface", "#FFFFFF", "#222B36"),
        ("EmberRail", "#EDF0F6", "#1B232E"),
        ("EmberHover", "#EDF2F8", "#293647"),
        ("EmberSelected", "#DFE9F9", "#2D415A"),
        ("EmberLine", "#DCE3ED", "#364456"),
        ("EmberText", "#19232E", "#EAF0F8"),
        ("EmberMuted", "#546479", "#ADBACD"),
        ("EmberPrimary", "#B6442C", "#F39776"),
        ("EmberPrimaryText", "#FFFFFF", "#271711"),
        ("EmberPrimaryHover", "#9F3622", "#FFAC8E"),
        ("EmberSupport", "#315687", "#B2CDFF"),
        ("EmberSupportTint", "#E6EEFB", "#2A3A51"),
        ("EmberFocus", "#3C6CB1", "#9BBDFF"),
        ("EmberSuccess", "#1E7154", "#8BDBB2"),
        ("EmberSuccessTint", "#E6F4EC", "#233F38"),
        ("EmberWarning", "#88600B", "#EFC674"),
        ("EmberPaper", "#A8462A", "#FFAD8D"),
        ("EmberPaperTint", "#FCEFE8", "#452E2A"),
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