using System.Windows;
using Microsoft.Win32;

namespace Koprulu.App.Services;

internal sealed class DialogService : IDialogService
{
    public void ShowInfo(string message, string title = "Koprulu") =>
        AppDialog.ShowInfo(message, title);

    public void ShowWarning(string message, string title = "Koprulu") =>
        AppDialog.ShowWarning(message, title);

    public void ShowError(string message, string title = "错误") =>
        AppDialog.ShowError(message, title);

    public bool ConfirmYesNo(
        string message,
        string title = "确认",
        AppDialogIcon icon = AppDialogIcon.Question,
        string yesText = "是",
        string noText = "否") =>
        AppDialog.ConfirmYesNo(message, title, icon, yesText, noText);

    public MessageBoxResult AskYesNoCancel(
        string message,
        string title = "选择",
        AppDialogIcon icon = AppDialogIcon.Question,
        string yesText = "是",
        string noText = "否",
        string cancelText = "取消") =>
        AppDialog.AskYesNoCancel(message, title, icon, yesText, noText, cancelText);

    public string? PromptPassword(string packageTitle, bool isRetry = false) =>
        PasswordPromptWindow.Show(packageTitle, isRetry);

    public string? BrowseFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }
}
