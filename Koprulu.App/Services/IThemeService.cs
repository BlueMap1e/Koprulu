using Koprulu.Core.Models;
using Wpf.Ui.Controls;

namespace Koprulu.App.Services;

internal interface IThemeService
{
    void ApplyTheme(AppThemeMode mode, WindowBackdropType backdropType);
}
