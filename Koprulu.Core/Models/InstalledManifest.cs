using System.Text.Json.Serialization;
using Koprulu.Core.Services;

namespace Koprulu.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InstalledManifestEntryType
{
    File = 0,
    Directory = 1
}

public sealed class InstalledManifestEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public InstalledManifestEntryType EntryType { get; set; } = InstalledManifestEntryType.File;
    public long SizeBytes { get; set; }
    public long LastWriteTimeUtcTicks { get; set; }
    public bool HadPriorTarget { get; set; }
}

public sealed class InstalledManifestOwnerRecord
{
    public string OwnerId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? SourcePath { get; set; }
    public long UpdatedAtUtcTicks { get; set; }
    public List<InstalledManifestEntry> Entries { get; set; } = [];
}

public sealed class InstalledManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public Dictionary<string, InstalledManifestOwnerRecord> Owners { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class InstalledManifestOwnerIds
{
    public static string ForSlot(CampaignType campaign) =>
        $"slot:{campaign.ToString().ToLowerInvariant()}";

    public static string ForExtraMod(string id) =>
        $"extramod:{id}";

    public static string ForLauncherCampaign(string id) =>
        $"switcher:{id}";
}
