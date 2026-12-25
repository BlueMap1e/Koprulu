using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace Koprulu.App;

internal static class PasswordPromptWindow
{
    public static string? Show(string packageTitle, bool isRetry)
    {
        var dialog = new FluentWindow
        {
            Title = "输入解压密码",
            Width = 400,
            Height = 200,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ExtendsContentIntoTitleBar = true,
            WindowBackdropType = WindowBackdropType.None,
            Owner = Application.Current?.MainWindow
        };

        var root = new Grid { Margin = new Thickness(18, 42, 18, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var promptText = new System.Windows.Controls.TextBlock
        {
            Text = isRetry
                ? $"密码不正确，请重新输入「{packageTitle}」的解压密码："
                : $"「{packageTitle}」为加密压缩包，请输入解压密码：",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(promptText, 0);

        var pwdBox = new Wpf.Ui.Controls.PasswordBox
        {
            PlaceholderText = "请输入解压密码...",
            Margin = new Thickness(0, 0, 0, 14)
        };
        Grid.SetRow(pwdBox, 1);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var okBtn = new Wpf.Ui.Controls.Button
        {
            Content = "确定",
            Appearance = ControlAppearance.Primary,
            MinWidth = 76,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        var cancelBtn = new Wpf.Ui.Controls.Button
        {
            Content = "取消",
            Appearance = ControlAppearance.Secondary,
            MinWidth = 76,
            IsCancel = true
        };

        string? result = null;
        okBtn.Click += (_, _) =>
        {
            result = pwdBox.Password;
            dialog.DialogResult = true;
            dialog.Close();
        };
        cancelBtn.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        Grid.SetRow(btnPanel, 2);

        root.Children.Add(promptText);
        root.Children.Add(pwdBox);
        root.Children.Add(btnPanel);
        dialog.Content = root;
        dialog.Loaded += (_, _) => pwdBox.Focus();

        return dialog.ShowDialog() == true ? result : null;
    }
}
