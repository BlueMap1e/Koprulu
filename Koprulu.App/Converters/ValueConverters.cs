using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Koprulu.Core.Models;

namespace Koprulu.App.Converters;

public sealed class IndexEqualsVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int index && parameter != null && int.TryParse(parameter.ToString(), out int target))
        {
            return index == target ? Visibility.Visible : Visibility.Collapsed;
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value != null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class CampaignDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is CampaignType c ? c.ToDisplayName() : "未分类";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class FileSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is long bytes && bytes > 0)
        {
            if (bytes >= 1024L * 1024L * 1024L)
            {
                double gb = bytes / (1024.0 * 1024.0 * 1024.0);
                return $"{gb:F2} GB";
            }

            double mb = bytes / (1024.0 * 1024.0);
            return $"{mb:F1} MB";
        }
        return "文件夹";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class CampaignAccentBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush WolBrush = new(Color.FromRgb(56, 189, 248));   // Terran Blue
    private static readonly SolidColorBrush HotsBrush = new(Color.FromRgb(192, 132, 252)); // Zerg Purple
    private static readonly SolidColorBrush LotvBrush = new(Color.FromRgb(250, 204, 21));  // Protoss Gold
    private static readonly SolidColorBrush NcoBrush = new(Color.FromRgb(45, 212, 191));   // Ghost Teal
    private static readonly SolidColorBrush UnknownBrush = new(Color.FromRgb(148, 163, 184));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is CampaignType c ? c switch
        {
            CampaignType.WoL => WolBrush,
            CampaignType.HotS => HotsBrush,
            CampaignType.LotV => LotvBrush,
            CampaignType.NCO => NcoBrush,
            _ => UnknownBrush
        } : UnknownBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class CampaignBadgeTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is CampaignType c ? c switch
        {
            CampaignType.WoL => "自由之翼",
            CampaignType.HotS => "虫群之心",
            CampaignType.LotV => "虚空之遗",
            CampaignType.NCO => "诺娃隐秘行动",
            _ => "未分类"
        } : "未分类";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class FormatBadgeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush CcmBrush = new(Color.FromArgb(65, 56, 189, 248));
    private static readonly SolidColorBrush StdBrush = new(Color.FromArgb(65, 245, 158, 11));
    private static readonly SolidColorBrush LauncherBrush = new(Color.FromArgb(65, 16, 185, 129));
    private static readonly SolidColorBrush DefaultBrush = new(Color.FromArgb(45, 148, 163, 184));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var s = value?.ToString();
        return s switch
        {
            "CCM" => CcmBrush,
            "非CCM" => StdBrush,
            "Switcher" => LauncherBrush,
            _ => DefaultBrush
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class MapFileNameConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var path = value?.ToString();
        return string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(path);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class MoreThanOneToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int count && count > 1 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
