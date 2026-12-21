using System.IO.Compression;
using System.Text;

namespace Koprulu.Core.Services;

internal static class ZipArchiveHelper
{
    static ZipArchiveHelper()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>
    /// Opens a ZIP archive for reading. If any entry name produces U+FFFD under default UTF-8 decoding
    /// (common for legacy GBK/CP936 archives without the UTF-8 flag), reopens with GBK (CP936).
    /// </summary>
    public static ZipArchive OpenRead(string zipPath)
    {
        var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        try
        {
            bool hasInvalidUtf8Names = archive.Entries.Any(e => e.FullName.Contains('\uFFFD'));
            archive.Dispose();
            stream.Position = 0;

            return hasInvalidUtf8Names
                ? new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.GetEncoding(936))
                : new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch
        {
            archive.Dispose();
            stream.Dispose();
            throw;
        }
    }
}
