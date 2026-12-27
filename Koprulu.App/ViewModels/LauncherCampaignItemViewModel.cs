using CommunityToolkit.Mvvm.ComponentModel;
using Koprulu.Core.Models;

namespace Koprulu.App.ViewModels;

public sealed partial class LauncherCampaignItemViewModel : ObservableObject
{
    public ActiveLauncherCampaignInfo Model { get; }

    public string Id => Model.Id;
    public string Title => Model.Title;
    public CampaignType Campaign => Model.Campaign;
    public string SourcePath => Model.SourcePath;
    public List<string> AvailableMaps => Model.AvailableMaps;

    [ObservableProperty]
    private string _launcherMapRelativePath;

    public LauncherCampaignItemViewModel(ActiveLauncherCampaignInfo model)
    {
        Model = model;
        _launcherMapRelativePath = model.LauncherMapRelativePath;
    }

    partial void OnLauncherMapRelativePathChanged(string value)
    {
        if (!string.Equals(Model.LauncherMapRelativePath, value, StringComparison.Ordinal))
        {
            Model.LauncherMapRelativePath = value;
        }
    }

    public void SyncFromModel()
    {
        if (!string.Equals(LauncherMapRelativePath, Model.LauncherMapRelativePath, StringComparison.Ordinal))
        {
            LauncherMapRelativePath = Model.LauncherMapRelativePath;
        }
    }
}
