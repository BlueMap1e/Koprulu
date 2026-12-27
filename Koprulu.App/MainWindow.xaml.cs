using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Koprulu.App.ViewModels;
using Koprulu.Core.Models;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Koprulu.App;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;
    private readonly WindowBackdropType _backdropType;
    private bool _isWatchingSystemTheme;

    public MainWindow()
    {
        InitializeComponent();
        _backdropType = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
                        WindowBackdrop.IsSupported(WindowBackdropType.Mica)
            ? WindowBackdropType.Mica
            : WindowBackdropType.None;
        WindowBackdropType = _backdropType;

        _viewModel = new MainViewModel(_backdropType);
        DataContext = _viewModel;
        RestoreWindowLayout();
        SyncNavRadioButtons();

        _viewModel.UiLayoutResetRequested += ResetWindowLayoutToDefault;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedNavIndex))
            {
                SyncNavRadioButtons();
            }
            else if (e.PropertyName == nameof(MainViewModel.ThemeModeIndex))
            {
                SyncSystemThemeWatcher();
                if (WindowBackdropType != _backdropType)
                {
                    WindowBackdropType = _backdropType;
                }
            }
        };

        Loaded += async (_, _) =>
        {
            try
            {
                SyncSystemThemeWatcher();
                if (WindowBackdropType != _backdropType)
                {
                    WindowBackdropType = _backdropType;
                }
                await _viewModel.InitializeAsync();
            }
            catch (Exception ex)
            {
                _viewModel.HandleUnexpectedUiError("启动初始化失败", ex);
            }
        };
        Closing += (_, _) =>
        {
            SaveWindowLayout();
            UnwatchSystemThemeSafe();
        };
        Closed += (_, _) => _viewModel.CancelPendingOperations();
    }

    private void RestoreWindowLayout()
    {
        var (savedW, savedH, isMaximized, savedSidebarW) = _viewModel.GetSavedWindowLayout();
        var workArea = SystemParameters.WorkArea;

        if (savedW is > 0 && savedH is > 0)
        {
            Width = Math.Clamp(savedW.Value, MinWidth, Math.Max(MinWidth, workArea.Width));
            Height = Math.Clamp(savedH.Value, MinHeight, Math.Max(MinHeight, workArea.Height));
        }

        if (savedSidebarW is > 0)
        {
            var clampedSidebar = Math.Clamp(savedSidebarW.Value, SidebarColumn.MinWidth, SidebarColumn.MaxWidth);
            SidebarColumn.Width = new GridLength(clampedSidebar, GridUnitType.Pixel);
        }

        if (isMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SyncNavRadioButtons()
    {
        if (_viewModel.SelectedNavIndex == 0) NavOverviewRadio.IsChecked = true;
        else if (_viewModel.SelectedNavIndex == 1) NavLibraryRadio.IsChecked = true;
        else if (_viewModel.SelectedNavIndex == 2) NavSettingsRadio.IsChecked = true;
    }

    private void ResetWindowLayoutToDefault()
    {
        WindowState = WindowState.Normal;
        Width = 1120;
        Height = 740;
        SidebarColumn.Width = new GridLength(228, GridUnitType.Pixel);

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;
    }

    private void SaveWindowLayout()
    {
        var normalBounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        double width = double.IsFinite(normalBounds.Width) && normalBounds.Width > 0 ? normalBounds.Width : Width;
        double height = double.IsFinite(normalBounds.Height) && normalBounds.Height > 0 ? normalBounds.Height : Height;
        double sidebarWidth = SidebarColumn.ActualWidth > 0 ? SidebarColumn.ActualWidth : SidebarColumn.Width.Value;

        _viewModel.SaveWindowLayout(
            width,
            height,
            WindowState == WindowState.Maximized,
            sidebarWidth);
    }

    private void SyncSystemThemeWatcher()
    {
        if (!IsLoaded)
            return;

        if (_viewModel.ThemeMode == AppThemeMode.Auto)
        {
            if (!_isWatchingSystemTheme)
            {
                SystemThemeWatcher.Watch(this, _backdropType, updateAccents: true);
                _isWatchingSystemTheme = true;
            }
        }
        else if (_isWatchingSystemTheme)
        {
            UnwatchSystemThemeSafe();
        }
    }

    private void UnwatchSystemThemeSafe()
    {
        if (!_isWatchingSystemTheme)
            return;

        _isWatchingSystemTheme = false;
        try
        {
            if (new WindowInteropHelper(this).Handle != IntPtr.Zero)
            {
                SystemThemeWatcher.UnWatch(this);
            }
        }
        catch
        {
            // Ignore if window handle is already tearing down
        }
    }

    private void LogContainer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (LogsListBox.SelectedIndex < 0 || e.OriginalSource is not DependencyObject source)
            return;

        if (ItemsControl.ContainerFromElement(LogsListBox, source) is ListBoxItem)
            return;

        if (FindAncestor<ScrollBar>(source) != null)
            return;

        LogsListBox.UnselectAll();
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match)
                return match;
            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void NavOverview_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedNavIndex = 0;
    private void NavLibrary_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedNavIndex = 1;
    private void NavSettings_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedNavIndex = 2;

    private void BrowseSc2Path_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择《星际争霸 II》根目录（包含 StarCraft II.exe）"
        };

        if (dialog.ShowDialog() == true)
        {
            _viewModel.SetSc2Path(dialog.FolderName);
        }
    }

    private async void AddLibraryPath_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择战役包存放目录"
            };

            if (dialog.ShowDialog() == true)
            {
                await _viewModel.AddLibraryPathAsync(dialog.FolderName);
            }
        }
        catch (Exception ex)
        {
            _viewModel.HandleUnexpectedUiError("添加战役库目录失败", ex);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                await _viewModel.ImportDroppedFilesAsync(files);
            }
        }
        catch (Exception ex)
        {
            _viewModel.HandleUnexpectedUiError("拖放导入失败", ex);
        }
    }

    private void LauncherMapCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.RemovedItems.Count > 0)
        {
            var info = (sender as FrameworkElement)?.DataContext as ActiveLauncherCampaignInfo;
            _viewModel.PersistLauncherSelection(info);
        }
    }
}
