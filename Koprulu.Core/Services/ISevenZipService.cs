namespace Koprulu.Core.Services;

public sealed record ArchiveListing(List<string> FilePaths, bool IsEncrypted);

/// <summary>
/// Abstraction over 7-Zip CLI operations so callers and tests can inject isolated tool directories or mocks.
/// </summary>
public interface ISevenZipService
{
    string EnsureToolExtracted();

    ArchiveListing ListArchive(string archivePath, string? password = null, CancellationToken ct = default);

    byte[]? ReadEntryBytes(string archivePath, string entryPath, string? password = null, CancellationToken ct = default);

    void ExtractAll(
        string archivePath,
        string destinationDir,
        CancellationToken ct = default,
        IProgress<int>? extractPercentageProgress = null,
        string? password = null);

    string? GuessPassword(string archivePath);
}
