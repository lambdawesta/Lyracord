using Microsoft.Toolkit.Extensions;
using Microsoft.Toolkit.Uwp.Helpers;

namespace Unicord.Universal.Services
{
    public enum AppTheme
    {
        Performance,
        Fluent,
        SunValley,
        OLED
    }

    internal class ThemeService : BaseService<ThemeService>
    {
        // Lyracord 2.1.1: only the Metro theme (AppTheme.OLED) is offered. The Unicord themes (Performance, Fluent,
        // Sun Valley) were left untested and broke Lyracord's pages (opening any chat closed the app); a theme saved
        // by an older version is switched to Metro once. The colour scheme (light / dark) stays a setting.
        public AppTheme GetTheme()
        {
            if (App.LocalSettings.TryRead<int>("AppThemeSet", out _))
                App.LocalSettings.Delete("AppThemeSet");

            if (!App.LocalSettings.TryRead<int>("AppTheme", out var theme) || theme != (int)AppTheme.OLED)
                App.LocalSettings.Save("AppTheme", (int)AppTheme.OLED);

            return AppTheme.OLED;
        }

        public AppTheme GetSettingsTheme()
            => AppTheme.OLED;

        public AppTheme GetDefaultAppTheme()
            => AppTheme.OLED;
    }
}
