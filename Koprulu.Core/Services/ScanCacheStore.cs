using System.Text;
using System.Text.Json;
using Koprulu.Core.Models;

namespace Koprulu.Core.Services;

internal sealed class ScanCacheStore
{
    private const int CacheSchemaVersion = 3;
    private static readonly JsonSerializerOptions CacheJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _cacheFilePath;
    private readonly Lock _cacheLock = new();
    private Dictionary<string, CachedArchiveRecord> _archiveCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _cacheLoaded;

    public ScanCacheStore(string? cacheFilePath = null)
    {
        _cacheFilePath = cacheFilePath;
    }

    public void EnsureLoaded()
    {
        lock (_cacheLock)
        {
            if (_cacheLoaded)
                return;

            _cacheLoaded = true;
            if (string.IsNullOrWhiteSpace(_cacheFilePath) || !File.Exists(_cacheFilePath))
                return;

            try
            {
                var json = File.ReadAllText(_cacheFilePath);
                var store = JsonSerializer.Deserialize<CachedArchiveStore>(json, CacheJsonOptions);
                if (store != null && store.SchemaVersion == CacheSchemaVersion && store.Entries != null)
                {
                    _archiveCache = new Dictionary<string, CachedArchiveRecord>(
                        store.Entries, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch
            {
                _archiveCache = new Dictionary<string, CachedArchiveRecord>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public bool TryGetPackage(string archivePath, long sizeBytes, long lastWriteUtcTicks, out CampaignPackage? package)
    {
        lock (_cacheLock)
        {
            if (_archiveCache.TryGetValue(archivePath, out var cached) &&
                cached.SizeBytes == sizeBytes &&
                cached.LastWriteTimeUtcTicks == lastWriteUtcTicks)
            {
                package = cached.ToPackage();
                return true;
            }
        }

        package = null;
        return false;
    }

    public void UpdateAndSave(IEnumerable<(string Path, long LastWriteUtcTicks, CampaignPackage? Package)> newEntries)
    {
        lock (_cacheLock)
        {
            bool cacheDirty = false;
            foreach (var item in newEntries)
            {
                if (item.Package != null)
                {
                    _archiveCache[item.Path] = CachedArchiveRecord.FromPackage(item.Package, item.LastWriteUtcTicks);
                    cacheDirty = true;
                }
            }

            var deletedKeys = _archiveCache.Keys.Where(p => !File.Exists(p)).ToList();
            if (deletedKeys.Count > 0)
            {
                foreach (var key in deletedKeys)
                    _archiveCache.Remove(key);
                cacheDirty = true;
            }

            if (cacheDirty)
            {
                SaveLocked();
            }
        }
    }

    private void SaveLocked()
    {
        if (string.IsNullOrWhiteSpace(_cacheFilePath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var store = new CachedArchiveStore
            {
                SchemaVersion = CacheSchemaVersion,
                Entries = _archiveCache
            };
            var json = JsonSerializer.Serialize(store, CacheJsonOptions);
            AtomicFileWriter.WriteAllTextAtomic(_cacheFilePath, json, Encoding.UTF8);
        }
        catch
        {
            // Cache persistence failure must never break library scanning.
        }
    }

    private sealed class CachedArchiveStore
    {
        public int SchemaVersion { get; set; }
        public Dictionary<string, CachedArchiveRecord>? Entries { get; set; }
    }

    private sealed class CachedArchiveRecord
    {
        public string SourcePath { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public long LastWriteTimeUtcTicks { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Author { get; set; } = "未知";
        public string Version { get; set; } = "-";
        public string Description { get; set; } = string.Empty;
        public CampaignType Campaign { get; set; }
        public PackageFormat Format { get; set; }
        public PackageKind Kind { get; set; }
        public bool HasLotvPrologue { get; set; }
        public int MapCount { get; set; }
        public string? MapsSubdir { get; set; }
        public string? LauncherMapRelativePath { get; set; }
        public List<string> SwitcherMapCandidates { get; set; } = [];
        public List<string> ModDependencies { get; set; } = [];
        public string? ExternalBadgeLabel { get; set; }
        public string? ExternalManagementNotice { get; set; }
        public bool IsEncrypted { get; set; }
        public bool IsMetadataEncrypted { get; set; }
        public long LastModifiedUtcTicks { get; set; }

        public static CachedArchiveRecord FromPackage(CampaignPackage pkg, long lastWriteUtcTicks) => new()
        {
            SourcePath = pkg.SourcePath,
            SizeBytes = pkg.SizeBytes,
            LastWriteTimeUtcTicks = lastWriteUtcTicks,
            Title = pkg.Title,
            Author = pkg.Author,
            Version = pkg.Version,
            Description = pkg.Description,
            Campaign = pkg.Campaign,
            Format = pkg.Format,
            Kind = pkg.Kind,
            HasLotvPrologue = pkg.HasLotvPrologue,
            MapCount = pkg.MapCount,
            MapsSubdir = pkg.MapsSubdir,
            LauncherMapRelativePath = pkg.LauncherMapRelativePath,
            SwitcherMapCandidates = [.. pkg.SwitcherMapCandidates],
            ModDependencies = [.. pkg.ModDependencies],
            ExternalBadgeLabel = pkg.ExternalBadgeLabel,
            ExternalManagementNotice = pkg.ExternalManagementNotice,
            IsEncrypted = pkg.IsEncrypted,
            IsMetadataEncrypted = pkg.IsMetadataEncrypted,
            LastModifiedUtcTicks = pkg.LastModified.ToUniversalTime().Ticks
        };

        public CampaignPackage ToPackage() => new()
        {
            Id = SourcePath,
            Title = Title,
            Author = Author,
            Version = Version,
            Description = Description,
            Campaign = Campaign,
            Format = Format,
            Kind = Kind,
            SourcePath = SourcePath,
            IsDirectory = false,
            HasLotvPrologue = HasLotvPrologue,
            MapCount = MapCount,
            MapsSubdir = MapsSubdir,
            LauncherMapRelativePath = LauncherMapRelativePath,
            SwitcherMapCandidates = [.. SwitcherMapCandidates],
            ModDependencies = [.. ModDependencies],
            ExternalBadgeLabel = ExternalBadgeLabel,
            ExternalManagementNotice = ExternalManagementNotice,
            IsEncrypted = IsEncrypted,
            IsMetadataEncrypted = IsMetadataEncrypted,
            SuggestedPassword = IsEncrypted ? SevenZipClient.GuessPasswordFromFileName(SourcePath) : null,
            SizeBytes = SizeBytes,
            LastModified = new DateTime(LastModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime()
        };
    }
}
