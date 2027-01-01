using System.Text;
using System.Text.Json;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal sealed record CcmMetadata(
    string? Title,
    string? Author,
    string? Version,
    string? Description,
    CampaignType Campaign,
    bool HasLotvPrologue);

internal sealed record ExternalProtocolMetadata(
    string BadgeLabel,
    string Notice,
    string? Title,
    string? Author,
    string? Version,
    string? Description,
    CampaignType Campaign);

internal static class MetadataParser
{
    static MetadataParser()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string DecodeTextSmart(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(936).GetString(bytes);
        }
    }

    public static CcmMetadata ParseCcmMetadata(string metadataText)
    {
        string? title = null;
        string? author = null;
        string? version = null;
        string? description = null;
        CampaignType campaign = CampaignType.Unknown;
        bool hasLotvPrologue = false;

        foreach (var rawLine in metadataText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split('=', 2);
            if (parts.Length != 2) continue;

            var key = parts[0].Trim().ToLowerInvariant();
            var val = parts[1].Trim();
            switch (key)
            {
                case "title" when !string.IsNullOrEmpty(val):
                    title = val;
                    break;
                case "author" when !string.IsNullOrEmpty(val):
                    author = val;
                    break;
                case "version" when !string.IsNullOrEmpty(val):
                    version = val;
                    break;
                case "desc":
                    description = val;
                    break;
                case "campaign":
                    campaign = CampaignTypeExtensions.ParseFromMetadata(val);
                    break;
                case "lotvprologue":
                    hasLotvPrologue = val.Equals("yes", StringComparison.OrdinalIgnoreCase)
                                      || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                    break;
            }
        }

        return new CcmMetadata(title, author, version, description, campaign, hasLotvPrologue);
    }

    public static ExternalProtocolMetadata? TryParseMiyinPatchMetadata(string jsonText)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            bool isSinglePatch = root.TryGetProperty("writes", out _) && root.TryGetProperty("from_version", out _);
            bool isAggregatePatch = root.TryGetProperty("patches", out _) && root.TryGetProperty("plans", out _);
            if (!isSinglePatch && !isAggregatePatch)
                return null;

            var modName = GetOptionalString(root, "mod_name");
            var fromVersion = GetOptionalString(root, "from_version");
            var toVersion = GetOptionalString(root, "to_version");
            var version = !string.IsNullOrEmpty(fromVersion) && !string.IsNullOrEmpty(toVersion)
                ? $"{fromVersion} -> {toVersion}"
                : toVersion;

            return new ExternalProtocolMetadata(
                BadgeLabel: "专用补丁",
                Notice: "该包采用弥音增量差分补丁协议（miyin-patch），依赖已导入的目标版本目录与 SHA-256 清单校验，Koprulu 不接管此类专用补丁。请使用对应启动器或在原发布说明指引下应用。",
                Title: modName,
                Author: "专用增量补丁",
                Version: version,
                Description: isAggregatePatch ? "弥音聚合增量补丁包（需匹配基线版本后应用）。" : "弥音单步增量补丁包（需匹配基线版本后应用）。",
                Campaign: CampaignType.Unknown);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ExternalProtocolMetadata? TryParseMiyinMetadataJson(string jsonText)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (!root.TryGetProperty("miyin", out var miyin) || miyin.ValueKind != JsonValueKind.Object)
                return null;

            bool hasCompanion = miyin.TryGetProperty("companion", out var companion) && companion.ValueKind == JsonValueKind.Object;
            var launchMode = GetOptionalString(miyin, "launch");
            bool hasCustomLauncher = string.Equals(launchMode, "custom-launcher", StringComparison.OrdinalIgnoreCase);

            if (!hasCompanion && !hasCustomLauncher)
                return null;

            var title = GetOptionalString(root, "name");
            var author = GetOptionalString(root, "author");
            var version = GetOptionalString(root, "version");
            var description = GetOptionalString(root, "description");
            var campaign = CampaignTypeExtensions.ParseFromMetadata(GetOptionalString(root, "campaign"));

            return new ExternalProtocolMetadata(
                BadgeLabel: "外置启动器",
                Notice: "该包绑定了外置自定义启动器协议（companion / custom-launcher），包含独立运行时与专属目录约定，无法直接当作传统战役或 Switcher 地图部署。请打开所在位置并使用包内附带的独立启动器，或按发布说明手动部署。",
                Title: title,
                Author: author,
                Version: version,
                Description: description,
                Campaign: campaign);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ExternalProtocolMetadata? TryParseCompanionManifestJson(string jsonText)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
                return null;

            if (!content.TryGetProperty("root", out _))
                return null;

            bool hasLauncherExe = root.TryGetProperty("launcher", out var launcher)
                && launcher.ValueKind == JsonValueKind.Object
                && (!string.IsNullOrWhiteSpace(GetOptionalString(launcher, "exe"))
                    || !string.IsNullOrWhiteSpace(GetOptionalString(launcher, "ui")));
            bool hasPanel = root.TryGetProperty("panel", out var panel) && panel.ValueKind == JsonValueKind.Object;

            if (!hasLauncherExe && !hasPanel)
                return null;

            var title = launcher.ValueKind == JsonValueKind.Object ? GetOptionalString(launcher, "title") : null;
            return new ExternalProtocolMetadata(
                BadgeLabel: "外置启动器",
                Notice: "检测到配套控制面板 / 自定义启动器清单（package.json），该包需要外置启动器进程协同运行，Koprulu 不予部署。请打开所在位置使用其专用启动器或按说明手动安装。",
                Title: title,
                Author: "外置启动器包",
                Version: null,
                Description: null,
                Campaign: CampaignType.Unknown);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;

        var val = prop.GetString()?.Trim();
        return string.IsNullOrEmpty(val) ? null : val;
    }
}
