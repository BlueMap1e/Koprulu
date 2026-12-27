using System.Windows;

namespace Koprulu.App.Services;

internal interface IDialogService
{
    void ShowInfo(string message, string title = "Koprulu");
    void ShowWarning(string message, string title = "Koprulu");
    void ShowError(string message, string title = "错误");
    bool ConfirmYesNo(
        string message,
        string title = "确认",
        AppDialogIcon icon = AppDialogIcon.Question,
        string yesText = "是",
        string noText = "否");
    MessageBoxResult AskYesNoCancel(
        string message,
        string title = "选择",
        AppDialogIcon icon = AppDialogIcon.Question,
        string yesText = "是",
        string noText = "否",
        string cancelText = "取消");
    string? PromptPassword(string packageTitle, bool isRetry = false);
    string? BrowseFolder(string title);
}
