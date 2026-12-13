namespace VniteGameCache.ControlPanel;

internal static class ThemeColors
{
    public static Color ErrorText => ResolveErrorText(Application.IsDarkModeEnabled);
    public static Color WarningText => ResolveWarningText(Application.IsDarkModeEnabled);

    internal static Color ResolveErrorText(bool isDarkMode) =>
        isDarkMode ? Color.FromArgb(255, 128, 128) : Color.Firebrick;

    internal static Color ResolveWarningText(bool isDarkMode) =>
        isDarkMode ? Color.FromArgb(255, 196, 86) : Color.DarkOrange;
}
