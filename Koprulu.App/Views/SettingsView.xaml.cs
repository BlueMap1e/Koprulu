using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Koprulu.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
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
}
