using System.Windows;
using Koprulu.App.ViewModels;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace Koprulu.App;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            WindowBackdrop.IsSupported(WindowBackdropType.Mica))
        {
            WindowBackdropType = WindowBackdropType.Mica;
        }
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedNavIndex))
            {
                if (_viewModel.SelectedNavIndex == 1) NavLibraryRadio.IsChecked = true;
                else if (_viewModel.SelectedNavIndex == 2) NavSettingsRadio.IsChecked = true;
            }
        };

        Loaded += async (_, _) => await _viewModel.InitializeAsync();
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
        var dialog = new OpenFolderDialog
        {
            Title = "选择战役包存放目录"
        };

        if (dialog.ShowDialog() == true)
        {
            await _viewModel.AddLibraryPathAsync(dialog.FolderName);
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
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            await _viewModel.ImportDroppedFilesAsync(files);
        }
    }

    private void LauncherMapCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.RemovedItems.Count > 0)
        {
            _viewModel.PersistLauncherSelection();
        }
    }
}
