using CommunityToolkit.Mvvm.ComponentModel;
using Koprulu.Core.Models;

namespace Koprulu.App.ViewModels;

public sealed partial class ActiveCampaignCardViewModel : ObservableObject
{
    public CampaignType Campaign { get; }
    public string CampaignName => Campaign.ToDisplayName();

    [ObservableProperty] private string _title = "暴雪原版战役";
    [ObservableProperty] private string _author = "Blizzard";
    [ObservableProperty] private string _version = "-";
    [ObservableProperty] private string _formatBadge = "原版";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool _isCustom;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool _isBusy;

    public bool CanRestore => IsCustom && !IsBusy;

    public ActiveCampaignCardViewModel(CampaignType campaign)
    {
        Campaign = campaign;
    }

    public void UpdateFrom(ActiveCampaignInfo info)
    {
        Title = info.Title;
        Author = info.Author;
        Version = info.Version;
        FormatBadge = info.FormatBadge;
        IsCustom = info.IsCustom;
    }
}
