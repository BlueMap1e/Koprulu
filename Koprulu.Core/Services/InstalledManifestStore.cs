using System.Text.Json;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

public sealed class InstalledManifestStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _manifestPath;
    private readonly string? _logsDirectory;
    private readonly Lock _syncLock = new();
    private InstalledManifest? _cachedManifest;

    public InstalledManifestStore(string? manifestPath = null, string? logsDirectory = null)
    {
        _manifestPath = string.IsNullOrWhiteSpace(manifestPath) ? null : Path.GetFullPath(manifestPath);
        _logsDirectory = logsDirectory;
    }

    public string? ManifestPath => _manifestPath;

    public InstalledManifest Load()
    {
        lock (_syncLock)
        {
            return CloneManifest(LoadUnlocked());
        }
    }

    public void Save(InstalledManifest manifest)
    {
        lock (_syncLock)
        {
            var normalized = NormalizeManifest(manifest);
            SaveUnlocked(normalized);
            _cachedManifest = CloneManifest(normalized);
        }
    }

    public void RecordOwnerDeployment(
        string ownerId,
        string title,
        string? sourcePath,
        IReadOnlyList<InstalledManifestEntry> entries,
        bool mergeWithExisting = false)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            return;

        lock (_syncLock)
        {
            var manifest = LoadUnlocked();
            var mergedEntries = new Dictionary<string, InstalledManifestEntry>(StringComparer.OrdinalIgnoreCase);

            if (mergeWithExisting &&
                manifest.Owners.TryGetValue(ownerId, out var existing))
            {
                foreach (var entry in existing.Entries)
                {
                    var key = NormalizeRelativePath(entry.RelativePath);
                    if (!string.IsNullOrEmpty(key))
                        mergedEntries[key] = CloneEntry(entry, key);
                }
            }

            foreach (var entry in entries)
            {
                var key = NormalizeRelativePath(entry.RelativePath);
                if (!string.IsNullOrEmpty(key))
                    mergedEntries[key] = CloneEntry(entry, key);
            }

            manifest.Owners[ownerId] = new InstalledManifestOwnerRecord
            {
                OwnerId = ownerId,
                Title = title,
                SourcePath = sourcePath,
                UpdatedAtUtcTicks = DateTime.UtcNow.Ticks,
                Entries = mergedEntries.Values
                    .OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };

            SaveUnlocked(manifest);
            _cachedManifest = CloneManifest(manifest);
        }
    }

    public void RemoveOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            return;

        lock (_syncLock)
        {
            var manifest = LoadUnlocked();
            if (manifest.Owners.Remove(ownerId))
            {
                SaveUnlocked(manifest);
                _cachedManifest = CloneManifest(manifest);
            }
        }
    }

    public List<string> GetExclusivePathsForOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            return [];

        lock (_syncLock)
        {
            var manifest = LoadUnlocked();
            if (!manifest.Owners.TryGetValue(ownerId, out var owner))
                return [];

            var otherRefs = CollectReferencedPathsExcludingUnlocked(manifest, ownerId);
            return owner.Entries
                .Select(e => NormalizeRelativePath(e.RelativePath))
                .Where(p => !string.IsNullOrEmpty(p) && !otherRefs.Contains(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public HashSet<string> GetReferencedPathsExcludingOwner(string? excludedOwnerId = null)
    {
        lock (_syncLock)
        {
            var manifest = LoadUnlocked();
            return CollectReferencedPathsExcludingUnlocked(manifest, excludedOwnerId);
        }
    }

    public InstalledManifestOwnerRecord? GetOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            return null;

        lock (_syncLock)
        {
            var manifest = LoadUnlocked();
            return manifest.Owners.TryGetValue(ownerId, out var record)
                ? CloneOwner(record)
                : null;
        }
    }

    public bool MigrateFromLegacyIfNeeded(
        string sc2RootPath,
        IReadOnlyDictionary<CampaignType, ActiveCampaignInfo>? activeState,
        IEnumerable<ActiveExtraModInfo>? extraMods = null,
        IEnumerable<ActiveLauncherCampaignInfo>? launcherCampaigns = null)
    {
        if (string.IsNullOrWhiteSpace(sc2RootPath) || !Directory.Exists(sc2RootPath))
            return false;

        lock (_syncLock)
        {
            if (_manifestPath != null && File.Exists(_manifestPath))
                return false;

            var current = LoadUnlocked();
            if (current.Owners.Count > 0)
                return false;

            var migrated = new InstalledManifest();
            var modsRoot = Path.Combine(sc2RootPath, "Mods");
            var mapsRoot = Path.Combine(sc2RootPath, "Maps");

            if (activeState != null)
            {
                foreach (var (campaign, info) in activeState)
                {
                    if (!info.IsCustom || campaign == CampaignType.Unknown)
                        continue;

                    var entries = new List<InstalledManifestEntry>();
                    var slotFolder = Path.Combine(sc2RootPath, campaign.GetCampaignRelativeFolder());
                    if (Directory.Exists(slotFolder))
                    {
                        foreach (var file in PathSafety.EnumerateFilesSkippingReparsePoints(slotFolder))
                        {
                            var rel = NormalizeRelativePath(Path.GetRelativePath(sc2RootPath, file));
                            if (campaign == CampaignType.WoL && IsInsideProtectedWolSubdir(rel))
                                continue;

                            entries.Add(CreateEntryFromFile(file, rel));
                        }
                    }

                    AddModEntries(sc2RootPath, modsRoot, info.InstalledMods, entries);

                    if (entries.Count > 0)
                    {
                        var ownerId = InstalledManifestOwnerIds.ForSlot(campaign);
                        migrated.Owners[ownerId] = new InstalledManifestOwnerRecord
                        {
                            OwnerId = ownerId,
                            Title = info.Title,
                            SourcePath = info.SourcePath,
                            UpdatedAtUtcTicks = (info.ActivatedAt ?? DateTime.Now).ToUniversalTime().Ticks,
                            Entries = entries
                        };
                    }
                }
            }

            if (extraMods != null)
            {
                foreach (var extra in extraMods)
                {
                    var entries = new List<InstalledManifestEntry>();
                    AddModEntries(sc2RootPath, modsRoot, extra.InstalledMods, entries);
                    if (entries.Count > 0)
                    {
                        var ownerId = InstalledManifestOwnerIds.ForExtraMod(extra.Id);
                        migrated.Owners[ownerId] = new InstalledManifestOwnerRecord
                        {
                            OwnerId = ownerId,
                            Title = extra.Title,
                            SourcePath = extra.SourcePath,
                            UpdatedAtUtcTicks = extra.ActivatedAt.ToUniversalTime().Ticks,
                            Entries = entries
                        };
                    }
                }
            }

            if (launcherCampaigns != null)
            {
                foreach (var launcher in launcherCampaigns)
                {
                    var entries = new List<InstalledManifestEntry>();
                    foreach (var mapRel in launcher.InstalledMaps)
                    {
                        if (!PathSafety.TryCombineUnderRoot(mapsRoot, mapRel, out var fullMapPath))
                            continue;
                        if (File.Exists(fullMapPath))
                        {
                            entries.Add(CreateEntryFromFile(fullMapPath, NormalizeRelativePath(Path.GetRelativePath(sc2RootPath, fullMapPath))));
                        }
                        else if (Directory.Exists(fullMapPath))
                        {
                            foreach (var file in PathSafety.EnumerateFilesSkippingReparsePoints(fullMapPath))
                            {
                                entries.Add(CreateEntryFromFile(file, NormalizeRelativePath(Path.GetRelativePath(sc2RootPath, file))));
                            }
                        }
                    }

                    AddModEntries(sc2RootPath, modsRoot, launcher.InstalledMods, entries);
                    if (entries.Count > 0)
                    {
                        var ownerId = InstalledManifestOwnerIds.ForLauncherCampaign(launcher.Id);
                        migrated.Owners[ownerId] = new InstalledManifestOwnerRecord
                        {
                            OwnerId = ownerId,
                            Title = launcher.Title,
                            SourcePath = launcher.SourcePath,
                            UpdatedAtUtcTicks = launcher.ActivatedAt.ToUniversalTime().Ticks,
                            Entries = entries
                        };
                    }
                }
            }

            if (migrated.Owners.Count == 0)
                return false;

            SaveUnlocked(migrated);
            _cachedManifest = CloneManifest(migrated);
            return true;
        }
    }

    private static void AddModEntries(
        string sc2RootPath,
        string modsRoot,
        IEnumerable<string> modNames,
        List<InstalledManifestEntry> targetEntries)
    {
        foreach (var mod in modNames)
        {
            if (!PathSafety.TryCombineUnderRoot(modsRoot, mod, out var fullModPath))
                continue;

            if (File.Exists(fullModPath))
            {
                targetEntries.Add(CreateEntryFromFile(fullModPath, NormalizeRelativePath(Path.GetRelativePath(sc2RootPath, fullModPath))));
            }
            else if (Directory.Exists(fullModPath))
            {
                foreach (var file in PathSafety.EnumerateFilesSkippingReparsePoints(fullModPath))
                {
                    targetEntries.Add(CreateEntryFromFile(file, NormalizeRelativePath(Path.GetRelativePath(sc2RootPath, file))));
                }
            }
        }
    }

    private static InstalledManifestEntry CreateEntryFromFile(string filePath, string relativePath)
    {
        var fi = new FileInfo(filePath);
        return new InstalledManifestEntry
        {
            RelativePath = relativePath,
            EntryType = InstalledManifestEntryType.File,
            SizeBytes = fi.Exists ? fi.Length : 0,
            LastWriteTimeUtcTicks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
            HadPriorTarget = false
        };
    }

    private static bool IsInsideProtectedWolSubdir(string relativePath)
    {
        const string prefix = "Maps/Campaign/";
        if (!relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var rem = relativePath[prefix.Length..];
        return rem.StartsWith("swarm/", StringComparison.OrdinalIgnoreCase)
               || rem.StartsWith("void/", StringComparison.OrdinalIgnoreCase)
               || rem.StartsWith("voidprologue/", StringComparison.OrdinalIgnoreCase)
               || rem.StartsWith("nova/", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> CollectReferencedPathsExcludingUnlocked(InstalledManifest manifest, string? excludedOwnerId)
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ownerId, record) in manifest.Owners)
        {
            if (!string.IsNullOrEmpty(excludedOwnerId) &&
                string.Equals(ownerId, excludedOwnerId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var entry in record.Entries)
            {
                var norm = NormalizeRelativePath(entry.RelativePath);
                if (!string.IsNullOrEmpty(norm))
                    refs.Add(norm);
            }
        }
        return refs;
    }

    private InstalledManifest LoadUnlocked()
    {
        if (_cachedManifest != null)
            return _cachedManifest;

        if (_manifestPath == null)
        {
            _cachedManifest = new InstalledManifest();
            return _cachedManifest;
        }

        try
        {
            if (File.Exists(_manifestPath))
            {
                var json = File.ReadAllText(_manifestPath);
                var parsed = JsonSerializer.Deserialize<InstalledManifest>(json, JsonOptions);
                if (parsed != null && parsed.SchemaVersion == InstalledManifest.CurrentSchemaVersion)
                {
                    _cachedManifest = NormalizeManifest(parsed);
                    return _cachedManifest;
                }
            }
        }
        catch (Exception ex)
        {
            BackupCorruptedManifest(ex);
        }

        _cachedManifest = new InstalledManifest();
        return _cachedManifest;
    }

    private void SaveUnlocked(InstalledManifest manifest)
    {
        if (_manifestPath == null)
            return;

        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        AtomicFileWriter.WriteAllTextAtomic(_manifestPath, json);
    }

    private void BackupCorruptedManifest(Exception ex)
    {
        if (!string.IsNullOrWhiteSpace(_logsDirectory))
            AppLogger.WriteLine(_logsDirectory, $"读取安装账本失败 ({Path.GetFileName(_manifestPath)}): {ex.Message}");

        if (_manifestPath == null || !File.Exists(_manifestPath))
            return;

        try
        {
            var backupPath = $"{_manifestPath}.corrupted_{DateTime.Now:yyyyMMddHHmmss}.bak";
            File.Copy(_manifestPath, backupPath, overwrite: true);
        }
        catch
        {
            // Best-effort backup
        }
    }

    private static InstalledManifest NormalizeManifest(InstalledManifest manifest)
    {
        var copy = new InstalledManifest
        {
            SchemaVersion = InstalledManifest.CurrentSchemaVersion,
            Owners = new Dictionary<string, InstalledManifestOwnerRecord>(StringComparer.OrdinalIgnoreCase)
        };

        if (manifest.Owners != null)
        {
            foreach (var (key, value) in manifest.Owners)
            {
                if (!string.IsNullOrWhiteSpace(key) && value != null)
                    copy.Owners[key] = CloneOwner(value);
            }
        }

        return copy;
    }

    private static InstalledManifest CloneManifest(InstalledManifest source) => NormalizeManifest(source);

    private static InstalledManifestOwnerRecord CloneOwner(InstalledManifestOwnerRecord source) => new()
    {
        OwnerId = source.OwnerId,
        Title = source.Title,
        SourcePath = source.SourcePath,
        UpdatedAtUtcTicks = source.UpdatedAtUtcTicks,
        Entries = source.Entries.Select(e => CloneEntry(e, NormalizeRelativePath(e.RelativePath))).ToList()
    };

    private static InstalledManifestEntry CloneEntry(InstalledManifestEntry source, string normalizedRelPath) => new()
    {
        RelativePath = normalizedRelPath,
        EntryType = source.EntryType,
        SizeBytes = source.SizeBytes,
        LastWriteTimeUtcTicks = source.LastWriteTimeUtcTicks,
        HadPriorTarget = source.HadPriorTarget
    };

    internal static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');
}
