using System.Text;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal sealed record CcmMetadata(
    string? Title,
    string? Author,
    string? Version,
    string? Description,
    CampaignType Campaign,
    bool HasLotvPrologue);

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
}
