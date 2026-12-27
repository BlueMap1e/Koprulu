using System.Windows;
using System.Windows.Controls;
using Koprulu.App.ViewModels;

namespace Koprulu.App.Views;

public partial class OverviewView : UserControl
{
    public OverviewView()
    {
        InitializeComponent();
    }

    private void LauncherMapCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.RemovedItems.Count > 0 &&
            DataContext is OverviewViewModel vm &&
            sender is FrameworkElement { DataContext: LauncherCampaignItemViewModel item })
        {
            vm.PersistLauncherSelection(item);
        }
    }
}
