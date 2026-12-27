using Koprulu.Core.Models;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Koprulu.App.Services;

internal sealed class ThemeService : IThemeService
{
    public void ApplyTheme(AppThemeMode mode, WindowBackdropType backdropType)
    {
        switch (mode)
        {
            case AppThemeMode.Light:
                ApplicationThemeManager.Apply(ApplicationTheme.Light, backdropType);
                break;
            case AppThemeMode.Dark:
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, backdropType);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                break;
        }
    }
}
