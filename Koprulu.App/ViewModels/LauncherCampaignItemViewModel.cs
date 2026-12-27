using CommunityToolkit.Mvvm.ComponentModel;
using Koprulu.Core.Models;

namespace Koprulu.App.ViewModels;

public sealed partial class LauncherCampaignItemViewModel : ObservableObject
{
    public ActiveLauncherCampaignInfo Model { get; }

    private List<string> _availableMaps;

    public string Id => Model.Id;
    public string Title => Model.Title;
    public CampaignType Campaign => Model.Campaign;
    public string SourcePath => Model.SourcePath;
    public List<string> AvailableMaps => _availableMaps;

    [ObservableProperty]
    private string _launcherMapRelativePath;

    public LauncherCampaignItemViewModel(ActiveLauncherCampaignInfo model)
    {
        Model = model;
        _availableMaps = [.. model.AvailableMaps];
        _launcherMapRelativePath = model.LauncherMapRelativePath;
    }

    partial void OnLauncherMapRelativePathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            !string.Equals(Model.LauncherMapRelativePath, value, StringComparison.Ordinal))
        {
            Model.LauncherMapRelativePath = value;
        }
    }

    public void SyncFromModel()
    {
        if (!_availableMaps.SequenceEqual(Model.AvailableMaps, StringComparer.Ordinal))
        {
            _availableMaps = [.. Model.AvailableMaps];
            OnPropertyChanged(nameof(AvailableMaps));
        }

        if (!string.Equals(LauncherMapRelativePath, Model.LauncherMapRelativePath, StringComparison.Ordinal))
        {
            LauncherMapRelativePath = Model.LauncherMapRelativePath;
        }
    }
}
