using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace Koprulu.App;

internal enum AppDialogIcon
{
    Info,
    Question,
    Warning,
    Error
}

internal static class AppDialog
{
    public static void ShowInfo(string message, string title = "Koprulu") =>
        ShowCore(message, title, AppDialogIcon.Info, ("确定", MessageBoxResult.OK, true, true));

    public static void ShowWarning(string message, string title = "Koprulu") =>
        ShowCore(message, title, AppDialogIcon.Warning, ("确定", MessageBoxResult.OK, true, true));

    public static void ShowError(string message, string title = "错误") =>
        ShowCore(message, title, AppDialogIcon.Error, ("确定", MessageBoxResult.OK, true, true));

    public static bool ConfirmYesNo(
        string message,
        string title = "确认",
        AppDialogIcon icon = AppDialogIcon.Question,
        string yesText = "是",
        string noText = "否")
    {
        var result = ShowCore(
            message,
            title,
            icon,
            (yesText, MessageBoxResult.Yes, true, false),
            (noText, MessageBoxResult.No, false, true));
        return result == MessageBoxResult.Yes;
    }

    public static MessageBoxResult AskYesNoCancel(
        string message,
        string title = "选择",
        AppDialogIcon icon = AppDialogIcon.Question,
        string yesText = "是",
        string noText = "否",
        string cancelText = "取消") =>
        ShowCore(
            message,
            title,
            icon,
            (yesText, MessageBoxResult.Yes, true, false),
            (noText, MessageBoxResult.No, false, false),
            (cancelText, MessageBoxResult.Cancel, false, true));

    private static MessageBoxResult ShowCore(
        string message,
        string title,
        AppDialogIcon iconKind,
        params (string Text, MessageBoxResult Result, bool IsDefault, bool IsCancel)[] buttons)
    {
        var owner = Application.Current?.MainWindow;
        bool hasValidOwner = owner is { IsLoaded: true, IsVisible: true };

        var dialog = new FluentWindow
        {
            Title = title,
            Width = 440,
            MinHeight = 160,
            MaxHeight = 540,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = hasValidOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ExtendsContentIntoTitleBar = true,
            WindowBackdropType = WindowBackdropType.None,
            ShowInTaskbar = !hasValidOwner,
            Owner = hasValidOwner ? owner : null
        };

        var shell = new Grid();
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleBar = new Wpf.Ui.Controls.TitleBar
        {
            Title = title,
            ShowMinimize = false,
            ShowMaximize = false
        };
        Grid.SetRow(titleBar, 0);
        shell.Children.Add(titleBar);

        var bodyGrid = new Grid { Margin = new Thickness(20, 14, 20, 16) };
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var (symbol, brush) = ResolveIcon(iconKind);
        var iconView = new SymbolIcon
        {
            Symbol = symbol,
            FontSize = 26,
            Foreground = brush,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0)
        };
        Grid.SetColumn(iconView, 0);
        bodyGrid.Children.Add(iconView);

        var messageText = new System.Windows.Controls.TextBlock
        {
            Text = message,
            FontSize = 13.5,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var scroll = new ScrollViewer
        {
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = messageText
        };
        Grid.SetColumn(scroll, 2);
        bodyGrid.Children.Add(scroll);

        Grid.SetRow(bodyGrid, 1);
        shell.Children.Add(bodyGrid);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(20, 0, 20, 16)
        };

        var result = MessageBoxResult.None;
        Wpf.Ui.Controls.Button? defaultButton = null;

        for (int i = 0; i < buttons.Length; i++)
        {
            var (text, btnResult, isDefault, isCancel) = buttons[i];
            var btn = new Wpf.Ui.Controls.Button
            {
                Content = text,
                Appearance = isDefault ? ControlAppearance.Primary : ControlAppearance.Secondary,
                MinWidth = 80,
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = isDefault,
                IsCancel = isCancel
            };
            btn.Click += (_, _) =>
            {
                result = btnResult;
                dialog.DialogResult = btnResult is MessageBoxResult.Yes or MessageBoxResult.OK;
                dialog.Close();
            };
            if (isDefault) defaultButton = btn;
            btnPanel.Children.Add(btn);
        }

        Grid.SetRow(btnPanel, 2);
        shell.Children.Add(btnPanel);

        dialog.Content = shell;
        dialog.Loaded += (_, _) => defaultButton?.Focus();
        dialog.ShowDialog();

        if (result == MessageBoxResult.None)
        {
            var cancelBtn = buttons.FirstOrDefault(b => b.IsCancel);
            if (cancelBtn.Result != MessageBoxResult.None)
                return cancelBtn.Result;
        }

        return result;
    }

    private static (SymbolRegular Symbol, Brush Brush) ResolveIcon(AppDialogIcon iconKind) => iconKind switch
    {
        AppDialogIcon.Warning => (SymbolRegular.Warning24, CreateFrozenBrush(245, 158, 11)),
        AppDialogIcon.Error => (SymbolRegular.ErrorCircle24, CreateFrozenBrush(239, 68, 68)),
        AppDialogIcon.Question => (SymbolRegular.QuestionCircle24, CreateFrozenBrush(56, 189, 248)),
        _ => (SymbolRegular.Info24, CreateFrozenBrush(56, 189, 248))
    };

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
