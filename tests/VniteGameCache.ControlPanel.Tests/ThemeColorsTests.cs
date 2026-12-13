namespace VniteGameCache.ControlPanel.Tests;

public sealed class ThemeColorsTests
{
    [Fact]
    public void Dark_mode_uses_lighter_status_colors_than_light_mode()
    {
        var lightError = ThemeColors.ResolveErrorText(isDarkMode: false);
        var darkError = ThemeColors.ResolveErrorText(isDarkMode: true);
        var lightWarning = ThemeColors.ResolveWarningText(isDarkMode: false);
        var darkWarning = ThemeColors.ResolveWarningText(isDarkMode: true);

        Assert.Equal(Color.Firebrick, lightError);
        Assert.Equal(Color.DarkOrange, lightWarning);
        Assert.True(darkError.GetBrightness() > lightError.GetBrightness());
        Assert.True(darkWarning.GetBrightness() > lightWarning.GetBrightness());
    }
}
