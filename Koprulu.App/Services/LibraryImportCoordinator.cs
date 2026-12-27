using System.IO;
using System.Windows;
using Koprulu.Core.Services;

namespace Koprulu.App.Services;

internal sealed class LibraryImportCoordinator
{
    private readonly AppStateStore _state;
    private readonly IDialogService _dialogs;

    public LibraryImportCoordinator(AppStateStore state, IDialogService dialogs)
    {
        _state = state;
        _dialogs = dialogs;
    }

    public async Task<bool> ImportDroppedFilesAsync(string[] paths)
    {
        if (_state.IsBusy)
        {
            var busyMsg = "当前有任务正在进行，请稍候完成后再拖入导入。";
            _state.SetStatus(busyMsg);
            _state.EmitLog(busyMsg);
            return false;
        }

        _state.SetBusy(true);
        _state.ReportProgress(0, "正在分析拖入文件...");
        bool shouldScanAfter = false;

        try
        {
            var classified = await Task.Run(() => PackageImporter.ClassifyDroppedPaths(paths), _state.ShutdownToken);
            var filesToImport = new List<string>(classified.PackageFiles);
            var dirsToImport = new List<string>(classified.PackageDirectories);
            bool libraryPathsAdded = false;

            if (classified.GeneralDirectories.Count > 0)
            {
                var folderPreview = classified.GeneralDirectories.Count == 1
                    ? $"文件夹「{Path.GetFileName(classified.GeneralDirectories[0])}」"
                    : $"{classified.GeneralDirectories.Count} 个文件夹（如「{Path.GetFileName(classified.GeneralDirectories[0])}」）";

                var choice = _dialogs.AskYesNoCancel(
                    $"检测到{folderPreview}不是单个战役包目录：\n\n" +
                    "• 复制进主库：扫描其中的战役包并复制到主战役库（推荐，不依赖原目录）\n" +
                    "• 添加扫描目录：直接将该目录添加到战役库扫描列表\n" +
                    "• 跳过：忽略这些文件夹",
                    "导入文件夹确认",
                    AppDialogIcon.Question,
                    yesText: "复制进主库",
                    noText: "添加扫描目录",
                    cancelText: "跳过");

                if (choice == MessageBoxResult.Yes)
                {
                    _state.SetStatus("正在扫描拖入文件夹内的战役包...");
                    var collected = await Task.Run(() =>
                    {
                        var fList = new List<string>();
                        var dList = new List<string>();
                        foreach (var dir in classified.GeneralDirectories)
                        {
                            var (foundFiles, foundDirs) = PackageImporter.CollectImportableItemsFromDirectory(dir, _state.ShutdownToken);
                            fList.AddRange(foundFiles);
                            dList.AddRange(foundDirs);
                        }
                        return (fList, dList);
                    }, _state.ShutdownToken);
                    filesToImport.AddRange(collected.fList);
                    dirsToImport.AddRange(collected.dList);
                }
                else if (choice == MessageBoxResult.No)
                {
                    foreach (var dir in classified.GeneralDirectories)
                    {
                        if (!_state.Settings.LibraryPaths.Any(p => p.Equals(dir, StringComparison.OrdinalIgnoreCase)))
                        {
                            _state.Settings.LibraryPaths.Add(dir);
                            libraryPathsAdded = true;
                            _state.EmitLog($"已添加战役库目录: {dir}");
                        }
                    }
                    if (libraryPathsAdded)
                    {
                        _state.SaveSettings();
                        _state.NotifySc2PathChanged();
                    }
                }
            }

            if (filesToImport.Count == 0 && dirsToImport.Count == 0)
            {
                if (libraryPathsAdded)
                    shouldScanAfter = true;
                else if (classified.IgnoredCount > 0)
                    _state.SetStatus("未检测到可导入的战役包、Mod 或地图文件");
                else
                    _state.SetStatus("就绪");
                return shouldScanAfter;
            }

            var targetLib = _state.Settings.LibraryPaths.FirstOrDefault();
            if (string.IsNullOrEmpty(targetLib) || !Directory.Exists(targetLib))
            {
                _dialogs.ShowInfo("请先在“设置”中添加至少一个战役库目录。", "Koprulu");
                return libraryPathsAdded;
            }

            var progress = _state.CreateProgressReporter();
            var summary = await _state.Importer.ImportAsync(
                filesToImport, dirsToImport, targetLib, progress, _state.ShutdownToken);

            if (summary.ImportedItemCount > 0)
            {
                var mb = summary.TotalBytesCopied / (1024.0 * 1024.0);
                var msg = $"已导入 {summary.ImportedItemCount} 个战役包/组件到主战役库（{mb:F1} MB）";
                if (summary.SkippedSameLocationCount > 0)
                    msg += $"，已跳过 {summary.SkippedSameLocationCount} 个已在库中的项目";
                _state.EmitLog(msg);
            }
            else if (summary.SkippedSameLocationCount > 0)
            {
                var msg = "所选项目已在当前战役库中，无需重复导入";
                _state.SetStatus(msg);
                _state.EmitLog(msg);
            }
            else
            {
                _state.SetStatus("文件夹中未发现可导入的战役包或 Mod");
            }

            shouldScanAfter = true;
        }
        catch (OperationCanceledException)
        {
            _state.SetStatus("导入已取消");
        }
        catch (Exception ex)
        {
            _state.SetStatus($"导入失败: {ex.Message}");
            _state.EmitLog($"导入失败: {ex.Message}");
            _dialogs.ShowError(ex.Message, "导入失败");
        }
        finally
        {
            _state.SetBusy(false);
        }

        return shouldScanAfter;
    }
}
