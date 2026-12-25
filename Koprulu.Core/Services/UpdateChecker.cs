using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Koprulu.Core.Services;

public sealed record UpdateCheckResult(
    bool HasUpdate,
    Version CurrentVersion,
    Version? LatestVersion,
    string LatestTag,
    string ReleaseUrl,
    string? ReleaseName);

public static class UpdateChecker
{
    public const string ReleasesPageUrl = "https://github.com/BlueMap1e/Koprulu/releases";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/BlueMap1e/Koprulu/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Koprulu", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static async Task<UpdateCheckResult> CheckLatestReleaseAsync(
        Version currentVersion,
        CancellationToken ct = default)
    {
        using var response = await Http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseReleaseJson(json, currentVersion);
    }

    public static UpdateCheckResult ParseReleaseJson(string json, Version currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;
        var releaseName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;

        var normalizedCurrent = NormalizeVersion(currentVersion);
        TryParseVersion(tagName, out var latestVersion);
        var hasUpdate = latestVersion != null && NormalizeVersion(latestVersion) > normalizedCurrent;

        return new UpdateCheckResult(
            HasUpdate: hasUpdate,
            CurrentVersion: normalizedCurrent,
            LatestVersion: latestVersion != null ? NormalizeVersion(latestVersion) : null,
            LatestTag: tagName,
            ReleaseUrl: htmlUrl,
            ReleaseName: releaseName);
    }

    public static bool TryParseVersion(string? raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        var dashIndex = trimmed.IndexOf('-');
        if (dashIndex >= 0)
            trimmed = trimmed[..dashIndex];

        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
            trimmed = trimmed[..plusIndex];

        if (!Version.TryParse(trimmed, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static Version NormalizeVersion(Version v) =>
        new(
            Math.Max(0, v.Major),
            Math.Max(0, v.Minor),
            Math.Max(0, v.Build),
            Math.Max(0, v.Revision));
}
