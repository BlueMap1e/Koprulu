namespace Koprulu.Core.Models;

public enum CampaignType
{
    Unknown = 0,
    WoL = 1,
    HotS = 2,
    LotV = 3,
    NCO = 4
}

public static class CampaignTypeExtensions
{
    public static string ToDisplayName(this CampaignType campaign) => campaign switch
    {
        CampaignType.WoL => "自由之翼 (WoL)",
        CampaignType.HotS => "虫群之心 (HotS)",
        CampaignType.LotV => "虚空之遗 (LotV)",
        CampaignType.NCO => "诺娃隐秘行动 (NCO)",
        _ => "未分类"
    };

    public static string ToShortCode(this CampaignType campaign) => campaign switch
    {
        CampaignType.WoL => "WoL",
        CampaignType.HotS => "HotS",
        CampaignType.LotV => "LotV",
        CampaignType.NCO => "NCO",
        _ => "Unknown"
    };

    public static string GetCampaignRelativeFolder(this CampaignType campaign) => campaign switch
    {
        CampaignType.WoL => @"Maps\Campaign",
        CampaignType.HotS => @"Maps\Campaign\swarm",
        CampaignType.LotV => @"Maps\Campaign\void",
        CampaignType.NCO => @"Maps\Campaign\nova",
        _ => string.Empty
    };

    public static CampaignType ParseFromMetadata(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return CampaignType.Unknown;
        var v = value.Trim().ToLowerInvariant();
        if (v.Contains("wings") || v.Contains("liberty") || v.Contains("wol")) return CampaignType.WoL;
        if (v.Contains("heart") || v.Contains("swarm") || v.Contains("hots")) return CampaignType.HotS;
        if (v.Contains("legacy") || v.Contains("void") || v.Contains("lotv")) return CampaignType.LotV;
        if (v.Contains("nova") || v.Contains("covert") || v.Contains("ops") || v.Contains("nco")) return CampaignType.NCO;
        return CampaignType.Unknown;
    }
}
